import copy
import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
import subprocess
import sys

MOBILE = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("report_ui_coverage", MOBILE / "scripts/report-ui-coverage.py")
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)
DEVICE_SPEC = importlib.util.spec_from_file_location("select_ui_device", MOBILE / "scripts/select-ui-coverage-device.py")
DEVICE_MODULE = importlib.util.module_from_spec(DEVICE_SPEC)
DEVICE_SPEC.loader.exec_module(DEVICE_MODULE)


class CoverageReportTests(unittest.TestCase):
    def setUp(self):
        self.catalog = MODULE.read_json(MOBILE / "ui-coverage/catalog.json")
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name).resolve()

    def candidate(self, scenario="01-farm"):
        profile = {**self.catalog["renderProfile"],
                   **self.catalog.get("scenarioProfileOverrides", {}).get(scenario, {})}
        image = self.root / f"image-{scenario}.png"
        image.write_bytes(b"synthetic-image-contract-test-not-native-evidence")
        receipt = self.root / f"receipt-{scenario}.json"
        receipt.write_text(json.dumps({
            "scenarioId": scenario, "audit": "passed", "auditIssues": "",
            "sha256": hashlib.sha256(image.read_bytes()).hexdigest(),
            "appearance": profile["appearance"], "themeMode": profile["themeMode"],
            "contentSize": profile["contentSize"],
            "runtime": "27.2", "device": "iPhone17,3",
            "locale": "en_US", "orientation": profile["orientation"],
        }), encoding="utf-8")
        return {f"catalog.{scenario}.json": receipt, f"catalog.{scenario}.png": image}

    def metadata(self):
        (self.root / "source-sha.txt").write_text("a" * 40)
        (self.root / "xcode.txt").write_text("Xcode 27.2\nBuild version 27B52\n")
        (self.root / "simulator-udid.txt").write_text("fixture-udid")
        runtime = "com.apple.CoreSimulator.SimRuntime.iOS-27-2"
        (self.root / "runtimes.json").write_text(json.dumps({"runtimes": [
            {"identifier": runtime, "isAvailable": True, "version": "27.2", "buildversion": "24B8117"},
            {"identifier": runtime + "-iPhone19-4", "isAvailable": True, "version": "27.2",
             "buildversion": "24B91016s"},
        ]}))
        (self.root / "devices.json").write_text(json.dumps({"devices": {runtime: [
            {"udid": "fixture-udid", "isAvailable": True, "name": "iPhone 17"},
        ]}}))
        return self.root

    def test_no_host_blocks_every_row_without_claiming_coverage(self):
        result = MODULE.report(self.catalog, {}, "iPhone", "a" * 40, "No approved macOS host.")
        self.assertEqual(result["summary"]["blockedRows"], 37)
        self.assertEqual(result["summary"]["exercisedScenarios"], 0)
        self.assertEqual(result["summary"]["fullyCoveredRows"], 0)
        self.assertTrue(all("No approved macOS host." in row["reason"] for row in result["entries"]))

    def test_temporary_candidate_does_not_certify_whole_row(self):
        result = MODULE.report(self.catalog, self.candidate(), "iPhone", "a" * 40)
        self.assertEqual(result["scenarioResults"]["01-farm"]["status"], "captured-audit-passed")
        self.assertEqual(result["summary"]["passedAuditScenarios"], 1)
        self.assertNotIn("pendingHumanGoldens", result["summary"])
        self.assertEqual(result["summary"]["partiallyExercisedRows"], 1)
        self.assertEqual(result["summary"]["fullyCoveredRows"], 0)

    def test_mismatched_image_is_rejected(self):
        attachments = self.candidate()
        attachments["catalog.01-farm.png"].write_bytes(b"changed")
        with self.assertRaisesRegex(ValueError, "Mismatched"):
            MODULE.report(self.catalog, attachments, "iPhone", "a" * 40)

    def test_wrong_device_or_rendering_profile_is_rejected(self):
        attachments = self.candidate()
        with self.assertRaisesRegex(ValueError, "device"):
            MODULE.report(self.catalog, attachments, "iPad", "a" * 40)
        receipt = MODULE.read_json(attachments["catalog.01-farm.json"])
        receipt["appearance"] = "light"
        attachments["catalog.01-farm.json"].write_text(json.dumps(receipt), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "appearance"):
            MODULE.report(self.catalog, attachments, "iPhone", "a" * 40)

    def test_failed_audit_is_reported_without_certifying_row(self):
        attachments = self.candidate()
        receipt = MODULE.read_json(attachments["catalog.01-farm.json"])
        receipt["audit"] = "failed"
        receipt["auditIssues"] = "Dynamic Type font sizes are partially unsupported"
        attachments["catalog.01-farm.json"].write_text(json.dumps(receipt), encoding="utf-8")
        result = MODULE.report(self.catalog, attachments, "iPhone", "a" * 40)
        self.assertEqual(result["scenarioResults"]["01-farm"]["status"], "accessibility-failure")
        self.assertEqual(result["summary"]["failedRows"], 1)
        self.assertEqual(result["summary"]["failedAuditScenarios"], 1)
        self.assertEqual(result["summary"]["exercisedScenarios"], 1)
        self.assertEqual(result["summary"]["fullyCoveredRows"], 0)
        self.assertIn(receipt["auditIssues"], result["entries"][8]["reason"])

    def test_contradictory_or_malformed_audit_receipts_are_rejected(self):
        attachments = self.candidate()
        path = attachments["catalog.01-farm.json"]
        original = MODULE.read_json(path)
        for changes, message in (
            ({"auditIssues": "Contrast failed"}, "Passed audit cannot carry findings"),
            ({"audit": "failed", "auditIssues": "  "}, "concrete findings"),
            ({"auditIssues": None}, "typed auditIssues"),
        ):
            path.write_text(json.dumps({**original, **changes}), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, message):
                MODULE.report(self.catalog, attachments, "iPhone", "a" * 40)
        missing = dict(original)
        del missing["auditIssues"]
        path.write_text(json.dumps(missing), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "typed auditIssues"):
            MODULE.report(self.catalog, attachments, "iPhone", "a" * 40)
        # A repeated key must not let a later "passed" override an earlier "failed".
        text = json.dumps({**original, "audit": "failed", "auditIssues": "Contrast failed"})
        path.write_text(text[:-1] + ', "audit": "passed"}', encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "Duplicate JSON key: audit"):
            MODULE.report(self.catalog, attachments, "iPhone", "a" * 40)

    def test_catalog_requires_all_rows_and_unique_scenarios(self):
        malformed = copy.deepcopy(self.catalog)
        malformed["entries"].pop()
        with self.assertRaisesRegex(ValueError, "37"):
            MODULE.validate_catalog(malformed)
        malformed = copy.deepcopy(self.catalog)
        malformed["entries"][0]["scenarioIds"] = ["01-farm"]
        with self.assertRaisesRegex(ValueError, "exactly one"):
            MODULE.validate_catalog(malformed)
        malformed = copy.deepcopy(self.catalog)
        malformed["entries"][0]["id"] = "ios.substituted-screen"
        with self.assertRaisesRegex(ValueError, "identities"):
            MODULE.validate_catalog(malformed)
        malformed = copy.deepcopy(self.catalog)
        malformed["source"]["sha256"] = "0" * 64
        with self.assertRaisesRegex(ValueError, "provenance"):
            MODULE.validate_catalog(malformed)

    def test_retired_scan_scenarios_remain_explicit_blockers(self):
        result = MODULE.report(self.catalog, self.candidate("17-job-history"), "iPhone", "a" * 40)
        rows = {row["id"]: row for row in result["entries"]}
        reason = "scanner is spool-only since #3739"
        self.assertEqual(rows["ios.bin-scan-result"]["disposition"], "blocked")
        self.assertEqual(rows["ios.bin-scan-result"]["retiredScenarios"], {
            "29-bin-scan-result": {"status": "blocked", "reason": reason},
            "30-eligible-job-picker": {"status": "blocked", "reason": reason},
        })
        self.assertEqual(rows["ios.selected-part"]["disposition"], "blocked")
        self.assertEqual(rows["ios.selected-part"]["retiredScenarios"], {
            "15-selected-part": {"status": "blocked", "reason": "iOS Selected Part removed in #4056"},
            "31-part-scan-result": {"status": "blocked", "reason": reason},
        })
        self.assertIn(reason, rows["ios.selected-part"]["reason"])
        for row, scenario, retirement in (
            ("ios.parts-inventory", "14-parts-inventory", "iOS Printed Parts inventory removed in #4056"),
            ("ios.part-lookup", "38-part-lookup", "iOS part lookup removed in #4056"),
            ("ios.harvest-sheet", "19-harvest", "iOS Harvest removed in #4056"),
        ):
            self.assertEqual(rows[row]["disposition"], "blocked")
            self.assertEqual(rows[row]["retiredScenarios"],
                             {scenario: {"status": "blocked", "reason": retirement}})
            with self.assertRaisesRegex(ValueError, "Retired scenario"):
                MODULE.report(self.catalog, self.candidate(scenario), "iPhone", "a" * 40)
        with self.assertRaisesRegex(ValueError, "Retired scenario"):
            MODULE.report(self.catalog, self.candidate("31-part-scan-result"), "iPhone", "a" * 40)
        with self.assertRaisesRegex(ValueError, "Retired scenario"):
            MODULE.report(self.catalog, self.candidate("15-selected-part"), "iPhone", "a" * 40)

        malformed = copy.deepcopy(self.catalog)
        malformed["entries"][0]["scenarioIds"].append("31-part-scan-result")
        with self.assertRaisesRegex(ValueError, "exactly one"):
            MODULE.validate_catalog(malformed)

    def test_catalog_scenarios_match_real_capture_calls(self):
        import re
        source = (MOBILE / "PrintFarmerUITests/AppStoreScreenshotUITests.swift").read_text(encoding="utf-8")
        captures = re.findall(r'try capture(?:Animated)?\(\s*"([^"]+)"', source)
        self.assertEqual(set(MODULE.validate_catalog(self.catalog)), set(captures))
        self.assertEqual(len(captures), 45)
        self.assertIn("try app.performAccessibilityAudit(for: .all)", source)
        self.assertIn('issue.element?.debugDescription ?? "Element unavailable"', source)
        self.assertIn(
            'auditIssues.append("\\(issue.compactDescription): \\(issue.detailedDescription)\\n\\(element)")',
            source,
        )
        self.assertIn("if !failures.isEmpty {", source)
        self.assertIn('XCTFail(failures.joined(separator: "\\n"))', source)

    def test_scenario_profiles_are_strict_and_cannot_change_environment_pins(self):
        for scenario in self.catalog["scenarioProfileOverrides"]:
            result = MODULE.report(self.catalog, self.candidate(scenario), "iPhone", "a" * 40)
            self.assertEqual(result["scenarioResults"][scenario]["status"], "captured-audit-passed")
        attachments = self.candidate("51-viewport-landscape")
        receipt = MODULE.read_json(attachments["catalog.51-viewport-landscape.json"])
        receipt["orientation"] = "portrait"
        attachments["catalog.51-viewport-landscape.json"].write_text(json.dumps(receipt), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "orientation"):
            MODULE.report(self.catalog, attachments, "iPhone", "a" * 40)
        for overrides in ({"runtime": "27.0"}, {"orientation": "other"}, {"themeMode": "automatic"}):
            malformed = copy.deepcopy(self.catalog)
            malformed["scenarioProfileOverrides"]["51-viewport-landscape"] = overrides
            with self.assertRaisesRegex(ValueError, "environment pins"):
                MODULE.validate_catalog(malformed)
        malformed = copy.deepcopy(self.catalog)
        malformed["scenarioProfileOverrides"]["99-not-mapped"] = {"appearance": "light"}
        with self.assertRaisesRegex(ValueError, "mapped scenario"):
            MODULE.validate_catalog(malformed)

    def test_catalog_restoration_and_root_isolation_source_guards(self):
        import re
        # Lexical regression guards only; native execution must prove frame stability.
        source = (MOBILE / "PrintFarmerUITests/AppStoreScreenshotUITests.swift").read_text(encoding="utf-8")
        capture = source.split("    func capture(_ name: String) throws {")[1].split("\n@MainActor")[0]
        self.assertIn("if capturesCatalog && auditedFrame == nil", capture)
        self.assertIn("if let auditedReference, !CatalogFrameComparison.matches(data, auditedReference) { continue }", capture)
        self.assertIn('"restoration": data == auditedFrame ? "exact" : "withinNoise"', capture)
        self.assertIn("guard identicalFrames >= 3 else { continue }", capture)
        self.assertIn("guard confirmed.pngRepresentation == data else", capture)
        restoration = capture.split("auditedFrame = data\n")[1].split("\n            }")[0]
        self.assertIn("deadline = ProcessInfo.processInfo.systemUptime + 20", restoration)
        self.assertIn("identicalFrames = 0", restoration)
        self.assertIn("continue", restoration)
        audit = capture.split("try app.performAccessibilityAudit(for: .all)")[1]
        persisted = audit.split("try restoreAfterAccessibilityAudit(for: name)")[0]
        self.assertIn('issues.name = "catalog-audit-issues-\\(name)"', persisted)
        self.assertIn('catalogAuditFailures.append(contentsOf: auditIssues.map', persisted)
        capture_body = capture.split("\n    func captureAnimated(")[0]
        self.assertEqual(capture_body.count('catalogAuditFailures.append(contentsOf: auditIssues.map'), 1)
        failure = capture.split('for (label, data) in [("audited", auditedFrame)')[1]
        self.assertIn('("previous", penultimate), ("last", previous)', failure)
        catalog_failure = failure.split('\n        }\n        let stage')[0]
        self.assertIn('catalogAuditFailures.append("\\(name) did not settle', catalog_failure)
        self.assertIn("\n            return", catalog_failure)
        self.assertNotIn("XCTFail", catalog_failure)
        self.assertNotIn("catalog-receipt-", catalog_failure)
        self.assertIn('XCTFail("Store screen', failure)
        root = source.split("final class CatalogRootVisualAccessibilityUITests:")[1]
        for method, scenario in [
            ("testCaptureLaunchSplash", "33-launch-splash"),
            ("testCaptureFirstServer", "34-first-server"),
            ("testCaptureBackendLoading", "35-backend-loading"),
            ("testCaptureSnapshotActivation", "36-snapshot-activation"),
        ]:
            body = root.split(f"    func {method}() throws {{")[1].split("\n    }")[0]
            self.assertRegex(body, rf'try capture(?:Animated)?\(\s*"{re.escape(scenario)}"')
            self.assertEqual(len(re.findall(r"try capture(?:Animated)?\(", body)), 1)
        self.assertNotIn("testCaptureHeldRootStates", root)

    def test_account_navigation_selects_button_not_toolbar_wrapper(self):
        # The iPad toolbar exposes the identifier on both Other and Button nodes.
        source = (MOBILE / "PrintFarmerUITests/AppStoreScreenshotUITests.swift").read_text(encoding="utf-8")
        body = source.split("    private func openAccount() throws {")[1].split("\n    }")[0]
        self.assertIn('let account = app.buttons["navigation.account"].firstMatch', body)
        self.assertIn("try tapRequired(account)", body)
        self.assertNotIn("descendants(matching: .any)", body)

    def test_cli_reports_explicit_blockers_and_rejects_missing_adapter_images(self):
        output = self.root / "report.json"
        command = [sys.executable, str(MOBILE / "scripts/report-ui-coverage.py"),
                   "--catalog", str(MOBILE / "ui-coverage/catalog.json"),
                   "--family", "iPhone", "--head", "a" * 40, "--output", str(output)]
        result = subprocess.run(command + ["--blocked-reason", "No native host."],
                                capture_output=True, text=True, check=False)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(MODULE.read_json(output)["summary"]["blockedRows"], 37)
        (self.root / "manifest.json").write_text("[]", encoding="utf-8")
        result = subprocess.run(command + ["--attachments", str(self.root),
                                          "--metadata-directory", str(self.metadata())],
                                capture_output=True, text=True, check=False)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertEqual(MODULE.read_json(output)["summary"]["exercisedScenarios"], 0)

    def test_failed_audit_makes_cli_red_even_when_all_images_and_receipts_exist(self):
        manifest = []
        scenarios = MODULE.validate_catalog(self.catalog)
        for scenario in scenarios:
            attachments = self.candidate(scenario)
            if scenario == "01-farm":
                receipt_path = attachments[f"catalog.{scenario}.json"]
                receipt = MODULE.read_json(receipt_path)
                receipt.update(audit="failed", auditIssues="Dynamic Type partially unsupported")
                receipt_path.write_text(json.dumps(receipt), encoding="utf-8")
            for kind, extension in (("image", "png"), ("receipt", "json")):
                manifest.append({
                    "suggestedHumanReadableName": f"catalog-{kind}-{scenario}",
                    "exportedFileName": attachments[f"catalog.{scenario}.{extension}"].name,
                    "isAssociatedWithFailure": False,
                })
        (self.root / "manifest.json").write_text(json.dumps([{"attachments": manifest}]))
        output = self.root / "failed-audit-report.json"
        result = subprocess.run([
            sys.executable, str(MOBILE / "scripts/report-ui-coverage.py"),
            "--catalog", str(MOBILE / "ui-coverage/catalog.json"),
            "--family", "iPhone", "--head", "a" * 40,
            "--attachments", str(self.root), "--metadata-directory", str(self.metadata()),
            "--output", str(output),
        ], capture_output=True, text=True, check=False)
        self.assertEqual(result.returncode, 1, result.stderr)
        summary = MODULE.read_json(output)["summary"]
        self.assertEqual(summary["exercisedScenarios"], len(scenarios))
        self.assertEqual(summary["failedAuditScenarios"], 1)
        self.assertEqual(summary["passedAuditScenarios"], len(scenarios) - 1)
        self.assertEqual(summary["fullyCoveredRows"], 0)

    def test_cli_merges_exports_and_rejects_cross_export_duplicates(self):
        directories = []
        for index, scenario in enumerate(("01-farm", "22-login")):
            directory = self.root / f"export-{index}"
            directory.mkdir()
            manifest = []
            for name, path in self.candidate(scenario).items():
                (directory / path.name).write_bytes(path.read_bytes())
                kind = "receipt" if name.endswith(".json") else "image"
                manifest.append({
                    "suggestedHumanReadableName": f"catalog-{kind}-{scenario}",
                    "exportedFileName": path.name,
                    "isAssociatedWithFailure": False,
                })
            (directory / "manifest.json").write_text(json.dumps([{"attachments": manifest}]))
            directories.append(directory)
        output = self.root / "merged-report.json"
        command = [
            sys.executable, str(MOBILE / "scripts/report-ui-coverage.py"),
            "--catalog", str(MOBILE / "ui-coverage/catalog.json"),
            "--family", "iPhone", "--head", "a" * 40,
            "--metadata-directory", str(self.metadata()), "--output", str(output),
        ]
        result = subprocess.run(command + [
            "--attachments", str(directories[0]), "--attachments", str(directories[1]),
        ], capture_output=True, text=True, check=False)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertEqual(MODULE.read_json(output)["summary"]["exercisedScenarios"], 2)
        result = subprocess.run(command + [
            "--attachments", str(directories[0]), "--attachments", str(directories[0]),
        ], capture_output=True, text=True, check=False)
        self.assertEqual(result.returncode, 2)
        self.assertIn("Duplicate native attachments across exports", result.stderr)

    def test_attachment_path_traversal_and_duplicates_are_rejected(self):
        with self.assertRaises(ValueError):
            MODULE.safe_file(self.root, "../outside.png")
        with self.assertRaises(ValueError):
            MODULE.safe_file(self.root, "..\\outside.png")
        attachment = {"suggestedHumanReadableName": "catalog-image-01-farm",
                      "exportedFileName": "image.png", "isAssociatedWithFailure": False}
        (self.root / "manifest.json").write_text(json.dumps([{"attachments": [attachment, attachment]}]))
        with self.assertRaisesRegex(ValueError, "Duplicate"):
            MODULE.exported_attachments(self.root)

    def test_real_exporter_name_normalization_and_failure_flag(self):
        attachment = {"suggestedHumanReadableName": "catalog-image-01-farm_1_00000000-0000-0000-0000-000000000001.png",
                      "exportedFileName": "image.png", "isAssociatedWithFailure": False}
        (self.root / "manifest.json").write_text(json.dumps([{"attachments": [attachment]}]))
        self.assertEqual(MODULE.exported_attachments(self.root), {"catalog.01-farm.png": self.root / "image.png"})
        attachment["isAssociatedWithFailure"] = True
        (self.root / "manifest.json").write_text(json.dumps([{"attachments": [attachment]}]))
        with self.assertRaisesRegex(ValueError, "failed"):
            MODULE.exported_attachments(self.root)

    def test_native_toolchain_and_destination_metadata_is_required(self):
        directory = self.metadata()
        observed = MODULE.native_profile(directory, self.catalog, "iPhone", "a" * 40)
        self.assertEqual(observed["runtimeBuild"], "24B8117")
        with self.assertRaisesRegex(ValueError, "source SHA"):
            MODULE.native_profile(directory, self.catalog, "iPhone", "b" * 40)
        with self.assertRaisesRegex(ValueError, "wrong-family"):
            MODULE.native_profile(directory, self.catalog, "iPad", "a" * 40)
        runtimes = json.loads((self.root / "runtimes.json").read_text())
        variant = "com.apple.CoreSimulator.SimRuntime.iOS-27-2-iPhone19-4"
        devices = {"devices": {variant: [{"udid": "fixture-udid", "isAvailable": True, "name": "iPhone 17"}]}}
        (self.root / "devices.json").write_text(json.dumps(devices))
        with self.assertRaisesRegex(ValueError, "wrong-family"):
            MODULE.native_profile(directory, self.catalog, "iPhone", "a" * 40)
        self.metadata()
        for build in ("24B91016s", "23F77"):
            runtimes["runtimes"][0]["buildversion"] = build
            (self.root / "runtimes.json").write_text(json.dumps(runtimes))
            with self.assertRaisesRegex(ValueError, "simulator runtime"):
                MODULE.native_profile(directory, self.catalog, "iPhone", "a" * 40)
        self.metadata()
        for xcode in ("Xcode 27.2\nBuild version WRONG\n", "Xcode 26.6\nBuild version 17F113\n",
                      "Xcode 27.3\nBuild version 27C47\n"):
            (self.root / "xcode.txt").write_text(xcode)
            with self.assertRaisesRegex(ValueError, "Xcode"):
                MODULE.native_profile(directory, self.catalog, "iPhone", "a" * 40)

    def test_app_store_and_catalog_test_plans_are_isolated(self):
        store = MODULE.read_json(MOBILE / "AppStoreScreenshots.xctestplan")
        catalog = MODULE.read_json(MOBILE / "CatalogVisualAccessibility.xctestplan")
        default = MODULE.read_json(MOBILE / "PrintFarmer.xctestplan")
        self.assertEqual(store["testTargets"][0]["selectedTests"], ["AppStoreScreenshotUITests"])
        self.assertEqual(catalog["testTargets"][0]["selectedTests"],
                         ["CatalogVisualAccessibilityUITests", "CatalogRootVisualAccessibilityUITests"])
        self.assertEqual(catalog["testTargets"][1]["selectedTests"], ["UITestBootstrapTests"])
        self.assertEqual(catalog["testTargets"][1]["target"], default["testTargets"][0]["target"])
        workflow = (MOBILE.parent / ".github/workflows/ios-ui-coverage.yml").read_text()
        family_job = workflow.split("  candidates:\n")[1]
        job_budget = int(family_job.split("    timeout-minutes: ")[1].splitlines()[0])
        step_budgets = [
            int(line.split(": ")[1]) for line in family_job.splitlines()
            if line.startswith("        timeout-minutes: ")
        ]
        self.assertGreaterEqual(job_budget - sum(step_budgets), 20)
        self.assertIn("build-for-testing", workflow)
        self.assertIn("test-without-building", workflow)
        self.assertEqual(workflow.count("-testPlan CatalogVisualAccessibility"), 3)
        operator_capture = workflow.split("        id: capture\n")[1].split("      - name:")[0]
        root_capture = workflow.split("        id: capture_root\n")[1].split("      - name:")[0]
        for capture in (operator_capture, root_capture):
            self.assertIn("test-without-building", capture)
        self.assertIn("timeout-minutes: 56", operator_capture)
        self.assertIn("scripts/run-tests.py --invocation-timeout 3300 --", operator_capture)
        self.assertIn("timeout-minutes: 25", root_capture)
        self.assertNotIn("--invocation-timeout", root_capture)
        self.assertIn("-only-testing:PrintFarmerUITests/CatalogVisualAccessibilityUITests",
                      operator_capture)
        self.assertIn("-only-testing:PrintFarmerTests/UITestBootstrapTests", operator_capture)
        self.assertNotIn("CatalogRootVisualAccessibilityUITests", operator_capture)
        self.assertIn("-only-testing:PrintFarmerUITests/CatalogRootVisualAccessibilityUITests",
                      root_capture)
        self.assertNotIn("-only-testing:PrintFarmerUITests/CatalogVisualAccessibilityUITests",
                         root_capture)
        self.assertIn("steps.capture.outcome == 'failure'", root_capture)
        self.assertIn("--attachments build/ui-coverage/attachments", workflow)
        self.assertIn("--attachments build/ui-coverage/root-attachments", workflow)
        for target, classes in (
            ("PrintFarmerUITests", catalog["testTargets"][0]["selectedTests"]),
            ("PrintFarmerTests", catalog["testTargets"][1]["selectedTests"]),
        ):
            for name in classes:
                self.assertIn(f"-only-testing:{target}/{name}", workflow)
        self.assertIn("CatalogVisualAccessibilityUITests", default["testTargets"][1]["skippedTests"])
        self.assertIn("CatalogRootVisualAccessibilityUITests", default["testTargets"][1]["skippedTests"])
        source = (MOBILE / "PrintFarmerUITests/AppStoreScreenshotUITests.swift").read_text(encoding="utf-8")
        history_capture = source.split("    func testCaptureHistoryAndJobDetail()")[1].split("    func ")[0]
        self.assertIn('capture("17-job-history")', history_capture)
        self.assertIn('app.scrollViews["job.detail.scroll"]', history_capture)
        self.assertIn('capture("18-job-detail")', history_capture)
        store_class = source.split("final class AppStoreScreenshotUITests:")[1].split("@MainActor")[0]
        self.assertNotIn("testCaptureCatalog", store_class)
        self.assertIn("testCaptureStoreScreens", store_class)
        import re
        # Lexical placement guard, not a Swift compiler or XCTest discovery test.
        code = re.sub(r'//[^\n]*|"(?:\\.|[^"\\])*"', "", source)
        for name in ("AppStoreScreenshotUITests", "CatalogVisualAccessibilityUITests",
                     "CatalogRootVisualAccessibilityUITests"):
            declaration = re.search(rf"\bfinal class {name}\b", code)
            self.assertIsNotNone(declaration)
            prefix = code[:declaration.start()]
            self.assertEqual(prefix.count("{") - prefix.count("}"), 0,
                             f"{name} must be at file scope for XCTest discovery")

    def test_report_step_names_unfinalized_or_overrun_operator_bundles(self):
        # #4227: an overrun whose bundle never finalized must not read as generic blocked rows.
        import os
        import textwrap
        workflow = (MOBILE.parent / ".github/workflows/ios-ui-coverage.yml").read_text()
        step = workflow.split("      - name: Report temporary candidates and accessibility findings\n")[1]
        step = step.split("\n      - name:")[0]
        self.assertIn("steps.capture.outcome == 'failure'", step.split("\n")[0])
        shell = textwrap.dedent(step.split("        run: |\n", 1)[1])
        bin_directory = self.root / "bin"
        bin_directory.mkdir()
        (bin_directory / "git").write_text("#!/bin/sh\necho " + "a" * 40 + "\n")
        (bin_directory / "python3").write_text(
            "#!/bin/sh\nfor argument in \"$@\"; do printf '%s\\n' \"$argument\"; done > report-arguments\n")
        for tool in ("git", "python3"):
            (bin_directory / tool).chmod(0o755)

        def run(case, operator, root, reason=None, finalized=False):
            directory = self.root / case
            (directory / "build/ui-coverage/Candidates.xcresult").mkdir(parents=True)
            if finalized:
                (directory / "build/ui-coverage/Candidates.xcresult/Info.plist").write_text("")
            if reason is not None:
                (directory / "build/ui-coverage/Candidates.timing.json").write_text(
                    json.dumps({"termination_reason": reason}))
            result = subprocess.run(
                ["bash", "-e", "-c", shell], cwd=directory, capture_output=True, text=True,
                env={**os.environ, "PATH": f"{bin_directory}{os.pathsep}{os.environ['PATH']}",
                     "OPERATOR_EXPORT": operator, "ROOT_EXPORT": root,
                     "IOS_SIMULATOR_DEVICE_FAMILY": "iPad"},
                timeout=30,
            )
            self.assertEqual(result.returncode, 0, result.stderr)
            return (directory / "report-arguments").read_text().splitlines()

        unflushed = run("unflushed", "failure", "success", reason="invocation-timeout")
        self.assertNotIn("build/ui-coverage/attachments", unflushed)
        self.assertIn("build/ui-coverage/root-attachments", unflushed)
        reason = unflushed[unflushed.index("--blocked-reason") + 1]
        self.assertIn("Run note (operator capture only, infrastructure)", reason)
        self.assertIn("result bundle was not finalized", reason)
        self.assertIn("runner termination: invocation-timeout", reason)
        self.assertIn("Not an accessibility result", reason)

        overran = run("overran", "success", "success", reason="invocation-timeout", finalized=True)
        self.assertIn("build/ui-coverage/attachments", overran)
        reason = overran[overran.index("--blocked-reason") + 1]
        self.assertIn("Run note (operator capture only): it exceeded its invocation budget", reason)

        export_failed = run("export-failed", "failure", "failure", finalized=True)
        reason = export_failed[export_failed.index("--blocked-reason") + 1]
        self.assertIn("Run note (operator capture only): attachment export failed", reason)
        self.assertIn("Run note (root-state capture only): capture or export did not complete", reason)
        self.assertNotIn("unaffected", reason)
        self.assertNotIn("--attachments", export_failed)

        clean = run("clean", "success", "success", finalized=True)
        self.assertNotIn("--blocked-reason", clean)
        self.assertEqual(clean.count("--attachments"), 2)

    def test_simulator_selector_ignores_legacy_last_entries(self):
        inventory = {"devicetypes": [
            {"name": "iPhone 15", "productFamily": "iPhone", "identifier": "modern-phone"},
            {"name": "iPad Pro 13-inch (M5)", "productFamily": "iPad", "identifier": "modern-pad"},
            {"name": "iPod touch (7th generation)", "productFamily": "iPhone", "identifier": "legacy-ipod"},
            {"name": "iPad mini 4", "productFamily": "iPad", "identifier": "legacy-ipad"},
        ]}
        for family, preference, expected in [
            ("iPhone", "iPhone 15,iPhone 16", "modern-phone"),
            ("iPad", "iPad Pro 13-inch (M5)", "modern-pad"),
        ]:
            selected = DEVICE_MODULE.select_device(inventory, family, preference)
            self.assertEqual(selected["identifier"], expected)
            result = subprocess.run([sys.executable, str(MOBILE / "scripts/select-ui-coverage-device.py"),
                                     "--family", family, "--preferences", preference],
                                    input=json.dumps(inventory), capture_output=True, text=True, check=False)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(json.loads(result.stdout)["identifier"], expected)
        with self.assertRaisesRegex(ValueError, "No installed"):
            DEVICE_MODULE.select_device(inventory, "iPhone", "iPhone does not exist")

    def test_all_valid_temporary_artifacts_pass_without_baselines(self):
        manifest = []
        scenarios = MODULE.validate_catalog(self.catalog)
        for scenario in scenarios:
            attachments = self.candidate(scenario)
            for kind, extension in (("image", "png"), ("receipt", "json")):
                manifest.append({
                    "suggestedHumanReadableName": f"catalog-{kind}-{scenario}",
                    "exportedFileName": attachments[f"catalog.{scenario}.{extension}"].name,
                    "isAssociatedWithFailure": False,
                })
        (self.root / "manifest.json").write_text(json.dumps([{"attachments": manifest}]))
        output = self.root / "passed-audit-report.json"
        result = subprocess.run([
            sys.executable, str(MOBILE / "scripts/report-ui-coverage.py"),
            "--catalog", str(MOBILE / "ui-coverage/catalog.json"),
            "--family", "iPhone", "--head", "a" * 40,
            "--attachments", str(self.root), "--metadata-directory", str(self.metadata()),
            "--output", str(output),
        ], capture_output=True, text=True, check=False)
        self.assertEqual(result.returncode, 0, result.stderr)
        summary = MODULE.read_json(output)["summary"]
        self.assertEqual(summary["passedAuditScenarios"], len(scenarios))
        self.assertEqual(summary["failedAuditScenarios"], 0)
        self.assertEqual(summary["fullyCoveredRows"], 0)
        self.assertNotIn("pendingHumanGoldens", summary)
        self.assertFalse((MOBILE / "ui-coverage/approved-goldens.json").exists())


if __name__ == "__main__":
    unittest.main()
