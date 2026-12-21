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
        raise subprocess.TimeoutExpired(args, timeout)

    def test_status_bar_single_attempt_and_deadline(self):
        uid = "AAAAAAAA-1111-2222-3333-444444444444"
        chrome = (*ownership.SIM, "status_bar", uid, "override", "--time", ownership.status_time(), "--dataNetwork",
                  "wifi", "--wifiMode", "active", "--wifiBars", "3", "--batteryState", "charged",
                  "--batteryLevel", "100")
        for case in ("success", "timeout", "nonzero", "insufficient", "overrun"):
            folder = self.out/case
            folder.mkdir()
            clock = [0.0]
            def run(args, *, timeout, **kwargs):
                if args == chrome:
                    self.assertEqual(timeout, 120)
                    clock[0] += 120.989 if case in ("timeout","overrun") else 20.989
                    if case == "timeout":
                        raise subprocess.TimeoutExpired(args, timeout)
                    return subprocess.CompletedProcess(args, 1 if case == "nonzero" else 0)
                if args == (*ownership.SIM, "bootstatus", uid):
                    clock[0] += 1081 if case == "insufficient" else 210
                return subprocess.CompletedProcess(args, 0)
            with (self.subTest(case=case), patch.object(ownership, "OUT", folder),
                  patch.object(ownership, "destination", return_value=({"udid":uid}, {}, set())),
                  patch.object(ownership, "inspect_device"),
                  patch.object(ownership.time, "monotonic", side_effect=lambda: clock[0]),
                  patch.object(subprocess, "run", side_effect=run) as calls):
                if case == "success":
                    ownership.boot("direct")
                    path = folder/"chrome.txt.result.json"
                    receipt = json.loads(path.read_bytes())
                    self.assertEqual(receipt["elapsedSeconds"], 20.989)
                    for bad in (dict(timeoutSeconds=20), dict(elapsedSeconds=121), dict(exit=None)):
                        path.write_text(json.dumps(receipt | bad))
                        with self.assertRaises(ValueError):
                            ownership.read("chrome.txt", chrome)
                    path.write_text(json.dumps(receipt))
                    (folder/"chrome.txt.attempt1.stdout").touch()
                    with self.assertRaises(ValueError):
                        ownership.read("chrome.txt", chrome)
                else:
                    with self.assertRaises(subprocess.TimeoutExpired if case=="timeout" else ValueError):
                        ownership.boot("direct")
                    if case == "timeout":
                        receipt = json.loads((folder/"chrome.txt.result.json").read_bytes())
                        self.assertEqual(receipt["errorType"], "TimeoutExpired")
                        self.assertIsNone(receipt["exit"])
                        self.assertGreater(receipt["elapsedSeconds"], 120)
                self.assertEqual([c.args[0] for c in calls.call_args_list],
                                 [(*ownership.SIM,"boot",uid),(*ownership.SIM,"bootstatus",uid)]
                                 + ([] if case=="insufficient" else [chrome]))

    def test_status_time_is_iso_8601_in_the_local_zone(self):
        when = ownership.status_time()
        self.assertRegex(when, r"\A2026-12-18T09:41:00\.000[+-]\d{2}:\d{2}\Z")
        with patch.dict(ownership.os.environ, {"TZ": "UTC"}):
            ownership.time.tzset()
            self.addCleanup(ownership.time.tzset)
            self.assertEqual(ownership.status_time(), "2026-12-18T09:41:00.000+00:00")

    def test_inventory_timeout_retries_once_and_preserves_attempts(self):
        inventory = b'{"devices":{"runtime":[]}}'
        for name in ("cleanup.json",):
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

    def test_retry_rejects_malformed_first_receipt_even_if_repeated(self):
        calls = 0
        def run(args, *, stdout, timeout, **_):
            nonlocal calls
            calls += 1
            if calls == 1:
                raise subprocess.TimeoutExpired(args, timeout)
            stdout.write(b"inventory")
            return subprocess.CompletedProcess(args, 0)

        with patch.object(ownership.subprocess, "run", side_effect=run):
            ownership.record("cleanup.json", ownership.LIST)
        initial = self.out/"cleanup.json.attempt1.result.json"
        summary = self.out/"cleanup.json.retry.json"
        retry = json.loads(summary.read_text())
        valid = json.loads(initial.read_text())
        for key in valid:
            changed = valid.copy()
            del changed[key]
            with self.subTest(missing=key), self.assertRaises(ValueError):
                initial.write_text(json.dumps(changed))
                retry["attempts"][0] = changed
                summary.write_text(json.dumps(retry))
                ownership.read("cleanup.json", ownership.LIST)
        for mutation in (dict(extra=True), dict(error=""), dict(error=123), dict(errorType="OSError"),
                         dict(elapsedSeconds=True), dict(elapsedSeconds=-1), dict(elapsedSeconds=float("inf")),
                         dict(elapsedSeconds=float("nan")), dict(timeoutSeconds=20.0), dict(exit=0)):
            changed = valid | mutation
            initial.write_text(json.dumps(changed))
            retry["attempts"][0] = changed
            summary.write_text(json.dumps(retry))
            with self.subTest(change=mutation), self.assertRaises(ValueError):
                ownership.read("cleanup.json", ownership.LIST)
        initial.write_text(json.dumps(valid))
        retry["attempts"][0] = valid
        summary.write_text(json.dumps(retry))
        self.assertEqual(ownership.read("cleanup.json",ownership.LIST),b"inventory")
        retry["attempts"][1]["exit"] = False
        summary.write_text(json.dumps(retry))
        with self.assertRaises(ValueError):
            ownership.read("cleanup.json", ownership.LIST)

    def test_booted_inventory_uses_one_bounded_timed_call(self):
        uid = "01234567-89ab-cdef-0123-456789abcdef"
        context = (dict(udid=uid, type="expected", name="owned"), {}, {ownership.RUNTIME})
        raw = json.dumps({"devices": {ownership.RUNTIME: [{
            "udid": uid, "name": "owned", "deviceTypeIdentifier": "expected",
            "state": "Booted", "isAvailable": True,
        }]}}).encode()

        def run(args, *, stdout, timeout, **_):
            stdout.write(raw)
            return subprocess.CompletedProcess(args, 0)

        with patch.object(ownership.subprocess, "run", side_effect=run) as mocked, patch.object(
                ownership.time, "monotonic", side_effect=[10.0, 12.345]):
            ownership.inspect_device(context, "booted", {"Booted"})

        mocked.assert_called_once()
        self.assertEqual(mocked.call_args.kwargs["timeout"], 240)
        receipt = json.loads((self.out/"booted.json.result.json").read_text())
        self.assertEqual(receipt["timeoutSeconds"], 240)
        self.assertEqual(receipt["elapsedSeconds"], 2.345)
        self.assertEqual(receipt["exit"], 0)
        self.assertFalse((self.out/"booted.json.retry.json").exists())

    def test_booted_inventory_timeout_is_bounded_and_not_retried(self):
        def run(args, *, stdout, timeout, **_):
            stdout.write(b"partial")
            raise subprocess.TimeoutExpired(args, timeout)

        with patch.object(ownership.subprocess, "run", side_effect=run) as mocked, patch.object(
                ownership.time, "monotonic", side_effect=[10.0, 250.0]):
            with self.assertRaises(subprocess.TimeoutExpired):
                ownership.record("booted.json", ownership.LIST,
                                 timeout=ownership.BOOTED_INVENTORY_TIMEOUT)

        mocked.assert_called_once()
        receipt = json.loads((self.out/"booted.json.result.json").read_text())
        self.assertEqual(receipt["timeoutSeconds"], 240)
        self.assertEqual(receipt["elapsedSeconds"], 240)
        self.assertEqual(receipt["errorType"], "TimeoutExpired")
        self.assertEqual((self.out/"booted.json").read_bytes(), b"partial")
        self.assertFalse((self.out/"booted.json.retry.json").exists())

    def test_read_rejects_extra_receipt_fields(self):
        name = "devices.json"
        raw = b'{"devices":{}}'
        (self.out/name).write_bytes(raw)
        receipt = dict(argv=list(ownership.LIST), exit=0, sha256=ownership.digest(raw),
                       timeoutSeconds=20, elapsedSeconds=0.1, error="interrupted")
        (self.out/(name+".result.json")).write_text(json.dumps(receipt))

        with self.assertRaises(ValueError):
            ownership.read(name, ownership.LIST)

    def test_read_rejects_boolean_elapsed_time(self):
        name = "devices.json"
        raw = b'{"devices":{}}'
        (self.out/name).write_bytes(raw)
        receipt = dict(argv=list(ownership.LIST), exit=0, sha256=ownership.digest(raw),
                       timeoutSeconds=20, elapsedSeconds=True)
        (self.out/(name+".result.json")).write_text(json.dumps(receipt))

        with self.assertRaises(ValueError):
            ownership.read(name, ownership.LIST)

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

    def test_timeout_with_inventory_bytes_cannot_be_replaced(self):
        def run(command, *, stdout, timeout, **_):
            stdout.write(b"partial")
            raise subprocess.TimeoutExpired(command, timeout)
        with patch.object(ownership.subprocess, "run", side_effect=run) as mocked:
            with self.assertRaises(subprocess.TimeoutExpired):
                ownership.record("cleanup.json", ownership.LIST)
        mocked.assert_called_once()
        self.assertEqual((self.out/"cleanup.json").read_bytes(), b"partial")

    def test_cleanup_and_replay_require_one_full_post_delete_read(self):
        uid = "AAAAAAAA-1111-2222-3333-444444444444"
        owned = dict(udid=uid, name="mine", deviceTypeIdentifier="type", isAvailable=True, state="Booted")
        other = dict(owned, udid="BBBBBBBB-1111-2222-3333-444444444444", name="other")

        def raw(*rows):
            return json.dumps({"devices": {ownership.RUNTIME: list(rows)}}).encode()

        ids = {ownership.RUNTIME}
        ctx = dict(udid=uid, name="mine", type="type"), ownership.inventory(raw(other), ids), ids
        for case, output in (("success",raw(other)), ("timeout",None), ("empty",b""),
                             ("still-present",raw(other,owned)), ("truncated",b'{"devices":{},"devices":{}}'),
                             ("lost",raw()), ("drift",raw(dict(other,state="Shutdown")))):
            directory = self.out/case
            directory.mkdir()
            (directory/"recovery.json").touch()
            expected = [(ownership.LIST,20,raw(other,owned)), ((*ownership.SIM,"shutdown",uid),45,b""),
                        (ownership.LIST,20,raw(other,dict(owned,state="Shutdown"))),
                        ((*ownership.SIM,"delete",uid),45,b""), (ownership.LIST,60,output)]

            def run(command, *, stdout, timeout, **_):
                cmd,limit,data = expected.pop(0)
                self.assertEqual((command,timeout),(cmd,limit))
                if data is None:
                    raise subprocess.TimeoutExpired(command,timeout)
                stdout.write(data)
                return subprocess.CompletedProcess(command,0)

            with (self.subTest(case=case), patch.object(ownership,"OUT",directory),
                  patch.object(ownership,"recover",return_value=ctx),
                  patch.object(ownership.subprocess,"run",side_effect=run)):
                if case=="success":
                    ownership.cleanup("mounted")
                    ownership.inspect_device(ctx,"after",set(),ownership.read)
                    path = directory/"after.json.result.json"
                    status = json.loads(path.read_bytes())
                    path.write_text(json.dumps(dict(status, timeoutSeconds=20)))
                    with self.assertRaisesRegex(ValueError,"Wrong inventory timeout"):
                        ownership.inspect_device(ctx,"after",set(),ownership.read)
                else:
                    with self.assertRaises((ValueError,subprocess.TimeoutExpired)):
                        ownership.cleanup("mounted")
                    with self.assertRaises(ValueError):
                        ownership.inspect_device(ctx,"after",set(),ownership.read)
                self.assertFalse(expected)
                self.assertFalse((directory/"after.json.retry.json").exists())


if __name__ == "__main__":
    unittest.main()
