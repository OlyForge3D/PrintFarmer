import importlib.util
import json
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

SCRIPT = Path(__file__).resolve().parents[1] / "wait-for-host-quiescence.py"
spec = importlib.util.spec_from_file_location("wait_for_host_quiescence", SCRIPT)
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)


class FakeHost:
    """Replays one-minute load samples against a virtual clock."""

    def __init__(self, loads):
        self.loads = list(loads)
        self.now = 0.0
        self.sleeps = []

    def load(self):
        return (self.loads.pop(0) if len(self.loads) > 1 else self.loads[0], 0.0, 0.0)

    def clock(self):
        return self.now

    def sleep(self, seconds):
        self.sleeps.append(seconds)
        self.now += seconds


def wait(host, **overrides):
    options = dict(cpu_count=3, max_load_per_cpu=4.0, settle_samples=2, interval=15.0, timeout=900.0)
    options.update(overrides)
    return gate.wait_for_quiescence(load=host.load, clock=host.clock, sleep=host.sleep, **options)


class WaitForQuiescenceTests(unittest.TestCase):
    def test_waits_through_a_boot_storm_until_load_stays_under_the_threshold(self):
        # Shape of iPhone shard 2 in run 50544686632: 300+ on 3 CPUs, decaying.
        host = FakeHost([327, 619, 214, 40, 12, 13, 11, 12])
        result = wait(host)
        self.assertEqual(result["outcome"], "quiescent")
        self.assertEqual(result["threshold_load1"], 12.0)
        # A single calm sample (12) followed by 13 resets; 11 then 12 settle.
        self.assertEqual([s["load1"] for s in result["samples"]], [327, 619, 214, 40, 12, 13, 11, 12])
        self.assertEqual(result["waited_seconds"], 105.0)

    def test_a_settled_host_starts_after_the_settle_window(self):
        host = FakeHost([2.0])
        result = wait(host)
        self.assertEqual((result["outcome"], result["waited_seconds"]), ("quiescent", 15.0))

    def test_times_out_without_exceeding_its_budget(self):
        host = FakeHost([500.0])
        result = wait(host, timeout=60.0)
        self.assertEqual(result["outcome"], "timeout")
        self.assertLessEqual(result["waited_seconds"], 60.0)
        self.assertEqual(len(result["samples"]), 4)
        self.assertEqual(host.sleeps, [15.0, 15.0, 15.0])

    def test_spotlight_failure_is_recorded_not_raised(self):
        def refuse(*_args, **_kwargs):
            raise FileNotFoundError("sudo")

        self.assertEqual(gate.disable_spotlight(run=refuse)["ok"], False)
        completed = subprocess.CompletedProcess([], 1, stdout="", stderr="sudo: a password is required")
        result = gate.disable_spotlight(run=lambda *_a, **_k: completed)
        self.assertEqual((result["ok"], result["output"]), (False, "sudo: a password is required"))


class MainTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(tempfile.mkdtemp())

    def tearDown(self):
        shutil.rmtree(self.root)

    def test_timeout_warns_and_still_succeeds_with_evidence(self):
        output = self.root / "diagnostics" / "quiescence.json"
        with patch.object(gate.os, "getloadavg", return_value=(1e6, 0, 0)), \
                patch("sys.stdout") as stdout:
            code = gate.main(["--timeout", "0", "--output", str(output)])
        printed = "".join(call.args[0] for call in stdout.write.call_args_list)
        self.assertEqual(code, 0)
        self.assertIn("::warning::Host load stayed above", printed)
        self.assertEqual(json.loads(output.read_text())["outcome"], "timeout")

    def test_workflows_rely_on_the_documented_defaults(self):
        with patch.object(gate, "wait_for_quiescence",
                          return_value={"outcome": "quiescent", "samples": [{"load1": 1.0}],
                                        "waited_seconds": 15.0, "threshold_load1": 18.0, "cpu_count": 3}) as waiting, \
                patch("sys.stdout"):
            self.assertEqual(gate.main([]), 0)
        kwargs = waiting.call_args.kwargs
        self.assertEqual(
            (kwargs["max_load_per_cpu"], kwargs["settle_samples"], kwargs["interval"], kwargs["timeout"]),
            (6.0, 2, 15.0, 900.0),
        )

    def test_unreadable_load_or_output_warns_and_still_succeeds(self):
        output = self.root / "file-not-dir"
        output.write_text("")
        with patch.object(gate.os, "getloadavg", side_effect=OSError("Load averages are unobtainable")), \
                patch("sys.stdout") as stdout:
            code = gate.main(["--output", str(output / "quiescence.json")])
        printed = "".join(call.args[0] for call in stdout.write.call_args_list)
        self.assertEqual(code, 0)
        self.assertIn("::warning::Host load could not be sampled (OSError: Load averages are unobtainable)", printed)
        self.assertIn("::warning::Could not write", printed)

    def test_default_run_waits_without_touching_spotlight(self):
        result = {"outcome": "quiescent", "samples": [{"load1": 1.0}], "waited_seconds": 15.0,
                  "threshold_load1": 18.0, "cpu_count": 3}
        with patch.object(gate, "disable_spotlight") as spotlight, \
                patch.object(gate, "wait_for_quiescence", return_value=result), patch("sys.stdout"):
            self.assertEqual(gate.main([]), 0)
        spotlight.assert_not_called()

    def test_spotlight_only_does_not_wait(self):
        with patch.object(gate, "disable_spotlight", return_value={"ok": True}) as spotlight, \
                patch.object(gate, "wait_for_quiescence") as waiting, patch("sys.stdout"):
            self.assertEqual(gate.main(["--spotlight-only"]), 0)
        spotlight.assert_called_once()
        waiting.assert_not_called()

    def test_rejects_invalid_and_conflicting_options(self):
        for args in (["--settle-samples", "0"], ["--interval", "0"], ["--no-spotlight"]):
            with self.subTest(args=args):
                completed = subprocess.run([sys.executable, str(SCRIPT), *args],
                                           capture_output=True, text=True, timeout=60)
                self.assertEqual(completed.returncode, 2)

    def test_ui_test_workflows_turn_off_indexing_before_building_and_wait_before_tests(self):
        workflows = SCRIPT.parents[2] / ".github/workflows"
        for name, job_marker in (("ios-pr-ci.yml", "  xcui-shards:\n"), ("ios-ui-coverage.yml", "  candidates:\n")):
            with self.subTest(workflow=name):
                steps = (workflows / name).read_text().split(job_marker, 1)[1].split("\n      - name: ")
                spotlight = [i for i, s in enumerate(steps) if "wait-for-host-quiescence.py --spotlight-only" in s]
                settle = [i for i, s in enumerate(steps) if "wait-for-host-quiescence.py --output" in s]
                build = [i for i, s in enumerate(steps) if "build-for-testing" in s]
                tests = [i for i, s in enumerate(steps) if "scripts/run-tests.py" in s]
                self.assertEqual((len(spotlight), len(settle), len(build)), (1, 1, 1))
                self.assertLess(spotlight[0], build[0])
                self.assertLess(build[0], settle[0])
                self.assertLess(settle[0], min(tests))
                self.assertIn("quiescence.json", steps[settle[0]])
                self.assertIn("timeout-minutes: 16", steps[settle[0]])


if __name__ == "__main__":
    unittest.main()
