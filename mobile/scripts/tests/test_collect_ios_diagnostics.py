import importlib.util
import io
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest.mock import patch

SCRIPT = Path(__file__).resolve().parents[1] / "collect-ios-diagnostics.py"
spec = importlib.util.spec_from_file_location("collect_ios_diagnostics", SCRIPT)
collector = importlib.util.module_from_spec(spec)
spec.loader.exec_module(collector)


class CollectIosDiagnosticsTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(tempfile.mkdtemp())
        self.reports = self.root / "DiagnosticReports"
        self.reports.mkdir()
        self.output = self.root / "build" / "diagnostics"
        self.commands = patch.object(
            collector, "HOST_COMMANDS",
            (("echo", [sys.executable, "-c", "print('host ok')"]),
             ("binary", [sys.executable, "-c",
                         "import sys; sys.stdout.buffer.write(b'bad \\xff byte\\n')"]),
             ("missing", [str(self.root / "no-such-command")])),
        )
        self.commands.start()

    def tearDown(self):
        self.commands.stop()
        shutil.rmtree(self.root)

    def report(self, name, mtime, size=4):
        path = self.reports / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(b"x" * size)
        os.utime(path, (mtime, mtime))
        return path

    def collect(self, label, now):
        with patch("sys.stdout", new=io.StringIO()):
            return collector.run(self.output, label, [self.reports], label == "after", now=now)

    def test_retains_only_printfarmer_reports_written_since_the_first_snapshot(self):
        self.assertIsNone(self.collect("before", now=1000))
        self.report("PrintFarmer-2026-12-18-194510.ips", 999)
        self.report("PrintFarmer-2026-12-18-194511.ips", 1000)
        self.report("Retired/PrintFarmerUITests-Runner-2026-12-18.ips", 1500)
        self.report("SpringBoard-2026-12-18.ips", 1500)
        self.report("PrintFarmer-notes.txt", 1500)
        index = self.collect("after", now=2000)

        self.assertEqual(index["since_epoch"], 1000)
        self.assertEqual(
            sorted(entry["file"] for entry in index["reports"]),
            ["PrintFarmer-2026-12-18-194511.ips",
             "PrintFarmerUITests-Runner-2026-12-18.ips"],
        )
        retained = sorted(path.name for path in (self.output / "DiagnosticReports").iterdir())
        self.assertEqual(retained, sorted(entry["file"] for entry in index["reports"]))
        self.assertEqual(index, json.loads((self.output / "reports-after.json").read_text()))

    def test_snapshots_record_load_and_survive_missing_host_tools(self):
        self.collect("before", now=1000)
        self.collect("after", now=1100)
        for label in ("before", "after"):
            text = (self.output / f"host-{label}.txt").read_text()
            self.assertIn(f"# host snapshot: {label}", text)
            self.assertIn(f"cpu_count: {os.cpu_count()}", text)
            self.assertRegex(text, r"loadavg: \d+\.\d\d \d+\.\d\d \d+\.\d\d")
            self.assertIn("host ok", text)
            self.assertIn("bad \ufffd byte", text)
            self.assertIn("## missing:", text)
            self.assertIn("unavailable:", text)

    def test_hung_host_commands_share_one_bounded_budget(self):
        sleeper = [sys.executable, "-c", "import time; time.sleep(30)"]
        commands = (("first", sleeper), ("second", sleeper), ("third", sleeper),
                    ("echo", [sys.executable, "-c", "print('host ok')"]))
        with patch.object(collector, "COMMAND_TIMEOUT_SECONDS", 1), \
                patch.object(collector, "HOST_COMMAND_BUDGET_SECONDS", 1.5), \
                patch.object(collector, "HOST_COMMANDS", commands):
            started = time.monotonic()
            self.collect("before", now=1000)
            elapsed = time.monotonic() - started
        text = (self.output / "host-before.txt").read_text()
        self.assertLess(elapsed, 10)
        self.assertIn("## first:", text)
        # At least the last two are skipped; a starved host may also exhaust
        # the budget before the second sleeper starts.
        self.assertGreaterEqual(text.count("skipped: host command budget exhausted"), 2)
        self.assertTrue(text.rstrip().endswith("skipped: host command budget exhausted"))
        self.assertNotIn("\nhost ok\n", text)

    def test_after_without_before_collects_nothing_older_than_itself(self):
        self.report("PrintFarmer-stale.ips", 500)
        index = self.collect("after", now=1000)
        self.assertEqual(index["reports"], [])
        self.assertFalse((self.output / "DiagnosticReports").exists())

    def test_count_and_size_limits_keep_the_oldest_reports(self):
        self.collect("before", now=1000)
        with patch.object(collector, "MAX_REPORTS", 2), \
                patch.object(collector, "MAX_REPORT_BYTES", 10):
            self.report("PrintFarmer-a.ips", 1001, size=4)
            self.report("PrintFarmer-b.ips", 1002, size=4)
            self.report("PrintFarmer-c.ips", 1003, size=4)
            self.report("PrintFarmer-d.ips", 1004, size=20)
            index = self.collect("after", now=2000)
        self.assertEqual([entry["file"] for entry in index["reports"]],
                         ["PrintFarmer-a.ips", "PrintFarmer-b.ips"])
        self.assertEqual(len(index["skipped_over_limit"]), 2)

    def test_same_named_reports_from_different_folders_are_both_kept(self):
        self.collect("before", now=1000)
        self.report("PrintFarmer-same.ips", 1001)
        self.report("Retired/PrintFarmer-same.ips", 1002)
        index = self.collect("after", now=2000)
        self.assertEqual([entry["file"] for entry in index["reports"]],
                         ["PrintFarmer-same.ips", "PrintFarmer-same-1.ips"])

    def test_unexpected_collection_errors_never_fail_the_step(self):
        output = io.StringIO()
        with patch.object(collector, "run", side_effect=ValueError("boom")), \
                patch.object(sys, "argv", ["collect", "--output", str(self.output),
                                           "--label", "after"]), \
                patch("sys.stdout", new=output):
            self.assertEqual(collector.main(), 0)
        self.assertIn("collection incomplete: ValueError: boom", output.getvalue())

    def test_cli_never_fails_the_step_and_rejects_unknown_labels(self):
        environment = {**os.environ, "HOME": str(self.root)}
        result = subprocess.run(
            [sys.executable, str(SCRIPT), "--output", str(self.output),
             "--label", "after", "--collect-reports"],
            capture_output=True, text=True, env=environment, timeout=60,
        )
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("IOS_DIAGNOSTICS: after: retained 0", result.stdout)
        index = json.loads((self.output / "reports-after.json").read_text())
        self.assertEqual(index["searched"],
                         [str(self.root / "Library/Logs/DiagnosticReports")])
        rejected = subprocess.run(
            [sys.executable, str(SCRIPT), "--output", str(self.output), "--label", "during"],
            capture_output=True, text=True, timeout=60,
        )
        self.assertEqual(rejected.returncode, 2)

    def test_xcui_and_catalog_workflows_bracket_tests_and_upload_reports(self):
        workflows = SCRIPT.parents[2] / ".github/workflows"
        for name, job_marker, command, upload_path in (
            ("ios-pr-ci.yml", "  xcui-shards:\n",
             'scripts/collect-ios-diagnostics.py --output "build-${{ matrix.key }}/diagnostics"',
             "mobile/build-${{ matrix.key }}/diagnostics/"),
            ("ios-ui-coverage.yml", "  candidates:\n",
             "scripts/collect-ios-diagnostics.py --output build/ui-coverage/diagnostics",
             "path: mobile/build/ui-coverage\n"),
        ):
            with self.subTest(workflow=name):
                job = (workflows / name).read_text().split(job_marker, 1)[1]
                steps = job.split("\n      - name: ")
                before = [i for i, step in enumerate(steps) if f"{command} --label before" in step]
                after = [i for i, step in enumerate(steps)
                         if f"{command} --label after --collect-reports" in step]
                tests = [i for i, step in enumerate(steps) if "scripts/run-tests.py" in step]
                upload = [i for i, step in enumerate(steps) if "actions/upload-artifact" in step]
                self.assertEqual((len(before), len(after), len(upload)), (1, 1, 1))
                self.assertTrue(tests)
                self.assertLess(before[0], min(tests))
                self.assertLess(max(tests), after[0])
                self.assertLess(after[0], upload[0])
                self.assertIn("if: always()", steps[after[0]])
                # Diagnostics must never fail the job they describe (#4308).
                self.assertIn("continue-on-error: true", steps[before[0]])
                output_dir = command.split("--output ", 1)[1].strip('"')
                self.assertIn(f'date +%s > "{output_dir}/started-epoch"', steps[before[0]])
                self.assertLess(steps[before[0]].index("started-epoch"),
                                steps[before[0]].index("collect-ios-diagnostics.py"))
                self.assertIn("continue-on-error: true", steps[after[0]])
                self.assertIn("if: always()", steps[upload[0]])
                self.assertIn(upload_path, steps[upload[0]])

if __name__ == "__main__":
    unittest.main()
