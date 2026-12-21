import json
import os
import re
import types
from pathlib import Path
import struct
import tempfile
import unittest
import zlib
import proof


def chunk(kind, body):
    return struct.pack(">I", len(body))+kind+body+struct.pack(">I", zlib.crc32(kind+body))


def png(width, height, exif=None):
    rows = b"".join(b"\0"+bytes(width*3) for _ in range(height))
    parts = [chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0))]
    if exif is not None:
        parts.append(chunk(b"eXIf", exif))
    return b"\x89PNG\r\n\x1a\n"+b"".join(parts+[chunk(b"IDAT", zlib.compress(rows)), chunk(b"IEND", b"")])


def orientation(value):
    return b"MM\0*\0\0\0\x08\0\x01"+struct.pack(">HHIHH", 0x0112, 3, 1, value, 0)+bytes(4)


class LaneTests(unittest.TestCase):
    def test_lane_selectors(self):
        self.assertEqual(len(proof.selectors("strict", "iPhone")), 4)
        self.assertEqual(proof.selectors("strict", "iPad"), proof.selectors("strict", "iPhone"))
        self.assertEqual(len(proof.selectors("capture-after", "iPhone")), 8)
        self.assertEqual(len(proof.selectors("capture-after", "iPad")), 6)
        self.assertEqual(proof.selectors("capture-before", "iPhone"), proof.selectors("capture-before", "iPad"))
        self.assertEqual(len(proof.selectors("capture-before", "iPad")), 5)
        self.assertNotIn(proof.CAT+"testOriginalHistoryLandscapeDragAX5", proof.selectors("capture-after", "iPad"))
        for selector in proof.selectors("strict", None):
            self.assertFalse(selector.split("/")[1].startswith("testOriginal"))

    def test_strict_lane_builds_no_overlay_and_capture_lanes_build_both(self):
        self.assertEqual(proof.plans("strict"), ["CatalogVisualAccessibility"])
        self.assertEqual(proof.plans("capture-after"), ["CatalogVisualAccessibility", "PrintFarmer"])
        _, _, _, _, shots, shift = proof.LANES["strict"]
        self.assertEqual((shots, shift), (proof.STRICT_SHOTS, proof.BASE_SHIFT))
        for lane in ("capture-before", "capture-after"):
            self.assertEqual(proof.LANES[lane][4:], (proof.OVERLAYS["O-R1R4"][2], proof.OVERLAYS["O-CP01"][2]))

    def test_unset_day_fails_closed(self):
        old = proof.DAY
        try:
            proof.DAY = ""
            with self.assertRaises(ValueError):
                proof.utc_day("test")
        finally:
            proof.DAY = old

    def test_condition_five_identifiers(self):
        for text in ("certificateTrustSheet", "serversList", "serverEditor.cancel", "inventory.filter.more",
                     'Tap "tab.filament" Button', "addFirstServerView"):
            with self.subTest(text=text):
                self.assertTrue(proof.FORBIDDEN.search(text))
        for text in ("jobList.history.done", "tab.queue", "job.row.30000000", "Job History"):
            with self.subTest(text=text):
                self.assertIsNone(proof.FORBIDDEN.search(text))

    def test_issue_lines_are_one_based(self):
        event = {"name": {"_value": "issueEmitted"}, "structuredPayload": {
            "severity": {"_value": "testFailure"},
            "issue": {"message": {"_value": "never reached Job History"},
                      "testCaseName": {"_value": "CatalogVisualAccessibilityUITests.testOriginalHistoryLarge()"},
                      "sourceCodeContext": {"location": {"filePath": {"_value": "x"}}},
                      "documentLocationInCreatingWorkspace": {"url": {"_value":
                          "file:///a/AppStoreScreenshotUITests.swift#StartingLineNumber=1961&EndingLineNumber=1961"}}}}}
        with tempfile.TemporaryDirectory() as root:
            Path(root, "Run.events.jsonl").write_text(json.dumps(event)+"\n")
            (found,), bad = proof.issues(Path(root))
        self.assertEqual(bad, [])
        self.assertEqual(found["oneBasedLine"], 1962)
        self.assertEqual(found["message"], "never reached Job History")
        self.assertTrue(found["file"].endswith("AppStoreScreenshotUITests.swift"))

    def test_one_bad_event_line_is_a_problem_not_a_lost_stream(self):
        with tempfile.TemporaryDirectory() as root:
            Path(root, "Run.events.jsonl").write_text(issue_event(10)+'{"name": \n'+issue_event(20))
            found, bad = proof.issues(Path(root))
        self.assertEqual([f["oneBasedLine"] for f in found], [11, 21])
        self.assertEqual(len(bad), 1)
        self.assertTrue(bad[0].startswith("event line 2: JSONDecodeError"))


class ImageTests(unittest.TestCase):
    def write(self, data):
        handle = tempfile.NamedTemporaryFile(suffix=".png", delete=False)
        handle.write(data)
        handle.close()
        self.addCleanup(os.unlink, handle.name)
        return Path(handle.name)

    def test_png_facts_record_extents_and_exif_without_judging(self):
        facts = proof.png_facts(self.write(png(12, 26, orientation(8))))
        self.assertEqual((facts["width"], facts["height"], facts["exifOrientation"], facts["valid"]), (12, 26, 8, True))
        self.assertIsNone(proof.png_facts(self.write(png(26, 12)))["exifOrientation"])
        self.assertFalse(proof.png_facts(self.write(png(4, 4)[:-3]))["valid"])
        self.assertFalse(proof.png_facts(self.write(b"\xff\xd8\xff"))["valid"])


UUID = "AAAAAAAA-1111-2222-3333-444444444444"
TOP = proof.git("rev-parse", "--show-toplevel")


def timing(code, **changes):
    attempt = dict(attempt=1, exit_code=code, xcodebuild_exit_code=code, stream_error=None, termination_reason=None)
    record = dict(exit_code=code, xcodebuild_exit_codes=[code], attempt_results=[attempt], max_attempts_per_test=1,
                  retry_selectors=[], attempts_by_test={"T()": [{"identifier": "T()", "status": "Success"}]},
                  stream_error=None, termination_reason=None)
    for key, value in changes.items():
        (attempt if key.startswith("attempt.") else record)[key.removeprefix("attempt.")] = value
    return record


def issue_event(line):
    return json.dumps({"name": {"_value": "issueEmitted"}, "structuredPayload": {
        "severity": {"_value": "testFailure"},
        "issue": {"message": {"_value": "never reached Job History"}, "testCaseName": {"_value": "T()"},
                  "documentLocationInCreatingWorkspace": {"url": {"_value":
                      "file:///a/AppStoreScreenshotUITests.swift#StartingLineNumber=%d" % line}}}}})+"\n"


def export(current, files):
    exports = current/"exports"
    exports.mkdir(parents=True, exist_ok=True)
    items = []
    for number, (title, body) in enumerate(files):
        (exports/("f%d.bin" % number)).write_bytes(body)
        items.append(dict(suggestedHumanReadableName=title, exportedFileName="f%d.bin" % number, deviceId="UDID",
                          configurationName="Default", isAssociatedWithFailure=False, timestamp=100.0-number))
    (exports/"manifest.json").write_text(json.dumps([dict(testIdentifier="T()", attachments=items)]))


def geometry_json():
    frame = [[0, 0], [10, 10]]
    return dict(window=frame, sheet=frame, bar=frame, list=frame, done=frame, ids=["job.row.1"], rows=[frame])


# The exact 9e26daac Receipt keys (L61-69): no pngBytes.
CP01_RECEIPT = dict(arguments=["--uitesting"], before=geometry_json(), after=geometry_json(),
                    orientation="landscapeLeft", zone="America/Los_Angeles", gmtBefore="2026-12-20",
                    gmtAfter="2026-12-20", offset=-28800, comparisons=3, seconds=2.5, confirmed=True)


def export_o_r1r4(current, record_bytes=None, original=None, extra=()):
    """A source-faithful O-R1R4 export: original PNG, its record and hierarchy, plus XCTest's own screenshot."""
    exports = current/"exports"
    exports.mkdir(parents=True, exist_ok=True)
    data = png(12, 26) if original is None else original
    record = json.dumps(dict(pngBytes=len(data) if record_bytes is None else record_bytes, confirmed=True,
                             zone="America/Los_Angeles", gmtBefore="x", gmtAfter="x",
                             arguments=["-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryL"]))
    files = [("4166-original-large_0_%s.png" % UUID, data), ("4166-original-large-record_0_%s.txt" % UUID,
                                                               record.encode()),
             ("4166-original-large-hierarchy_0_%s.txt" % UUID, b"Window"), *extra]
    items = []
    for number, (title, body) in enumerate(files):
        (exports/("f%d.bin" % number)).write_bytes(body)
        items.append(dict(suggestedHumanReadableName=title, exportedFileName="f%d.bin" % number, deviceId="UDID",
                          configurationName="Native candidates", isAssociatedWithFailure=False,
                          timestamp=100.0-number))
    (exports/"manifest.json").write_text(json.dumps([dict(testIdentifier="T()", attachments=items)]))


class IntegrityTests(unittest.TestCase):
    def setUp(self):
        self.addCleanup(os.chdir, os.getcwd())
        os.chdir(TOP)
        root = tempfile.TemporaryDirectory()
        self.addCleanup(root.cleanup)
        self.current = Path(root.name)
        (self.current/"test.log").write_text("Test Suite passed")

    def integrity(self, **kwargs):
        export_o_r1r4(self.current, **kwargs)
        attachments, breaches, checks, integrity = proof.receipts(self.current, "iPhone", "UDID", proof.CAT+"x",
                                                                  "capture-after", "CatalogVisualAccessibility")
        self.assertEqual(len(attachments), 3)
        self.assertEqual([a["manifestIndex"] for a in attachments], [1, 2, 3])
        return integrity

    def test_matching_record_has_no_integrity_problem(self):
        self.assertEqual(self.integrity(), [])

    def receipts(self, files):
        export(self.current, files)
        return proof.receipts(self.current, "iPhone", "UDID", proof.LANDSCAPE, "capture-after", "PrintFarmer")

    def test_o_cp01_confirmed_receipt_without_png_bytes_is_valid(self):
        attachments, _, _, integrity = self.receipts([
            ("4166-landscape-original_0_%s.png" % UUID, png(26, 12)),
            ("4166-landscape-record_0_%s.txt" % UUID, json.dumps(CP01_RECEIPT).encode()),
            ("4166-landscape-hierarchy_0_%s.txt" % UUID, b"Window")])
        self.assertEqual(integrity, [])
        check = attachments[1]["recordCheck"]
        self.assertEqual((check["pngBytes"], check["pngBytesMatch"], check["original"]),
                         (None, None, attachments[0]["file"]))

    def test_each_overlay_record_needs_its_own_original(self):
        _, _, _, integrity = self.receipts([
            ("4166-original-large_0_%s.png" % UUID, png(12, 26)),
            ("4166-landscape-record_0_%s.txt" % UUID, json.dumps(CP01_RECEIPT).encode())])
        self.assertEqual(integrity, ["4166-landscape-record_0_%s.txt: missing original" % UUID])
        # 4166-landscape-original is never a fallback for an O-R1R4 record.
        self.clear_exports()
        _, _, _, integrity = self.receipts([
            ("4166-landscape-original_0_%s.png" % UUID, png(26, 12)),
            ("4166-original-xxxl-record_0_%s.txt" % UUID, json.dumps(dict(pngBytes=4)).encode())])
        self.assertEqual(integrity, ["4166-original-xxxl-record_0_%s.txt: missing original" % UUID])

    def clear_exports(self):
        import shutil
        shutil.rmtree(self.current/"exports")

    def test_o_cp01_timeout_without_record_is_valid(self):
        _, _, _, integrity = self.receipts([("4166-landscape-previous_0_%s.png" % UUID, png(26, 12)),
                                            ("4166-landscape-last_0_%s.png" % UUID, png(26, 13))])
        self.assertEqual(integrity, [])

    def test_o_r1r4_timeout_record_maps_to_last(self):
        last = png(13, 26)
        record = dict(pngBytes=len(last), confirmed=False, zone="America/Los_Angeles", gmtBefore="x", gmtAfter="x")
        attachments, _, _, integrity = self.receipts([
            ("4166-original-ax5-previous_0_%s.png" % UUID, png(12, 26)),
            ("4166-original-ax5-last_0_%s.png" % UUID, last),
            ("4166-original-ax5-record_0_%s.txt" % UUID, json.dumps(record).encode()),
            ("4166-original-ax5-hierarchy_0_%s.txt" % UUID, b"Window")])
        self.assertEqual(integrity, [])
        self.assertEqual(attachments[2]["recordCheck"]["original"], attachments[1]["file"])
        self.assertTrue(attachments[2]["recordCheck"]["pngBytesMatch"])

    def test_structural_record_failures_fail_closed(self):
        self.assertIn("pngBytes 7 != original", self.integrity(record_bytes=7)[0])
        self.assertIn("invalid PNG original", self.integrity(original=png(12, 26)[:-6])[0])

    def o_r1r4_without_png_bytes(self, variant, state, confirmed):
        # The exact 75ecd794 HistoryRecord keys (L1814-1822, encoded at L1874-1882) with pngBytes removed.
        geometry = dict(geometry_json(), doneCount=1, doneLabel="Done", menus=0)
        return json.dumps(dict(variant=variant, state=state, orientation="portrait", deviceOrientation="1",
                               zone="America/Los_Angeles", gmtBefore="2026-12-21", gmtAfter="2026-12-21",
                               arguments=["--uitesting"], before=geometry, after=geometry, comparisons=3,
                               seconds=2.5, confirmed=confirmed, gesture=[[1, 2]])).encode()

    def test_o_r1r4_confirmed_record_without_png_bytes_fails_closed(self):
        attachments, _, _, integrity = self.receipts([
            ("4166-original-large_0_%s.png" % UUID, png(12, 26)),
            ("4166-original-large-record_0_%s.txt" % UUID, self.o_r1r4_without_png_bytes("large", "open", True)),
            ("4166-original-large-hierarchy_0_%s.txt" % UUID, b"Window")])
        self.assertEqual(integrity, ["4166-original-large-record_0_%s.txt: missing pngBytes" % UUID])
        check = attachments[1]["recordCheck"]
        self.assertEqual((check["original"], check["pngBytes"], check["pngBytesMatch"]),
                         (attachments[0]["file"], None, False))

    def test_o_r1r4_timeout_record_without_png_bytes_fails_closed(self):
        attachments, _, _, integrity = self.receipts([
            ("4166-original-ax5-previous_0_%s.png" % UUID, png(12, 26)),
            ("4166-original-ax5-last_0_%s.png" % UUID, png(13, 26)),
            ("4166-original-ax5-record_0_%s.txt" % UUID, self.o_r1r4_without_png_bytes("ax5", "open", False)),
            ("4166-original-ax5-hierarchy_0_%s.txt" % UUID, b"Window")])
        self.assertEqual(integrity, ["4166-original-ax5-record_0_%s.txt: missing pngBytes" % UUID])
        check = attachments[2]["recordCheck"]
        self.assertEqual((check["original"], check["pngBytesMatch"]), (attachments[1]["file"], False))

    def test_unparseable_record_and_missing_original_fail_closed(self):
        exports = self.current/"exports"
        exports.mkdir()
        (exports/"a.bin").write_bytes(b"{not json")
        (exports/"b.bin").write_bytes(json.dumps({"pngBytes": 4}).encode())
        items = [dict(suggestedHumanReadableName="4166-original-xxxl-record_0_%s.txt" % UUID, exportedFileName="a.bin"),
                 dict(suggestedHumanReadableName="4166-original-ax5-record_0_%s.txt" % UUID, exportedFileName="b.bin"),
                 dict(suggestedHumanReadableName="4166-original-gone.png", exportedFileName="missing.bin")]
        (exports/"manifest.json").write_text(json.dumps([dict(testIdentifier="T()", attachments=items)]))
        _, _, _, integrity = proof.receipts(self.current, "iPhone", "UDID", proof.CAT+"x", "capture-after", "P")
        self.assertEqual(sorted(i.split(": ", 1)[1] for i in integrity),
                         ["invalid or repeated attachment file", "missing original", "unparseable record"])


class RunnerTests(unittest.TestCase):
    def check(self, code, log="", **changes):
        with tempfile.TemporaryDirectory() as root:
            Path(root, "Run.timing.json").write_text(json.dumps(timing(code, **changes)))
            Path(root, "test.log").write_text(log)
            return proof.runner(Path(root), code)["problems"]

    def test_clean_invocation_has_no_problem(self):
        self.assertEqual(self.check(0), [])

    def test_success_events_with_nonzero_exit_are_red(self):
        problems = self.check(65, **{"attempt.exit_code": 0, "exit_code": 0, "xcodebuild_exit_codes": [0],
                                     "attempt.xcodebuild_exit_code": 0})
        self.assertEqual(problems, ["runner exit 65", "inconsistent exit codes"])

    def test_stream_termination_retry_and_restart_are_red(self):
        self.assertIn("stream_error: EOF", self.check(0, stream_error="EOF"))
        self.assertIn("termination_reason: timeout", self.check(0, **{"attempt.termination_reason": "timeout"}))
        self.assertIn("repeated execution", self.check(0, retry_selectors=["T"]))
        self.assertTrue(self.check(0, log=proof.RESTART+"; summary will include totals from previous launches.")[0]
                        .startswith("restarted execution"))

    def test_incomplete_event_stream_rejects_execution(self):
        self.addCleanup(os.chdir, os.getcwd())
        os.chdir(TOP)
        plan = "CatalogVisualAccessibility"
        config, = json.loads(Path("mobile/%s.xctestplan" % plan).read_bytes())["configurations"]
        dest = dict(deviceId="UDID", modelName="iPhone 15", osBuildNumber="24B8117", osVersion="27.2",
                    platform="iOS Simulator")
        with tempfile.TemporaryDirectory() as root:
            out = Path(root)
            (out/"summary.json").write_text(json.dumps(dict(devicesAndConfigurations=[dict(device=dest,
                testPlanConfiguration=dict(configurationName=config["name"]))],
                environmentDescription=plan+" · Built with macOS 27.2")))
            (out/"tests.json").write_text(json.dumps(dict(devices=[dest])))
            (out/"Run.timing.json").write_text(json.dumps(timing(0)))
            (out/"Run.events.jsonl").write_text('{"name": {"_value": "testStarted"')
            (out/"test.log").write_text("")
            with self.assertRaisesRegex(ValueError, "Incomplete event stream"):
                proof.execution(out, "iPhone", "UDID", 0, proof.CAT+"x", plan)


class CollectTests(unittest.TestCase):
    """H4166K-01: inventory and issues are recorded whatever export or execution does; one failure never stops a lane."""

    def setUp(self):
        self.addCleanup(os.chdir, os.getcwd())
        os.chdir(TOP)
        root = tempfile.TemporaryDirectory()
        self.addCleanup(root.cleanup)
        self.evidence = Path(root.name)/"evidence"
        self.out = self.evidence/"capture-after"/"observe"
        self.out.mkdir(parents=True)
        for owner, name in ((proof, "utc_day"), (proof.ownership, "destination"), (proof.subprocess, "run"),
                            (proof.native, "export_bundle"), (proof, "selectors")):
            self.addCleanup(setattr, owner, name, getattr(owner, name))
        proof.utc_day = proof.ownership.destination = lambda *a: None
        self.picked = proof.SELECTORS and [s for s in proof.selectors("capture-after", "iPhone")][:2]
        proof.selectors = lambda lane, family: self.picked
        self.log = ""

        def run(cmd, cwd, stdout, stderr):
            stdout.write(self.log.encode())
            return types.SimpleNamespace(returncode=0)
        proof.subprocess.run = run

    def collect(self):
        with self.assertRaisesRegex(ValueError, "failed, negative, rejected or incomplete"):
            proof.collect("capture-after", Path("mobile"), self.out, dict(family="iPhone", udid="UDID"), lambda: None)
        return json.loads((self.out/"methods.json").read_text())

    def test_restarted_run_keeps_attachments_and_one_based_issues_and_is_red(self):
        self.log = proof.RESTART+"; summary will include totals from previous launches.\n"

        def export(mobile, current, bundle):
            export_o_r1r4(current)
            (current/"Run.events.jsonl").write_text(issue_event(1961))
            (current/"Run.timing.json").write_text(json.dumps(timing(0)))
        proof.native.export_bundle = export
        first, second = self.collect()
        self.assertEqual(first["issues"][0]["oneBasedLine"], 1962)
        self.assertTrue(any(p.startswith("runner: restarted execution") for p in first["problems"]))
        self.assertIn("executionRejected", first)
        self.assertEqual(len(json.loads(Path(first["attachments"]).read_text())), 3)
        self.assertEqual((first["status"], second["status"]), ("rejected-or-incomplete", "rejected-or-incomplete"))

    def test_attribute_error_does_not_stop_next_selector(self):
        def export(mobile, current, bundle):
            if current.name.startswith("01-"):
                raise AttributeError("export broke")
            export_o_r1r4(current)
        proof.native.export_bundle = export
        first, second = self.collect()
        self.assertIn("export: AttributeError: export broke", first["problems"])
        self.assertIn("receipts: no exported attachment manifest", first["problems"])
        self.assertTrue(Path(second["attachments"]).is_file())

    def test_partial_export_keeps_every_produced_attachment_in_run_record(self):
        def export(mobile, current, bundle):
            export_o_r1r4(current, record_bytes=1)
            raise ValueError("Incomplete xcresult exports")
        proof.native.export_bundle = export
        first, second = self.collect()
        self.assertIn("export: ValueError: Incomplete xcresult exports", first["problems"])
        self.assertTrue(any("pngBytes 1 != original" in p for p in first["problems"]))
        proof.manifest(self.evidence, "capture-after")
        record = json.loads((self.evidence/"run-record.json").read_text())
        self.assertEqual(record["attachmentCount"], 6)
        self.assertIn("3 x %d minutes" % proof.JOB_CAP, record["pushRule"])
        self.assertIn("-testLanguage en -testRegion US", record["testOptions"])
        for text in ("L59-61", "c1d65dbe and f5d91367, JobListView 24948655", "tree ab066668, JobListView 95845a28",
                     "tree 375477c7, JobListView 95845a28", "tree b1cdfa16, JobListView 1e0668d9",
                     "41413723, ran the PETG probes", "Informational only (CHECKS_NOTE)"):
            self.assertIn(text, record["constantsSource"])
        self.assertNotIn("all ran JobListView 01471a19", record["constantsSource"])
        self.assertEqual((first["status"], second["status"]), ("rejected-or-incomplete", "rejected-or-incomplete"))

    def test_clean_negative_is_recorded_as_unclassified_test_failure(self):
        selector = self.picked[0]
        self.picked[1:] = []

        def run(cmd, cwd, stdout, stderr):
            return types.SimpleNamespace(returncode=65)
        proof.subprocess.run = run
        saved = proof.execution
        self.addCleanup(setattr, proof, "execution", saved)
        proof.execution = lambda *a: dict(status="Failure")

        def export_negative(mobile, current, bundle):
            export_o_r1r4(current)
            (current/"Run.events.jsonl").write_text(issue_event(1961))
            (current/"Run.timing.json").write_text(json.dumps(timing(65)))
        proof.native.export_bundle = export_negative
        result, = self.collect()
        self.assertEqual(result["selector"], selector)
        self.assertEqual(result["problems"], ["runner: runner exit 65", "test status Failure"])
        self.assertEqual(result["execution"]["status"], "Failure")
        self.assertEqual(result["status"], "recorded: test failure (unclassified)")

    def test_status_labels(self):
        self.assertEqual(proof.status([]), "recorded")
        self.assertEqual(proof.status(["runner: runner exit 65", "test status Failure"]),
                         "recorded: test failure (unclassified)")
        for problems in (["runner: runner exit 65", "runner: inconsistent exit codes", "test status Failure"],
                         ["runner: runner exit 65"], ["test status Failure"],
                         ["runner: runner exit 65", "test status Failure", "integrity: x"]):
            with self.subTest(problems=problems):
                self.assertEqual(proof.status(problems), "rejected-or-incomplete")
        self.assertEqual(proof.status(["condition 5: serversList", "test status Failure"]), "rejected: condition 5")


class DevelopmentTests(unittest.TestCase):
    """B4166K-03/-05/-07: origin-only objects always; History matching through a stubbed git diff."""

    def test_origin_base_passes_with_tip_equal_to_base(self):
        current = proof.development_check(proof.DEVELOPMENT)
        self.assertTrue(current["tipEqualsBase"])
        self.assertEqual(current["mobileChanged"], [])

    def stubbed(self, changed, without_flag=None):
        real = proof.git
        self.addCleanup(setattr, proof, "git", real)
        calls = []

        def git(*args, env=None):
            if args[0] == "diff":
                calls.append(args)
                # Like git: without --no-renames a detected rename lists only the new path.
                return "\n".join(changed if "--no-renames" in args or without_flag is None else without_flag)
            if args[0] == "rev-parse" and args[1] == "f"*40:
                return "f"*40
            if args[0] == "rev-parse" and args[1] == "f"*40+":"+proof.JOBS:
                return proof.BEFORE_JOBS
            return real(*args, env=env)
        proof.git = git
        result = proof.development_check("f"*40)
        self.assertIn("--no-renames", calls[0])
        return result

    def test_each_history_path_alone_fails_closed(self):
        for path in proof.HISTORY_PATHS:
            with self.subTest(path=path), self.assertRaisesRegex(ValueError, "History inputs changed since 393b2b85"):
                self.stubbed([path])

    def test_renamed_history_path_fails_closed(self):
        # With --no-renames a rename lists the deleted old path as well as the new one.
        with self.assertRaisesRegex(ValueError, "JobListView.swift"):
            new = "mobile/PrintFarmer/Views/Jobs/JobHistoryView.swift"
            self.stubbed([new, proof.JOBS], without_flag=[new])

    def test_non_history_mobile_path_passes(self):
        result = self.stubbed(["mobile/PrintFarmer/Views/Filament/SpoolInventoryView.swift"])
        self.assertFalse(result["tipEqualsBase"])
        self.assertEqual(result["mobileChanged"], ["mobile/PrintFarmer/Views/Filament/SpoolInventoryView.swift"])


class WorkflowTests(unittest.TestCase):
    def test_step_caps_leave_time_for_the_upload(self):
        text = Path(TOP, proof.WORKFLOW).read_text()
        caps = [int(n) for n in re.findall(r"timeout-minutes: (\d+)", text)]
        job, *steps, upload = caps
        self.assertEqual(job, proof.JOB_CAP)
        self.assertLessEqual(sum(steps)+upload, job)
        self.assertIn("upload-artifact", text.split("timeout-minutes: %d" % upload)[0].rsplit("- name:", 1)[1])


LOCAL = os.environ.get("R8_LOCAL_TREES") == "1"


@unittest.skipUnless(LOCAL, "needs local candidate objects")
class TreeTests(unittest.TestCase):
    MERGE = "c80b860ce5d72e3226d6b61a0a157ebe47e64f62"

    def setUp(self):
        # The workflow runs proof.py from the repository root; git apply ignores paths outside the cwd.
        self.addCleanup(os.chdir, os.getcwd())
        os.chdir(proof.git("rev-parse", "--show-toplevel"))

    def test_every_lane_rebuilds_its_pinned_tree(self):
        with tempfile.TemporaryDirectory() as root:
            env = dict(os.environ, GIT_INDEX_FILE=root+"/index")
            for lane in proof.ORDER:
                with self.subTest(lane=lane):
                    self.assertEqual(proof.build_tree(lane, env), proof.LANES[lane][1])
        proof.pair_check()
        self.assertEqual(proof.development_check()["jobListView"], proof.BEFORE_JOBS)

    def test_merge_head_c80b860c_fails_admission(self):
        tree = proof.git("rev-parse", self.MERGE+"^{tree}")
        with self.assertRaisesRegex(ValueError, "base is 6209544e"):
            proof.overlay_base(tree)
        with tempfile.TemporaryDirectory() as root:
            env = dict(os.environ, GIT_INDEX_FILE=root+"/index")
            for lane in proof.ORDER:
                with self.subTest(lane=lane), self.assertRaises(ValueError):
                    proof.build_tree(lane, env, base=self.MERGE)
        self.assertNotIn(proof.git("rev-parse", self.MERGE+":"+proof.SHOTS), {l[4] for l in proof.LANES.values()})

    def test_unpushed_candidates_against_development(self):
        # 12817d73 is development before #4307 and #4308: mobile changes, none of them a History input.
        earlier = proof.development_check("12817d7343a1b4509066cca26dfa37e07da05c21")
        self.assertFalse(earlier["tipEqualsBase"])
        self.assertIn("mobile/PrintFarmerUITests/CatalogFrameComparison.swift", earlier["mobileChanged"])
        # 1d1aac0d (#4166) and 13b2c4d5 (#4165, PR #4277) are local only; both change the History blob.
        for candidate in (proof.SOURCE, "13b2c4d5e33cb862d1304275d1c92900bccde704"):
            with self.subTest(candidate=candidate[:8]), self.assertRaisesRegex(
                    ValueError, "History inputs changed since 393b2b85: .*JobListView.swift"):
                proof.development_check(candidate)

    @unittest.skipUnless(os.environ.get("R8_DOCUMENTS"), "needs the frozen documents")
    def test_cited_documents_match_their_frozen_hashes(self):
        import hashlib
        paths = json.loads(os.environ["R8_DOCUMENTS"])
        for name, digest in proof.DOCUMENTS.items():
            with self.subTest(name=name):
                self.assertEqual(hashlib.sha256(Path(paths[name]).read_bytes()).hexdigest(), digest)


if __name__ == "__main__":
    unittest.main()
