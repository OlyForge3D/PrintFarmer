"""Disposable #4162 comparison. No mobile changes in the qualification commit."""
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import subprocess
import sys

KIT = Path(__file__).resolve().parent
PR = "e3c650d69e33ae844c81302c034d8482ac98ebf2"
BASE = "5ce873440f92d098e78d3ccc4058dc086dc98ca7"
DEV = "ad33ba6e45b810092a0c0b1512a57c295fb3347c"
INTEGRATED = "a04e1034aee10facd2e489bbec6707ee3a006caf"
SHARED = "3e141bd859b88caae5bbdc74a5c98c880b83d684"
CORRECTED = "bb69e1ee0b0dfb0d23fa82dd64bf290563d062ed"
AX5 = "PrinterDetailPanelsUITests/testAccessibilityTextKeepsReadingColumnAndLabeledEmergencyOnBothPages"
# (input before the measurement or relaunch delta, exact tree built)
TREES = {
    "X": ("1390ccf52ceecf7bade5784a8ecd6df82df049b2", "9d6f6b776d8a4002aac949cf03cce2d18920c836"),
    "A": ("1390ccf52ceecf7bade5784a8ecd6df82df049b2", "096edc239e1e59e6024209a3fbca549ea0ac0105"),
    "B": ("ea4d512c3032121bf321004172393674418126bd", "5137bc49fdefc1798d330393074beace898d1a5b"),
    "J": ("f8ac60989ae06c8e2c96944b7431f9f9f9fc0a5d", "5fb5df1335af15d0a9b1b2d58bf19ec140733d15"),
}
HOSTS = {"Short": "320x568", "Small": "375x667", "Tall": "390x844", "NarrowPad": "507x768", "Wide": "1068x1024"}
PANELS = ("Jog", "Move", "Heat", "Tune")
STAGES = ("large", "ax5", "restored", "ax3")


def require(value, message):
    if not value:
        raise ValueError(message)


def git(*args, env=None):
    return subprocess.check_output(["git", *args], text=True, env=env).strip()


def admit(event, sha, attempt):
    require(event["created"] is True and event["before"] == "0"*40 and event["after"] == sha
            and event["ref"] == "refs/heads/jpapiez-squad-4162-mounted" and attempt == "1",
            "Only the first branch creation event is allowed")
    require(git("rev-list", "--parents", "-1", "HEAD") == sha + " " + PR, "Unexpected qualification ancestry")
    expected = [".github/workflows/ios-4162-mounted.yml"] + [
        ".github/qualify-4162/" + f for f in ("proof.py", "readiness.patch", "product.patch", "joint.patch", "measure.patch", "relaunch.patch")
    ]
    require(sorted(git("diff", "--name-status", PR, sha).splitlines()) == sorted("A\t" + f for f in expected),
            "Out of scope diff")
    require(not git("status", "--porcelain"), "Dirty workflow source")


def prepare(leg, root):
    # Use a private index, never advance the branch or expose the held PR commits.
    env = dict(os.environ, GIT_INDEX_FILE=str(root / (leg + ".index")))
    def stage(*args):
        return git(*args, env=env)

    stage("read-tree", PR)
    stage("read-tree", "-i", "-m", BASE, PR, DEV)
    digests = {}
    for name, active in [("readiness", True), ("product", leg in ("B", "J")), ("joint", leg == "J"),
                         ("measure", leg != "X"), ("relaunch", leg == "X")]:
        if not active:
            continue
        if name in ("measure", "relaunch"):
            require(stage("write-tree") == TREES[leg][0], "Unrecognized input source")
        patch = KIT / (name + ".patch")
        digests[patch.name] = hashlib.sha256(patch.read_bytes()).hexdigest()
        stage("apply", "--cached", "--whitespace=error", str(patch))
    require(stage("write-tree") == TREES[leg][1], "Unrecognized final source")
    return env, digests


def selectors(leg):
    if leg == "X":
        return [AX5] + ["UIWaitBudgetTests/test" + method for method in (
            "LaunchReadinessAndActionShareAnAbsoluteTestDeadline",
            "ReadinessChildCannotConsumeTheWholeTestAllowanceOrRenewItsDeadline",
            "NavigationReadinessIncludesSidebarRevealBeforeDestinationBudgetStarts",
            "ReadyLaunchDoesNotExtendAnActionBudgetOrAcceptUnreadyChrome",
            "RevealOverrunNeverStartsGestureOrAnotherObservation",
            "PreviousInstanceBeatingAfterLaunchIsNotReadinessButTheNewInstanceIs",
        )]
    tests = ["PrinterDetailPanelsTests/test4162" + size + state for size in HOSTS for state in ("Web", "Plain")]
    tests += ["PrinterDetailControlsSnapshotTests/test4162" + mode + "Rows" for mode in PANELS]
    tests += ["JogSubgroupTests/test_selectedInstrumentJogStepKeepsConfiguredFontAcrossDynamicType",
              "PreheatSubgroupTests/test_segmentedButtonTitleHasRoomAtDynamicTypeSizes"]
    if leg == "J":
        tests += ["PreheatSubgroupTests/test_heatStepperSymbolsRestoreTheirPixelPositionsAfterLiveTextResize",
                  "PreheatSubgroupTests/test_detailHeatKeepsEachMaterialAndPairOnItsOwnLineAtAccessibilitySizes"]
    return tests


def cases(node):
    if isinstance(node, dict):
        if node.get("nodeType") == "Test Case":
            yield node["nodeIdentifier"], node["result"]
        for child in node.values():
            yield from cases(child)
    if isinstance(node, list):
        for child in node:
            yield from cases(child)


def verify(leg, out, udid, family, status):
    expected = sorted(name + "()" for name in selectors(leg))
    summary = json.loads((out / "summary.json").read_text())
    results = sorted(cases(json.loads((out / "tests.json").read_text())))
    timing = json.loads((out / "Run.timing.json").read_text())
    device, = summary["devicesAndConfigurations"]
    destination = device["device"]
    require(destination["deviceId"] == udid and destination["platform"] == "iOS Simulator"
            and destination["osVersion"] == "27.2" and destination["osBuildNumber"] == "24B8117"
            and destination["modelName"] == {"iPhone": "iPhone 17", "iPad": "iPad Pro 13-inch (M5)"}[family],
            "Wrong device or runtime")
    events = runpy.run_path("mobile/scripts/run-tests.py")["TestEvents"]()
    with (out / "Run.events.jsonl").open() as stream:
        events.read(stream, 0)
    require(not events.partial_line and not events.active and events.invocation_started == events.invocation_finished
            == events.action_started == events.action_finished == 1, "Incomplete event stream")
    require(sorted((test["identifier"], test["status"]) for test in events.tests)
            == [(name, "Success") for name in expected], "Missing or failed event")
    require(sorted(name for name, _ in results) == expected, "Wrong or incomplete XCTest inventory")
    require(sorted(t["identifier"] for t in timing["tests"]) == expected, "Timing inventory mismatch")
    attempt, = timing["attempt_results"]
    require(attempt["attempt"] == timing["max_attempts_per_test"] == 1
            and attempt["invocation_budget_seconds"] == timing["invocation_budget_seconds"] == 1440
            and attempt["finalization_budget_seconds"] == timing["finalization_budget_seconds"] == 120
            and attempt["flush_seconds_included"] == timing["flush_seconds_included"] == 10
            and all(not timing[k] for k in ("flaky_tests", "failed_tests", "repetition_errors", "retry_selectors"))
            and attempt["stream_error"] is attempt["termination_reason"] is None
            and timing["stream_error"] is timing["termination_reason"] is None, "Unqualified runner")
    require(status == timing["exit_code"] == attempt["exit_code"] == attempt["xcodebuild_exit_code"] == 0
            and timing["xcodebuild_exit_codes"] == [0] and attempt["tests"] == events.tests
            and timing["tests"] == [dict(t, attempt=1) for t in events.tests]
            and timing["attempts_by_test"] == {t["identifier"]: [t] for t in timing["tests"]}, "Native test failure")
    require(summary["result"] == "Passed" and summary["passedTests"] == summary["totalTestCount"] == len(expected)
            and summary["failedTests"] == summary["skippedTests"] == summary["expectedFailures"] == 0
            and all(result == "Passed" for _, result in results), "Non-passing xcresult")
    directory = out / "exports"
    items = [(group["testIdentifier"], item) for group in json.loads((directory / "manifest.json").read_text())
             for item in group["attachments"]]
    seen = set()
    def evidence(owner, prefix):
        matches = [(test, item) for test, item in items if item["suggestedHumanReadableName"].startswith(prefix)]
        require(len(matches) == 1 and matches[0][0] == owner and matches[0][1]["deviceId"] == udid,
                "Missing, duplicated or foreign " + prefix)
        path = (directory / matches[0][1]["exportedFileName"]).resolve()
        require(path.parent == directory.resolve() and path not in seen and path.stat().st_size > 0, "Bad attachment")
        seen.add(path)
        if not prefix.endswith("-trace"):
            with path.open("rb") as image:
                header = image.read(12)
                native = header.startswith(b"\xff\xd8\xff") or header[4:12] in (b"ftypheic", b"ftypheix", b"ftypmif1")
                require(header.startswith(b"\x89PNG\r\n\x1a\n") or (leg == "X" and native), "Bad screenshot " + prefix)
        return path
    if leg == "X":
        log = (out / "test.log").read_text(errors="replace")
        require("Restarting after" not in log, "Unexpected test host restart")
        for title in ("Status", "Control", "Filament", "Queue"):
            name = "Essential " + title + " accessibility text"
            require(log.count("Added attachment named '" + name + "'") == 1, "Missing or repeated " + name)
            evidence(AX5 + "()", name)
        return
    for size, dimensions in HOSTS.items():
        for state in ("web", "plain"):
            test = f"PrinterDetailPanelsTests/test4162{size}{state.title()}()"
            key = dimensions + "-" + state
            lines = evidence(test, "mounted-" + key + "-trace").read_text().splitlines()
            for panel in ("status", "control"):
                for phase in STAGES:
                    row = panel + "-" + phase
                    require(lines.count(key + " sampled " + row) == 1, "Missing measurement " + key + row)
                    prefix = key + "-" + row + " "
                    rows = [line[len(prefix):] for line in lines if line.startswith(prefix)]
                    page, = [line for line in rows if line.startswith("page=")]
                    match = re.search(r" usable=.+ height=([0-9.]+)$", page)
                    require(match and float(match[1]) >= 100, "Missing/short viewport " + key + row)
                    evidence(test, "mounted-" + key + "-" + row + "-top")
                    moves, returns, fits = (sum(line.startswith(field) for line in rows)
                                             for field in ("movement=", "restored=", "fits="))
                    require((moves, returns, fits) in ((1, 1, 0), (0, 0, 1)), "Incomplete scroll evidence")
                    if moves:
                        evidence(test, "mounted-" + key + "-" + row + "-end")
    for mode in PANELS:
        test = "PrinterDetailControlsSnapshotTests/test4162" + mode + "Rows()"
        key = "shared-" + mode.lower()
        lines = evidence(test, key + "-trace").read_text().splitlines()
        for width in ("288", "343", "475"):
            for phase in STAGES:
                row = f"{key}-{width}-{phase}"
                require(lines.count(row + " sampled") == 1, "Missing row " + row)
                evidence(test, "review-only-production-PrinterInstrumentPanelControls-mock-" + row + "-")
                if mode == "Jog":
                    icon_ids = ["home.all", "home.xy", "home.z"]
                    for axis in ("x", "y", "z"):
                        for direction, sign in (("negative", "-"), ("positive", "+")):
                            control = f"jog.{axis}.{direction}"
                            if phase in ("large", "restored") and axis != "z":
                                icon_ids.append(control)
                            else:
                                label = axis.upper() + (" " if phase.startswith("ax") else "") + sign
                                require(sum(line.startswith(f"{row} {control} text={label} frame=") for line in lines)
                                        == 1, "Missing direct Jog label " + control)
                    for control in icon_ids:
                        icon, = [line for line in lines if line.startswith(f"{row} {control} icon=")]
                        _, offsets = icon.split(" offsetPixels=")
                        x, y = map(float, offsets.split(","))
                        require(abs(x) <= 0.501 and abs(y) <= 0.501, "Off-centre direct Jog icon " + control)


def run(leg):
    root = Path(os.environ["RUNNER_TEMP"]) / "mounted-4162"
    root.mkdir(exist_ok=True)
    out = Path.cwd() / "evidence" / leg
    out.mkdir(parents=True)
    work = root / leg
    work.mkdir()
    env, digests = prepare(leg, root)
    # Each leg gets a separate source directory and DerivedData.
    git("--work-tree=" + str(work), "checkout-index", "--all", "--force", "--index", env=env)
    git("--work-tree=" + str(work), "diff-files", "--exit-code", env=env)
    udid = os.environ["SIMULATOR_UDID"]
    receipt = dict(leg=leg, parent=PR, source=CORRECTED if leg == "X" else INTEGRATED,
                   sharedOnly=SHARED if leg == "J" else None,
                   trees=TREES[leg], patches=digests, run=os.environ["GITHUB_RUN_ID"], head=os.environ["GITHUB_SHA"],
                   udid=udid, family=os.environ["SIMULATOR_FAMILY"], tests=selectors(leg))
    (out / "provenance.json").write_text(json.dumps(receipt, indent=2))
    args = ["-project", "PrintFarmer.xcodeproj", "-scheme", "PrintFarmer", "-configuration", "Debug",
            "-destination", "platform=iOS Simulator,id=" + udid, "-destination-timeout", "90",
            "-derivedDataPath", "build", "-clonedSourcePackagesDirPath", "build/SourcePackages",
            'CODE_SIGN_IDENTITY=-', "CODE_SIGNING_REQUIRED=NO"]
    mobile = work / "mobile"
    with (out / "build.log").open("w") as log:
        subprocess.run(["xcodebuild", *args, "SWIFT_STRICT_CONCURRENCY=minimal", "build-for-testing"],
                       cwd=mobile, check=True, stdout=log, stderr=subprocess.STDOUT, timeout=1200)
    bundle = str(out / "Run.xcresult")
    target = "PrintFarmerUITests" if leg == "X" else "PrintFarmerTests"
    command = [sys.executable, "scripts/run-tests.py", "--", *args, "-parallel-testing-enabled", "NO",
               "-disable-concurrent-destination-testing", "test-without-building",
               *[f"-only-testing:{target}/{name}" for name in selectors(leg)], "-resultBundlePath", bundle]
    with (out / "test.log").open("w") as log:
        code = subprocess.run(command, cwd=mobile, stdout=log, stderr=subprocess.STDOUT).returncode
    (out / "exit.txt").write_text(str(code))
    for report in ("summary", "tests"):
        with (out / (report + ".json")).open("w") as log:
            subprocess.run(["xcrun", "xcresulttool", "get", "test-results", report, "--path", bundle],
                           cwd=mobile, check=True, stdout=log, timeout=60)
    subprocess.run(["xcrun", "xcresulttool", "export", "attachments", "--path", bundle,
                    "--output-path", str(out / "exports")], cwd=mobile, check=True, timeout=180)
    git("--work-tree=" + str(work), "diff-files", "--exit-code", env=env)
    verify(leg, out, udid, os.environ["SIMULATOR_FAMILY"], code)
    print(leg, "complete", len(selectors(leg)), "methods", TREES[leg], flush=True)


if __name__ == "__main__":
    if sys.argv[1] == "admit":
        admit(json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text()),
              os.environ["GITHUB_SHA"], os.environ["GITHUB_RUN_ATTEMPT"])
    else:
        require(sys.argv[1] in TREES, "Unknown leg")
        run(sys.argv[1])
