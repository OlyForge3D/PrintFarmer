import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import ownership


class InventoryRetryTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.out = Path(self.temp.name)
        patcher = patch.object(ownership, "OUT", self.out)
        patcher.start()
        self.addCleanup(patcher.stop)
        self.addCleanup(self.temp.cleanup)

    @staticmethod
    def timeout(args, timeout, stdout):
        stdout.write(b"partial")
        raise subprocess.TimeoutExpired(args, timeout)

    def test_inventory_timeout_retries_once_and_preserves_attempts(self):
        inventory = b'{"devices":{"runtime":[]}}'
        for name in ("booted.json", "cleanup.json"):
            with self.subTest(name=name):
                out = self.out/name.removesuffix(".json")
                out.mkdir()
                timeouts = []

                def run(args, *, stdout, timeout, **_):
                    timeouts.append(timeout)
                    if run.calls == 0:
                        run.calls += 1
                        self.timeout(args, timeout, stdout)
                    run.calls += 1
                    stdout.write(inventory)
                    return subprocess.CompletedProcess(args, 0)

                run.calls = 0
                with patch.object(ownership, "OUT", out), patch.object(
                        ownership.subprocess, "run", side_effect=run):
                    self.assertEqual(ownership.record(name, ownership.LIST), inventory)

                self.assertEqual(run.calls, 2)
                self.assertEqual(timeouts, [20, 20])
                self.assertTrue((out/(name+".attempt1.stdout")).exists())
                first = json.loads((out/(name+".attempt1.result.json")).read_text())
                retry = json.loads((out/(name+".retry.json")).read_text())
                self.assertIn("timed out after 20 seconds", first["error"])
                self.assertEqual(retry["timeoutSeconds"], 20)
                self.assertEqual(len(retry["attempts"]), 2)
                self.assertEqual(retry["outcome"], "succeeded")

    def test_other_device_inventory_timeout_is_not_retried(self):
        with patch.object(ownership.subprocess, "run",
                          side_effect=subprocess.TimeoutExpired(ownership.LIST, 20)) as run:
            with self.assertRaises(subprocess.TimeoutExpired):
                ownership.record("devices.json", ownership.LIST)
        run.assert_called_once()
        self.assertFalse((self.out/"devices.json.retry.json").exists())

    def test_nonzero_target_inventory_is_not_retried(self):
        with patch.object(ownership.subprocess, "run",
                          return_value=subprocess.CompletedProcess(ownership.LIST, 1)) as run:
            with self.assertRaises(ValueError):
                ownership.record("cleanup.json", ownership.LIST)
        run.assert_called_once()
        self.assertFalse((self.out/"cleanup.json.retry.json").exists())

    def test_inventory_oserror_is_not_retried(self):
        with patch.object(ownership.subprocess, "run", side_effect=OSError("unavailable")) as run:
            with self.assertRaises(OSError):
                ownership.record("cleanup.json", ownership.LIST)
        run.assert_called_once()
        self.assertFalse((self.out/"cleanup.json.retry.json").exists())

    def test_interruption_preserves_failure_receipt_without_retry(self):
        with patch.object(ownership.subprocess, "run", side_effect=KeyboardInterrupt) as run:
            with self.assertRaises(KeyboardInterrupt):
                ownership.record("cleanup.json", ownership.LIST)
        run.assert_called_once()
        result = json.loads((self.out/"cleanup.json.result.json").read_text())
        self.assertIn("error", result)
        self.assertEqual(result["errorType"], "KeyboardInterrupt")
        self.assertFalse((self.out/"cleanup.json.retry.json").exists())

    def test_successful_contradictory_inventory_fails_without_retry(self):
        uid = "01234567-89ab-cdef-0123-456789abcdef"
        context = (dict(udid=uid, type="expected", name="owned"), {}, {"runtime"})
        raw = json.dumps({"devices": {"runtime": [{
            "udid": uid, "name": "other", "deviceTypeIdentifier": "expected",
            "state": "Booted", "isAvailable": True,
        }]}}).encode()

        def run(args, *, stdout, **_):
            stdout.write(raw)
            return subprocess.CompletedProcess(args, 0)

        with patch.object(ownership.subprocess, "run", side_effect=run) as mocked:
            with self.assertRaises(ValueError):
                ownership.inspect_device(context, "booted", {"Booted"})
        mocked.assert_called_once()
        self.assertTrue((self.out/"identity-conflict.json").exists())
        self.assertFalse((self.out/"booted.json.retry.json").exists())

    def test_only_exact_device_inventory_is_retried(self):
        args = (*ownership.SIM, "list", "runtimes", "-j")
        with patch.object(ownership.subprocess, "run",
                          side_effect=subprocess.TimeoutExpired(args, 20)) as run:
            with self.assertRaises(subprocess.TimeoutExpired):
                ownership.record("runtimes.json", args)
        run.assert_called_once()

    def test_second_inventory_timeout_fails_with_both_receipts(self):
        args = ownership.LIST

        def run(command, *, stdout, timeout, **_):
            stdout.write(b"partial")
            raise subprocess.TimeoutExpired(command, timeout)

        with patch.object(ownership.subprocess, "run", side_effect=run) as mocked:
            with self.assertRaises(subprocess.TimeoutExpired):
                ownership.record("cleanup.json", args)
        self.assertEqual(mocked.call_count, 2)
        retry = json.loads((self.out/"cleanup.json.retry.json").read_text())
        self.assertEqual(retry["outcome"], "failed")
        self.assertEqual(len(retry["attempts"]), 2)
        self.assertTrue((self.out/"cleanup.json.attempt1.stdout").exists())
        self.assertTrue((self.out/"cleanup.json").exists())


if __name__ == "__main__":
    unittest.main()
