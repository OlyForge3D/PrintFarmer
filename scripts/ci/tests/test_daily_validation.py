import copy
import contextlib
import importlib.util
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time
import unittest
from unittest.mock import patch
import uuid

spec = importlib.util.spec_from_file_location("daily", Path(__file__).parents[1] / "daily-validation.py")
daily = importlib.util.module_from_spec(spec)
spec.loader.exec_module(daily)


def manifest():
    commit = "a" * 40
    tag = f"sha-{commit}-run-123-attempt-1"
    return {
        "schemaVersion": 1, "repository": daily.REPO, "branch": "development",
        "commit": commit, "workflowRun": f"https://github.com/{daily.REPO}/actions/runs/123", "tag": tag,
        "images": {service: {
            "name": f"ghcr.io/olyforge3d/printfarmer-{service}", "tag": tag,
            "digest": "sha256:" + "b" * 64,
            "reference": f"ghcr.io/olyforge3d/printfarmer-{service}@sha256:" + "b" * 64
        } for service in daily.SERVICES},
    }


class ManifestTests(unittest.TestCase):
    def test_valid_manifest(self):
        self.assertEqual(daily.validate_manifest(manifest(), "123")["commit"], "a" * 40)

    def test_wrong_run_missing_extra_mixed_mutable_and_malformed(self):
        changes = [
            lambda m: m.update(commit="main"),
            lambda m: m.update(workflowRun="https://github.com/other/repo/actions/runs/123"),
            lambda m: m["images"].pop("api"),
            lambda m: m["images"].update(extra=m["images"]["api"]),
            lambda m: m["images"]["api"].update(reference="ghcr.io/olyforge3d/printfarmer-api:latest"),
            lambda m: m["images"]["api"].update(digest="sha256:broken"),
            lambda m: m["images"]["api"].update(tag="another-commit"),
            lambda m: m["images"]["api"].update(name="ghcr.io/other/api"),
        ]
        for change in changes:
            with self.subTest(change=change):
                value = manifest()
                change(value)
                with self.assertRaises(daily.Blocked):
                    daily.validate_manifest(value, "123")


class SelectionTests(unittest.TestCase):
    def setUp(self):
        self.cutoff = "2026-09-11T14:00:00+00:00"
        self.old = dict(databaseId=123, headSha="a" * 40, headBranch="development",
                        status="completed", conclusion="success",
                        createdAt="2026-09-08T13:00:00Z", updatedAt="2026-09-08T14:00:00Z")
        self.latest = dict(self.old, databaseId=456, headSha="b" * 40,
                           createdAt="2026-09-10T13:00:00Z", updatedAt="2026-09-10T14:00:00Z")

    def test_ordered_latest_selection(self):
        self.assertEqual(daily.verify_selection([self.old, self.latest], [self.latest, self.old],
                                                self.cutoff)["databaseId"], 456)

    def test_completion_after_cutoff_does_not_invalidate_selection(self):
        concurrent = dict(self.latest, databaseId=789, createdAt="2026-09-11T13:30:00Z",
                          updatedAt="2026-09-11T14:00:01Z")
        self.assertEqual(daily.verify_selection([self.latest], [concurrent, self.latest],
                                                self.cutoff)["databaseId"], 456)

    def test_stale_or_mismatched_observations_block_without_reselection(self):
        for verification in ([self.latest, self.old], [dict(self.old, headSha="c" * 40)]):
            with self.assertRaisesRegex(daily.Blocked, "disagree"):
                daily.verify_selection([self.old], verification, self.cutoff)

    def test_wrong_branch_or_status_rejected(self):
        for item in (dict(self.latest, headBranch="main"), dict(self.latest, conclusion="failure")):
            with self.assertRaises(daily.Blocked):
                daily.select_candidate([item], self.cutoff)


class BootstrapTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.run = self.allocate_run("first")

    def allocate_run(self, name):
        run = daily.Run.__new__(daily.Run)
        runtime = self.root / name
        runtime.mkdir()
        run.state = dict(workspace=str(runtime), source=str(runtime / "source"),
                         project=name, manifest=manifest())
        run.env = {}
        with patch.object(daily, "ROOT", self.root), \
                patch.object(daily, "lock", return_value=contextlib.nullcontext()), \
                patch.object(run, "command", return_value=(0, "{}")), \
                patch.object(run, "save"):
            run.allocate_environment()
        return run

    def test_fresh_secret_persisted_for_compose_and_redacted(self):
        key = "PFARM__Setup__BootstrapSecret"
        secret = self.run.env[key]
        self.assertTrue(re.fullmatch(r"[0-9a-f]{64}", secret) is not None,
                        "Bootstrap secret must contain 32 random bytes")
        other = self.allocate_run("second")
        self.assertTrue(secret != other.env[key], "Runs must not share bootstrap secrets")
        runtime = Path(self.run.state["workspace"])
        self.assertTrue(daily.read_json(runtime / "secrets.json")[key] == secret,
                        "Persisted bootstrap secret differs from the API environment")
        self.assertTrue(f"{key}='{secret}'\n" in (runtime / "compose.env").read_text(),
                        "Compose env file must supply the same bootstrap secret")
        self.assertTrue(daily.redact(secret, self.run.env) == "[REDACTED]",
                        "Bootstrap secret must be redacted from logs")
        if sys.platform == "linux":
            for name in ("secrets.json", "compose.env"):
                self.assertEqual((runtime / name).stat().st_mode & 0o777, 0o600)

    def test_webauthn_origin_matches_browser_url_and_is_persisted_for_compose(self):
        env = self.run.env
        self.assertEqual(env["WebAuthn__RelyingPartyId"], "localhost")
        self.assertEqual(env["WebAuthn__RelyingPartyName"], "PrintFarmer Daily Validation")
        self.assertEqual(env["WebAuthn__Origin"], env["BASE_URL"])
        self.assertTrue(env["BASE_URL"].startswith("http://localhost:"))

        compose_env = (Path(self.run.state["workspace"]) / "compose.env").read_text()
        for key in ("WebAuthn__RelyingPartyId", "WebAuthn__RelyingPartyName", "WebAuthn__Origin"):
            self.assertIn(f"{key}='{env[key]}'\n", compose_env)

    def test_setup_sends_exact_environment_secret_and_existing_setup_is_not_recreated(self):
        printers = [{"backend": "Moonraker", "name": name, "isOnline": name != "Moonraker Offline"}
                    for name in (*daily.INSTANCES, "Moonraker Offline")]
        discovery = [{"hostname": name, "printerBackend": "moonraker"}
                     for name in ("Discovered Voron V2.4", "Discovered Prusa MK4S")]
        for needs_setup in (True, False):
            with self.subTest(needs_setup=needs_setup):
                responses = [{"needsSetup": needs_setup}]
                if needs_setup:
                    responses.append({"success": True})
                responses += [{"token": "fixture-token"}, None, *({} for _ in daily.INSTANCES), printers]
                with patch.object(self.run, "http", side_effect=responses) as http, \
                        patch.object(self.run, "compose", return_value=(0, json.dumps(discovery))), \
                        patch.object(self.run, "save"):
                    self.run.fixtures()
                setup_calls = [call for call in http.call_args_list
                               if call.args[0].endswith("/api/setup/initial-admin")]
                self.assertEqual(len(setup_calls), int(needs_setup))
                if needs_setup:
                    payload = setup_calls[0].args[1]
                    self.assertTrue(payload.get("bootstrapSecret") ==
                                    self.run.env["PFARM__Setup__BootstrapSecret"],
                                    "Initial-admin JSON must send the API's bootstrap secret")
                    self.assertTrue(payload["username"] == self.run.env["E2E_ADMIN_USERNAME"]
                                    and payload["password"] == self.run.env["E2E_ADMIN_PASSWORD"]
                                    and payload["email"] == self.run.env["E2E_ADMIN_EMAIL"],
                                    "Initial-admin credentials must remain unchanged")
                self.assertTrue(self.run.state["fixtures"]["ready"])


class GenerationTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.runtime = Path(self.temp.name)
        self.source = self.runtime / "source"
        templates = self.source / "scripts/docker/compose-templates"
        templates.mkdir(parents=True)
        for name in ("daily-registry", "daily-validation"):
            (templates / f"docker-compose.{name}.yml").write_text("{}")
        frontend = self.source / "src/Web/ReactApp"
        frontend.mkdir(parents=True)
        (frontend / "package-lock.json").write_text("{}")
        self.run = daily.Run.__new__(daily.Run)
        self.run.directory = self.runtime
        self.run.state = dict(workspace=str(self.runtime), source=str(self.source),
                              frontend=str(frontend), project="test", validationId="test",
                              envFile=str(self.runtime / "compose.env"))
        (self.runtime / "compose.env").touch()
        self.nginx = self.runtime / "stack/deploy/nginx"

    def test_existing_generator_output_preserved_and_certificates_generated(self):
        source_nginx = self.source / "deploy/nginx"
        source_nginx.mkdir(parents=True)
        (source_nginx / "nginx.conf").write_text("source version")
        config = {"services": {service: {} for service in daily.TOPOLOGY}}

        def command(args, name, *unused, **kwargs):
            if name == "generate":
                self.nginx.mkdir(parents=True)
                (self.nginx / "nginx.conf").write_text("generator version")
                (self.runtime / "stack/docker-compose.yml").write_text("{}")

        def compose(*args):
            (self.runtime / "config-private.log").touch()
            return 0, json.dumps(config)

        with patch.object(self.run, "command", side_effect=command) as commands, \
                patch.object(self.run, "compose", side_effect=compose), \
                patch.object(self.run, "save"), patch.object(daily, "validate_config"):
            self.run.generate()
        self.assertEqual((self.nginx / "nginx.conf").read_text(), "generator version")
        certificate_call = next(call for call in commands.call_args_list if call.args[1] == "certificates")
        self.assertEqual(certificate_call.args[0],
                         ["bash", str(self.source / "scripts/generate-certs.sh"), str(self.nginx / "certs")])
        self.assertIn("fileHashes", self.run.state)

    def assert_invalid_nginx_output(self, create_output):
        def command(*args, **kwargs):
            self.nginx.parent.mkdir(parents=True)
            create_output()

        with patch.object(self.run, "command", side_effect=command) as commands, \
                patch.object(self.run, "save"), patch.object(self.run, "compose") as compose:
            with self.assertRaisesRegex(daily.Blocked, "Compose generator must produce a real nginx"):
                self.run.generate()
        self.assertEqual([call.args[1] for call in commands.call_args_list], ["generate"])
        compose.assert_not_called()

    def test_missing_generator_output_fails_before_certificates(self):
        self.assert_invalid_nginx_output(lambda: None)

    def test_file_generator_output_fails_before_certificates(self):
        self.assert_invalid_nginx_output(lambda: self.nginx.write_text("not a directory"))

    @unittest.skipUnless(sys.platform == "linux", "Native Linux symlink support")
    def test_symlink_generator_output_fails_before_certificates(self):
        target = self.runtime / "other-nginx"
        target.mkdir()
        self.assert_invalid_nginx_output(lambda: self.nginx.symlink_to(target, target_is_directory=True))


class PhaseTests(unittest.TestCase):
    def setUp(self):
        self.state = dict(validationId="unique", commit="a" * 40, manifestHash="manifest", harnessHash="harness")
        self.invocation = dict(id="invocation", phase="phase-a", status="finished",
                               startedAt="2026-09-11T14:00:00+00:00", finishedAt="2026-09-11T15:00:00+00:00")
        self.report = dict(self.state, invocationId="invocation", phase="phase-a",
                           startedAt="2026-09-11T14:01:00+00:00", finishedAt="2026-09-11T14:10:00+00:00",
                           status="passed", errors=[], tests=[{"category": "passed", "attempts": [{"status": "passed"}]}])

    def test_distinct_counts_and_flaky(self):
        self.report["tests"] += [
            {"category": "skipped", "attempts": [{"status": "skipped"}],
             "annotations": [{"type": "skip", "description": "unsupported"}]},
            {"category": "did-not-run", "attempts": []},
            {"category": "failed", "attempts": [{"status": "failed"}]},
            {"category": "passed", "outcome": "flaky", "attempts": [{"status": "failed"}, {"status": "passed"}]},
        ]
        self.assertEqual(daily.validate_phase(self.report, self.state, self.invocation, 1),
                         {"passed": 2, "failed": 1, "skipped": 1, "did-not-run": 1, "flaky": 1})

    def test_stale_august_evidence_missing_invocation_and_zero_tests_rejected(self):
        changes = [
            lambda r: r.update(startedAt="2026-08-14T14:00:00+00:00"),
            lambda r: r.update(invocationId="old"),
            lambda r: r.update(validationId="old"),
            lambda r: r.update(manifestHash="old"),
            lambda r: r.update(commit="old"),
            lambda r: r.update(harnessHash="old"),
            lambda r: r.update(tests=[]),
            lambda r: r["tests"][0].update(attempts=[]),
            lambda r: r.update(status="failed"),
            lambda r: r.update(errors=[{"message": "global setup failed"}]),
        ]
        for change in changes:
            with self.subTest(change=change):
                report = copy.deepcopy(self.report)
                change(report)
                with self.assertRaises(daily.Blocked):
                    daily.validate_phase(report, self.state, self.invocation, 0)

    def test_missing_execution_not_success(self):
        self.invocation["status"] = "running"
        with self.assertRaises(daily.Blocked):
            daily.validate_phase(self.report, self.state, self.invocation, 0)

    def test_no_explicit_reason_annotation_is_not_skip(self):
        self.report["tests"].append({"category": "skipped", "attempts": [{"status": "skipped"}]})
        with self.assertRaises(daily.Blocked):
            daily.validate_phase(self.report, self.state, self.invocation, 0)


@unittest.skipUnless(sys.platform == "linux", "Native Linux lifecycle/permissions tests")
class LifecycleTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root_patch = patch.object(daily, "ROOT", Path(self.temp.name) / "daily")
        self.root_patch.start()
        self.env_patch = patch.dict(os.environ, PF_DAILY_HARNESS_HASH="harness", PF_DAILY_HARNESS_REVISION="a" * 40)
        self.env_patch.start()
        self.run = daily.create_run()

    def tearDown(self):
        self.env_patch.stop()
        self.root_patch.stop()
        self.temp.cleanup()

    def test_concurrent_identity_ports_and_fresh_environment_reload(self):
        other = daily.create_run()
        for run in (self.run, other):
            run.state.update(source=str(Path(run.state["workspace"]) / "source"), manifest=manifest())
            versions = Path(run.state["source"]) / "scripts/docker/container-versions.conf"
            versions.parent.mkdir(parents=True)
            versions.write_text('export SDK_TAG="test-sdk"\n')
            run.allocate_environment()
        self.assertNotEqual(self.run.state["project"], other.state["project"])
        self.assertRegex(self.run.state["project"], r"^[a-z0-9-]+$")
        self.assertFalse(set(self.run.state["ports"].values()) & set(other.state["ports"].values()))
        # Reconstruct as the next independent command would, without exporting secrets.
        self.run.state.pop("manifest")
        self.run.save()
        reloaded = daily.Run(self.run.state["validationId"])
        self.assertEqual(reloaded.env["POSTGRES_PASSWORD"], self.run.env["POSTGRES_PASSWORD"])
        self.assertTrue(reloaded.env["PFARM__Setup__BootstrapSecret"] ==
                        self.run.env["PFARM__Setup__BootstrapSecret"],
                        "Independent commands must reload the same bootstrap secret")
        self.assertEqual(reloaded.env["BASE_URL"], self.run.env["BASE_URL"])
        self.assertEqual((self.run.directory / "runtime/secrets.json").stat().st_mode & 0o777, 0o600)
        child = (
            "import importlib.util,pathlib,sys,hashlib;"
            "s=importlib.util.spec_from_file_location('daily',sys.argv[1]);"
            "m=importlib.util.module_from_spec(s);s.loader.exec_module(m);"
            "m.ROOT=pathlib.Path(sys.argv[2]);r=m.Run(sys.argv[3]);"
            "print(hashlib.sha256(r.env['POSTGRES_PASSWORD'].encode()).hexdigest())"
        )
        result = subprocess.run([sys.executable, "-c", child, daily.__file__, str(daily.ROOT),
                                 self.run.state["validationId"]], capture_output=True, text=True, check=True)
        self.assertEqual(result.stdout.strip(),
                         daily.hashlib.sha256(self.run.env["POSTGRES_PASSWORD"].encode()).hexdigest())

    def test_cleanup_failure_visible_and_bounded(self):
        with patch.object(self.run, "owned_resources", side_effect=daily.Blocked("foreign resource")):
            for _ in range(2):
                with self.assertRaisesRegex(daily.Blocked, "foreign resource"):
                    self.run.cleanup()
                self.assertEqual(self.run.state["cleanup"]["status"], "failed")
                self.assertTrue(Path(self.run.state["workspace"]).exists())
            with self.assertRaisesRegex(daily.Blocked, "exhausted"):
                self.run.cleanup()

    def test_cleanup_only_exact_runtime_preserves_evidence_and_other_run(self):
        other = daily.create_run()
        (self.run.directory / "phase-a.log").write_text("current")
        with patch.object(self.run, "owned_resources", return_value=[]):
            self.run.cleanup()
        self.assertFalse(Path(self.run.state["workspace"]).exists())
        self.assertTrue(Path(other.state["workspace"]).exists())
        self.assertEqual((self.run.directory / "phase-a.log").read_text(), "current")
        self.assertEqual(self.run.state["cleanup"]["status"], "complete")

    def test_cleanup_keeps_api_logs_before_teardown(self):
        self.run.state.update(resources={"volumes": {}, "networks": {}}, fileHashes={})
        calls = []

        def compose(args, name, *unused, **kwargs):
            calls.append((name, args, kwargs.get("check", True)))
            if name == "api-logs":
                (self.run.directory / "api-logs.log").write_text("api log")
            return 0, ""

        owned = iter([["running-api"], []])
        with patch.object(self.run, "owned_resources", side_effect=lambda: next(owned)), \
                patch.object(self.run, "compose", side_effect=compose), \
                patch.object(self.run, "command", return_value=(0, "")):
            self.run.cleanup()
        self.assertEqual([name for name, *_ in calls], ["api-logs", "down"])
        self.assertEqual(calls[0][1], ["logs", "--no-color", "--timestamps", "api"])
        self.assertFalse(calls[0][2], "A log capture failure must not block teardown")
        self.assertEqual(self.run.state["apiLogs"]["path"], str(self.run.directory / "api-logs.log"))
        self.assertEqual(self.run.state["apiLogs"]["exitCode"], 0)
        self.assertEqual(self.run.state["cleanup"]["status"], "complete")
        self.assertFalse(Path(self.run.state["workspace"]).exists())
        self.assertEqual(Path(self.run.state["apiLogs"]["path"]).read_text(), "api log",
                         "The API log is a retained run artifact; teardown must not remove it")

    def test_cleanup_api_log_capture_exception_still_tears_down(self):
        self.run.state.update(resources={"volumes": {}, "networks": {}}, fileHashes={})
        self.run.env["E2E_ADMIN_PASSWORD"] = "capture-secret-value"
        names = []

        def compose(args, name, *unused, **kwargs):
            names.append(name)
            if name == "api-logs":
                raise PermissionError("cannot write evidence capture-secret-value")
            return 0, ""

        owned = iter([["running-api"], []])
        with patch.object(self.run, "owned_resources", side_effect=lambda: next(owned)), \
                patch.object(self.run, "compose", side_effect=compose), \
                patch.object(self.run, "command", return_value=(0, "")):
            self.run.cleanup()
        self.assertEqual(names, ["api-logs", "down"], "A capture exception must not skip owned teardown")
        self.assertEqual(self.run.state["cleanup"]["status"], "complete")
        self.assertIsNone(self.run.state["apiLogs"]["exitCode"])
        self.assertIn("cannot write evidence", self.run.state["apiLogs"]["error"])
        self.assertNotIn("capture-secret-value", self.run.state["apiLogs"]["error"])

    def test_cleanup_api_log_ownership_failure_keeps_runtime_and_fails(self):
        self.run.state.update(resources={"volumes": {}, "networks": {}}, fileHashes={})
        runtime = Path(self.run.state["workspace"])
        real_finish = daily.finish_process_record
        # The capture's own process record fails verification in execute()'s finally: by Blocked, by an I/O
        # error while checking (e.g. pidfd_open EMFILE), or the operator interrupts the capture (exit 130),
        # including an interrupt whose log write or process-group kill then fails (R4352-V07).
        cases = (
            ("blocked", daily.Blocked("Run-owned child processes remain; runtime must not be deleted"), 0,
             "Run-owned child processes remain", None),
            ("io", OSError(24, "Too many open files"), 0, "Cannot verify run-owned process cleanup", None),
            ("interrupt", None, 130, "API log capture interrupted", None),
            ("interrupt-write", None, 0, "docker interrupted; runtime must not be deleted", "write"),
            ("interrupt-kill", None, 0, "docker interrupted; runtime must not be deleted", "kill"),
        )
        for label, failure, exit_code, message, interrupted in cases:
            with self.subTest(label):
                self.run.state["cleanup"] = {}
                self.run.state.pop("apiLogs", None)
                for record in (self.run.directory / "processes").glob("*.json"):
                    record.unlink()  # The previous case's capture record was deliberately left unverified.
                names = []

                def compose(args, name, *unused, **kwargs):
                    names.append(name)
                    if name == "api-logs":
                        # Run the real execute() so its finally verifies the capture's own process record.
                        return daily.execute(["docker", "logs"], self.temp.name, {}, log=self.run.directory /
                                             "api-logs.log", check=False, owner=self.run.directory)
                    return 0, ""

                def finish(path, allow_pending=False):
                    if allow_pending and failure is not None:
                        raise failure
                    if allow_pending:
                        record = daily.read_json(path)
                        record.update(status="complete")
                        daily.write_json(path, record)
                        return None
                    return real_finish(path, allow_pending)

                write_text = Path.write_text

                def write(path, *args, **kwargs):
                    if interrupted == "write" and path.name == "api-logs.log":
                        raise OSError(28, "No space left on device", str(path))
                    return write_text(path, *args, **kwargs)

                killpg = OSError(1, "Operation not permitted") if interrupted == "kill" else None
                with patch.object(self.run, "owned_resources", return_value=["running-api"]), \
                        patch.object(self.run, "compose", side_effect=compose), \
                        patch.object(self.run, "command", return_value=(0, "")) as command, \
                        patch.object(daily, "finish_process_record", side_effect=finish), \
                        patch.object(Path, "write_text", write), \
                        patch.object(daily.os, "killpg", side_effect=killpg), \
                        patch.object(daily.subprocess, "Popen") as popen:
                    popen.return_value.communicate.return_value = (b"", b"")
                    if interrupted:
                        popen.return_value.communicate.side_effect = [KeyboardInterrupt(), (b"", b"")]
                    popen.return_value.returncode = exit_code
                    with self.assertRaisesRegex(daily.Blocked, message):
                        self.run.cleanup()
                self.assertEqual(names, ["api-logs"], "Unverified ownership must not proceed to teardown")
                command.assert_not_called()
                self.assertTrue(runtime.exists(), "The runtime must be kept for retry or operator intervention")
                saved = daily.read_json(self.run.directory / "state.json")
                self.assertEqual(saved["cleanup"]["status"], "failed")
                self.assertIn(message, saved["cleanup"]["error"])
                self.assertNotIn("error", saved.get("apiLogs") or {}, "Ownership failure is not a capture error")

    def test_execute_finishes_record_when_timeout_kill_fails(self):
        finished = []
        with patch.object(daily.subprocess, "Popen") as popen, \
                patch.object(daily.os, "killpg", side_effect=ProcessLookupError(3, "No such process")), \
                patch.object(daily, "finish_process_record",
                             side_effect=lambda path, allow_pending=False: finished.append(allow_pending)):
            popen.return_value.communicate.side_effect = daily.subprocess.TimeoutExpired("docker", 1)
            with self.assertRaises(ProcessLookupError):
                daily.execute(["docker", "logs"], self.temp.name, {}, timeout=1, check=False,
                              owner=self.run.directory)
        self.assertEqual(finished, [True], "A failed kill must still verify the command's process record")

    def test_cleanup_retry_records_failed_capture_and_keeps_successful_one(self):
        self.run.state.update(resources={"volumes": {}, "networks": {}}, fileHashes={})
        codes = iter([124, 0])
        names = []

        def compose(args, name, *unused, **kwargs):
            names.append(name)
            if name == "api-logs":
                return next(codes), ""
            raise daily.Blocked("partial teardown")

        with patch.object(self.run, "owned_resources", return_value=["running-api"]), \
                patch.object(self.run, "compose", side_effect=compose):
            for expected in (124, 0):
                with self.assertRaisesRegex(daily.Blocked, "partial teardown"):
                    self.run.cleanup()
                self.assertEqual(self.run.state["apiLogs"]["exitCode"], expected)
            self.run.state["cleanup"]["attempts"] = 0
            with self.assertRaisesRegex(daily.Blocked, "partial teardown"):
                self.run.cleanup()
        self.assertEqual(names, ["api-logs", "down", "api-logs", "down", "down"])
        self.assertEqual(self.run.state["apiLogs"]["exitCode"], 0)

    def test_run_lock_prevents_foreign_command(self):
        with daily.lock(self.run.directory / "command.lock"):
            with self.assertRaisesRegex(daily.Blocked, "Another command"):
                with daily.lock(self.run.directory / "command.lock"):
                    self.fail("Lock incorrectly acquired")

    def test_main_loads_mutable_state_only_after_lock(self):
        self.run.state["cleanup"]["status"] = "complete"
        self.run.save()
        constructor = daily.Run
        def checked(*args, **kwargs):
            with self.assertRaisesRegex(daily.Blocked, "Another command"):
                with daily.lock(self.run.directory / "command.lock"):
                    self.fail("State loaded outside lock")
            return constructor(*args, **kwargs)
        with patch.object(daily, "Run", side_effect=checked), \
                patch.object(sys, "argv", ["daily", "status", "--run-id", self.run.state["validationId"]]):
            self.assertEqual(daily.main(), 0)

    def test_cleanup_recovers_secret_file_before_hash_checkpoint(self):
        daily.write_json(Path(self.run.state["workspace"]) / "secrets.json", {"POSTGRES_PASSWORD": "test"})
        with self.assertRaisesRegex(daily.Blocked, "incomplete"):
            daily.Run(self.run.state["validationId"])
        recovered = daily.Run(self.run.state["validationId"], cleanup_only=True)
        with patch.object(recovered, "owned_resources", return_value=[]):
            recovered.cleanup()
        self.assertEqual(recovered.state["cleanup"]["status"], "complete")
        self.assertFalse(Path(recovered.state["workspace"]).exists())

    def test_failed_spawn_does_not_leave_ambiguous_intent(self):
        with self.assertRaises(FileNotFoundError):
            daily.execute(["true"], str(Path(self.temp.name) / "absent"), {}, owner=self.run.directory)
        with patch.object(self.run, "owned_resources", return_value=[]):
            self.run.cleanup()
        self.assertEqual(self.run.state["cleanup"]["status"], "complete")

    def test_failed_log_write_still_finishes_process_record(self):
        unwritable = Path(self.temp.name) / "missing-directory" / "capture.log"
        with self.assertRaises(FileNotFoundError):
            daily.execute(["true"], self.temp.name, {}, log=unwritable, owner=self.run.directory)
        records = [daily.read_json(path) for path in (self.run.directory / "processes").glob("*.json")]
        self.assertEqual([record["status"] for record in records], ["complete"])

    def test_prepared_status_can_resume_before_deployment_without_claiming_health(self):
        self.run.state["steps"]["prepare"] = {"status": "complete"}
        with patch.object(daily, "Run", return_value=self.run), \
                patch.object(sys, "argv", ["daily", "status", "--run-id", self.run.state["validationId"]]), \
                patch.object(self.run, "verify_files") as verify, \
                patch.object(self.run, "owned_resources", return_value=[]), \
                patch.object(self.run, "health") as health:
            self.assertEqual(daily.main(), 0)
        verify.assert_called_once()
        health.assert_not_called()
        self.assertNotIn("health", self.run.state)

    def test_hard_killed_parent_children_cleaned_foreign_process_untouched(self):
        ready = Path(self.run.state["workspace"]) / "child-ready"
        child = ("import pathlib,subprocess,sys,time;"
                 "subprocess.Popen([sys.executable,'-c','import time;time.sleep(60)']);"
                 f"pathlib.Path({str(ready)!r}).touch();time.sleep(60)")
        parent = ("import importlib.util,os;"
                  f"s=importlib.util.spec_from_file_location('daily',{daily.__file__!r});"
                  "m=importlib.util.module_from_spec(s);s.loader.exec_module(m);"
                  f"m.execute([{sys.executable!r},'-c',{child!r}],{self.temp.name!r},os.environ,"
                  f"owner={str(self.run.directory)!r})")
        foreign = subprocess.Popen([sys.executable, "-c", "import time;time.sleep(60)"])
        process = subprocess.Popen([sys.executable, "-c", parent])
        try:
            deadline = time.monotonic() + 10
            while not ready.exists() and time.monotonic() < deadline:
                time.sleep(0.05)
            self.assertTrue(ready.exists(), "Child did not register/start")
            process.kill()
            process.wait(timeout=5)
            records = list((self.run.directory / "processes").glob("*.json"))
            self.assertEqual(len(records), 1)
            self.assertTrue(daily.owned_processes(daily.read_json(records[0])))
            with patch.object(self.run, "owned_resources", return_value=[]):
                self.run.cleanup()
            self.assertFalse(daily.owned_processes(daily.read_json(records[0])))
            self.assertIsNone(foreign.poll())
            self.assertEqual(self.run.state["cleanup"]["status"], "complete")
        finally:
            if process.poll() is None:
                process.kill()
                process.wait(timeout=5)
            for path in (self.run.directory / "processes").glob("*.json"):
                daily.finish_process_record(path, allow_pending=True)
            foreign.terminate()
            foreign.wait(timeout=5)

    def session_member(self, token, code="import time;time.sleep(60)", ready=lambda stat, fields: True):
        member = subprocess.Popen([sys.executable, "-c", code],
                                  env=dict(os.environ, PF_DAILY_PROCESS_TOKEN=token), start_new_session=True)
        self.addCleanup(member.wait, timeout=5)
        self.addCleanup(member.kill)
        stat = Path(f"/proc/{member.pid}/stat")
        deadline = time.monotonic() + 10
        while not ready(stat, stat.read_bytes().rsplit(b")", 1)[1].split()) and time.monotonic() < deadline:
            time.sleep(0.02)
        prefix, fields = stat.read_bytes().rsplit(b")", 1)
        fields = fields.split()
        self.assertTrue(ready(stat, fields), "Session member did not reach the expected state")
        return member, stat, prefix, fields

    def test_exiting_session_member_waits_but_live_uninspectable_member_blocks(self):
        token = uuid.uuid4().hex
        # comm holds ')', spaces and invalid UTF-8 so stat parsing must split on the last ')' as bytes.
        comm = b"pf) R 1 \xff"
        code = f"import pathlib,time;pathlib.Path('/proc/self/comm').write_bytes({comm!r});time.sleep(60)"
        member, stat, prefix, fields = self.session_member(
            token, code, lambda stat, fields: stat.with_name("comm").read_bytes() == comm + b"\n")
        record = {"token": token, "pid": member.pid, "startTicks": fields[19].decode()}
        pf_exiting = 0x4  # Linux include/linux/sched.h, independent of the harness constant
        exiting_stat = prefix + b") " + b" ".join(fields[:6] + [str(int(fields[6]) | pf_exiting).encode()] +
                                                  fields[7:]) + b"\n"
        read_bytes = Path.read_bytes
        leader_task = stat.parent / "task" / str(member.pid)

        def proc(environ, dying):
            # The single-threaded leader is visible as /proc/<pid> and /proc/<pid>/task/<pid>.
            def data(path):
                if dying and path in (stat, leader_task / "stat"):
                    return exiting_stat
                if path not in (stat.with_name("environ"), leader_task / "environ"):
                    return read_bytes(path)
                if environ is None:
                    raise PermissionError(13, "Permission denied", str(path))
                return environ
            return patch.object(Path, "read_bytes", data)

        # Past exit_mm(), environ is root-owned (EACCES) or reads empty while stat still shows R.
        marker = f"PF_DAILY_PROCESS_TOKEN={token}".encode()
        for environ in (None, b""):
            with proc(environ, dying=True):
                self.assertEqual(daily.group_ownership(stat.parent, marker), "exiting")
                self.assertIn(member.pid, daily.owned_processes(record))
        with proc(None, dying=False), self.assertRaisesRegex(daily.Blocked, "Cannot inspect"):
            daily.owned_processes(record)
        with proc(b"", dying=False), self.assertRaisesRegex(daily.Blocked, "lost its ownership token"):
            daily.owned_processes(record)
        self.assertEqual(daily.owned_processes(record), [member.pid])
        self.assertFalse(daily.exiting(stat.parent))
        self.assertTrue(daily.exiting(Path(self.temp.name) / "vanished"), "A vanished task has exited")

    def test_zombie_leader_group_stays_owned_until_every_thread_exits(self):
        token = uuid.uuid4().hex
        # The leader thread exits while two workers keep running: /proc/<pid> reports Z, num_threads 3.
        code = ("import ctypes,threading,time;"
                "[threading.Thread(target=time.sleep,args=(60,)).start() for _ in range(2)];"
                "ctypes.CDLL(None).pthread_exit(None)")
        member, stat, _, fields = self.session_member(
            token, code, lambda stat, fields: fields[0] == b"Z" and fields[17] == b"3")
        workers = [int(task.name) for task in (stat.parent / "task").iterdir() if int(task.name) != member.pid]
        self.assertEqual(len(workers), 2)
        processes = self.run.directory / "processes"
        processes.mkdir(exist_ok=True)
        path = processes / f"{token}.json"
        daily.write_json(path, {"validationId": self.run.directory.name, "token": token, "status": "running",
                                "bootId": Path("/proc/sys/kernel/random/boot_id").read_text().strip(),
                                "pid": member.pid, "startTicks": fields[19].decode()})
        record = daily.read_json(path)
        read_bytes = Path.read_bytes

        def vanishing(tids):
            def data(task_path):
                if task_path.name == "environ" and task_path.parent.parent.name == "task" and \
                        int(task_path.parent.name) in tids:
                    raise ProcessLookupError(3, "No such process", str(task_path))
                return read_bytes(task_path)
            return patch.object(Path, "read_bytes", data)

        # A worker exiting mid-inspection must not hide the group: inspect another, else keep it owned.
        for tids in ({workers[0]}, {workers[1]}, set(workers)):
            with vanishing(tids):
                self.assertEqual(daily.owned_processes(record), [member.pid])
        self.assertEqual(daily.owned_processes(record), [member.pid])
        daily.finish_process_record(path)
        self.assertEqual(member.wait(timeout=5), -15, "Cleanup must terminate the live thread group")
        self.assertEqual(daily.read_json(path)["status"], "complete")

    def test_marked_non_member_with_exiting_leader_is_found_through_live_thread(self):
        token = uuid.uuid4().hex
        code = "import threading,time;threading.Thread(target=time.sleep,args=(60,)).start();time.sleep(60)"
        member, stat, prefix, fields = self.session_member(token, code, lambda stat, fields: fields[17] == b"2")
        leader_task = stat.parent / "task" / str(member.pid)
        pf_exiting = 0x4  # Linux include/linux/sched.h, independent of the harness constant
        exiting_stat = prefix + b") " + b" ".join(fields[:6] + [str(int(fields[6]) | pf_exiting).encode()] +
                                                  fields[7:]) + b"\n"
        read_bytes = Path.read_bytes

        def data(path):
            # Past exit_mm() the leader still reports R, but its environ is root-owned.
            if path in (stat, leader_task / "stat"):
                return exiting_stat
            if path in (stat.with_name("environ"), leader_task / "environ"):
                raise PermissionError(13, "Permission denied", str(path))
            return read_bytes(path)

        # Without a session pid the process is not a member; only its marker can make it owned.
        with patch.object(Path, "read_bytes", data):
            self.assertEqual(daily.owned_processes({"token": token}), [member.pid])

    def test_resume_exhausted_or_interrupted_step_does_not_run(self):
        calls = []
        self.run.step("prepare", lambda: calls.append(1))
        with self.assertRaisesRegex(daily.Blocked, "exhausted"):
            self.run.step("prepare", lambda: calls.append(2))
        self.run.state["steps"]["deploy"] = {"status": "running"}
        with self.assertRaisesRegex(daily.Blocked, "Interrupted"):
            self.run.step("deploy", lambda: calls.append(3))
        self.assertEqual(calls, [1])

    def test_health_failure_prevents_phase_invocation(self):
        self.run.state["steps"]["deploy"] = {"status": "complete"}
        with patch.object(self.run, "health", side_effect=daily.Blocked("unhealthy")):
            with self.assertRaisesRegex(daily.Blocked, "unhealthy"):
                self.run.phase("phase-a")
        self.assertEqual(self.run.state["phases"], {})
        self.assertIsNone(self.run.summary()["phases"]["phase-a"]["counts"])

    def test_acceptance_provenance_uses_ipv4_http_binding(self):
        run = self.run
        run.state.update(source=self.temp.name, commit="a" * 40, manifest=manifest(),
                         ports={"HTTP_PORT": 31000})
        containers = [{
            "Config": {
                "Labels": {"com.docker.compose.service": service},
                "Image": run.state["manifest"]["images"].get(
                    "moonraker-emulator" if service.startswith("moonraker-") else service, {}
                ).get("reference", "test-image"),
            },
            "State": {"Status": "running", "Health": {"Status": "healthy"}, "StartedAt": "started"},
            "Id": service,
            "Image": "test-image",
        } for service in daily.TOPOLOGY]
        with patch.object(run, "verify_files"), \
                patch.object(run, "owned_resources", return_value=containers), \
                patch.object(run, "command", return_value=(0, "")) as command, \
                patch.object(run, "save"):
            run.health()

        args = command.call_args.args[0]
        self.assertEqual(args[args.index("--base-url") + 1], "http://127.0.0.1:31000")

    def test_interrupted_partial_evidence_cannot_authorize_phase_b(self):
        for code, status in ((124, "interrupted"), (130, "failed"), (1, "timedout")):
            with self.subTest(code=code, status=status):
                run = daily.create_run()
                run.state.update(commit="a" * 40, manifestHash="manifest", frontend=self.temp.name,
                                 playwrightConfig="config", steps={"deploy": {"status": "complete"}})
                def interrupted(args, cwd, env, *unused, **kwargs):
                    daily.write_json(env["PF_DAILY_RESULT"], dict(
                        validationId=env["PF_DAILY_ID"], invocationId=env["PF_DAILY_INVOCATION"],
                        phase=env["PF_DAILY_PHASE"], commit=env["PF_DAILY_COMMIT"],
                        manifestHash=env["PF_DAILY_MANIFEST_HASH"], harnessHash=env["PF_DAILY_HARNESS_HASH"],
                        startedAt=daily.now(), finishedAt=daily.now(), status=status, errors=[],
                        tests=[{"category": "passed", "attempts": [{"status": "passed"}]},
                               {"category": "did-not-run", "attempts": []}]))
                    return code, ""
                with patch.object(run, "health"), patch.object(run, "fixtures"), \
                        patch.object(daily, "execute", side_effect=interrupted):
                    with self.assertRaisesRegex(daily.Blocked, "partial evidence retained"):
                        run.phase("phase-a")
                    self.assertTrue((run.directory / "phase-a.json").exists())
                    with self.assertRaisesRegex(daily.Blocked, "partial evidence cannot authorize"):
                        run.phase("phase-b")
                self.assertNotIn("phase-b", run.state["phases"])
                self.assertIsNone(run.summary()["phases"]["phase-a"]["counts"])

    def test_exit_status_logging_and_bounded_timeout(self):
        log = self.run.directory / "child.log"
        code, output = daily.execute(["bash", "-lc", "printf 'literal $dollar\\n'; exit 19"],
                                    self.temp.name, os.environ, log=log, check=False)
        self.assertEqual(code, 19)
        self.assertEqual(output, log.read_text())
        code, _ = daily.execute(["bash", "-lc", "sleep 30"], self.temp.name,
                                os.environ, timeout=0.05, log=log, check=False)
        self.assertEqual(code, 124)

    def test_interrupt_status_is_not_timeout(self):
        with patch.object(daily.subprocess, "Popen") as popen, patch.object(daily.os, "killpg"):
            popen.return_value.communicate.side_effect = [KeyboardInterrupt(), (b"partial", b"interrupted")]
            code, output = daily.execute(["fake"], self.temp.name, {}, check=False)
        self.assertEqual((code, output), (130, "partial"))

    def test_run_interrupt_cleans_up_without_starting_next_phase(self):
        self.run.state["steps"] = {"prepare": {"status": "complete"}, "deploy": {"status": "complete"}}
        with patch.object(daily, "Run", return_value=self.run), \
                patch.object(sys, "argv", ["daily", "run", "--run-id", self.run.state["validationId"]]), \
                patch.object(self.run, "health"), patch.object(self.run, "cleanup") as cleanup, \
                patch.object(self.run, "phase", side_effect=daily.Blocked("interrupted")) as phase:
            self.assertEqual(daily.main(), 1)
        phase.assert_called_once_with("phase-a")
        cleanup.assert_called_once()

    def test_executed_unclassified_failure_retains_counts_without_inventing_defect(self):
        counts = {"passed": 50, "failed": 1, "skipped": 0, "did-not-run": 3, "flaky": 0}
        self.run.state["phases"]["phase-a"] = {"status": "finished"}
        with patch.object(self.run, "phase_summary", return_value=counts):
            summary = self.run.summary()
        self.assertEqual(summary["phases"]["phase-a"]["counts"], counts)
        self.assertTrue(summary["requiresAgentClassification"])
        self.assertNotIn("outcome", summary)
        self.assertIsNone(summary["blocker"])

    def test_foreign_container_blocks_cleanup_before_down(self):
        container = {"Config": {"Labels": {daily.LABEL: "another-run"}}}
        calls = []
        def command(args, name, **kwargs):
            calls.append(args)
            return 0, json.dumps([container]) if "inspect" in args else "foreign-id"
        with patch.object(self.run, "command", side_effect=command):
            (self.run.directory / "inspect-private.log").touch()
            with self.assertRaisesRegex(daily.Blocked, "Foreign container"):
                self.run.cleanup()
        self.assertFalse(any("down" in call for call in calls))


class ConfigTests(unittest.TestCase):
    def test_token_environment_values_redacted(self):
        self.assertEqual(daily.redact("opaque-access-value", {"GH_TOKEN": "opaque-access-value"}),
                         "[REDACTED]")

    def test_overlay_isolates_network_and_volumes_without_changing_aliases(self):
        config = {
            "services": {service: {"networks": {"farm": {"aliases": ["discovery-voron"]}}}
                         for service in daily.TOPOLOGY},
            "networks": {"farm": {"name": "shared-network"}},
            "volumes": {"profiles": {"name": "shared-profiles"}},
        }
        state = {"project": "run-one", "validationId": "run-one"}
        overlay = daily.ownership_overlay(config, state)
        self.assertEqual(overlay["networks"]["farm"]["name"], "run-one-farm")
        self.assertEqual(overlay["volumes"]["profiles"]["name"], "run-one-profiles")
        self.assertNotIn("networks", overlay["services"]["moonraker-ready"])
        self.assertEqual(config["services"]["moonraker-ready"]["networks"]["farm"]["aliases"], ["discovery-voron"])
        config["networks"]["farm"]["external"] = True
        with self.assertRaises(daily.Blocked):
            daily.ownership_overlay(config, state)

    def test_secrets_redacted(self):
        env = {"POSTGRES_PASSWORD": "private-value", "Jwt__Key": "secret-key"}
        self.assertEqual(daily.redact("private-value secret-key Bearer abc.def.ghi", env),
                         "[REDACTED] [REDACTED] Bearer [REDACTED]")


if __name__ == "__main__":
    unittest.main()
