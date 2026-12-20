"""#4165 I2' native evidence (A1-A9 on tree 0e17ecbf, BF1-BF3 on 9d493d41); never a landing or catalog verdict."""
import datetime
import hashlib
import json
import math
import os
from pathlib import Path
import re
import runpy
import struct
import subprocess
import sys
import time
import zlib
import native
import ownership

KIT = Path(__file__).resolve().parent
NAME = ".github/qualify-4165-i2p/"
WORKFLOW = ".github/workflows/ios-4165-i2p.yml"
# One fresh branch per family. The shared concurrency group holds one running and at most one pending run; a newer
# queued run cancels the pending one even with cancel-in-progress false, and a cancelled run can never be re-run
# (admission needs attempt 1 of a creation push). PUSH_RULE is therefore an operator rule, recorded in every run record.
REFS = {"iPhone": "refs/heads/jpapiez-squad-4165-i2p-phone", "iPad": "refs/heads/jpapiez-squad-4165-i2p-tablet"}
# Public development commit (#4216); the kit commit's only parent.
PARENT = "9d493d41aec521e878c6a7122a7c3c62072887aa"
PARENT_TREE = "7c5c57b8ae13d7b2e29e3b7d41a9b523653f6174"
PARENT_MOBILE = "8c76aa27b2e5073dd96b6d8ccbe35174123e30b4"
# Unpushed candidate head 8d8cdf0a, rebuilt here from the 4165-i2p-candidate.patch text.
HEAD = "8d8cdf0a67a056372c1fe1ebeefb3e39b0914f60"
HEAD_TREE = "0e17ecbf36a2ef7fa0ef6903d889f5ab33662f16"
HEAD_MOBILE = "769b39a97b60e32c8672c39128bc32fef61fce4d"
# Frozen binding amendment 1 (B4165I-02) and approved UTC day: both unset until frozen/approved; admission fails closed.
AMENDMENT = "232825ca422a8df3ec2583c90cbf96418ca9ffdfccbbdf4ae62281c1fbf8b7fc"
# SHA-256 of the frozen binding-amendment-1-B4165I-02.md (Hicks, Bishop, Design); any other AMENDMENT fails admission.
FROZEN_AMENDMENT = "232825ca422a8df3ec2583c90cbf96418ca9ffdfccbbdf4ae62281c1fbf8b7fc"
DAY = "2026-12-20"
PATCHES = {
    "4165-i2p-candidate.patch": "1d75f39e2cecffa88b570fe44ac6e10e42b53662346d570b03949b168af29f18",
    "4165-i2p-before-harness.patch": "bdddea1b64f44e9f6bf1e4a0d5e478d51ca04cafa06d866184bb94e8c8ae729c",
}
FROZEN = {"ownership.py": "38c15968812ca1ce1811b972436663dc494b032d",
          "test_ownership_retry.py": "df4336fdaaa9b8a831e2a02274366fae13bd4649",
          "native.py": "e26d41ac00ea12e9c1f2b638a7d13a2ed3ae87be"}
SPOOLS = "mobile/PrintFarmer/Views/Filament/SpoolInventoryView.swift"
LIST = "mobile/PrintFarmerUITests/PrinterListUITests.swift"
# variant -> (label, executed tree, executed mobile/, view blob, executed test blob, unmodified source test blob)
VARIANTS = {
    "after": ("After: 8d8cdf0a, exact tree 0e17ecbf", HEAD_TREE, HEAD_MOBILE,
              "688751b311fe5368f22e81f0ebe1ae41762c20a9", "233f08dc62673e0b978fe11f4ba45c86631fb6bd",
              "233f08dc62673e0b978fe11f4ba45c86631fb6bd"),
    "before": ("Before: 9d493d41, non-landing, visual parity only", "c9133d9ac2a263010ed9a78b9efd1b78d90b639c",
               "ac34367b8f7c4d7126d4034680ff6c5439ae3088", "7c6305996a0c0100564542e8b8c18a648e8cd6b9",
               "b7f7c44a3c0a1c6f4afc505bd8b18cb309cb7e2a", "eca408fd33efa03625d79bfab8d2272f169a75f8"),
}
ORDER = tuple(VARIANTS)
FAMILIES = {"iPhone": "iPhone 15", "iPad": "iPad Pro 13-inch (M5)"}
SCREENS = {"iPhone": (1178, 2556), "iPad": (2064, 2752)}
WINDOWS = {"iPhone": (393, 852), "iPad": (1032, 1376)}
PLAN = "PrintFarmer"
LIMIT = 900
INV = "PrinterListUITests/"
MATERIAL = INV+"testInventoryMoreMaterialKeepsIdentifierAcrossSelection"
EXTRA = INV+"testInventoryMoreChoicesKeepIdentifiersAtExtraLargeText"
LARGEST = INV+"testInventoryMoreChoicesReachableAtLargestText"
MARKS = INV+"testInventoryMoreMenuMarksActiveChoicesInTextAtLargestAccessibilitySize"
CHIPS = "RootTitleAlignmentLargeTypeUITests/testFilamentFilterChipsScrollOnOneLineAtLargeType"
BEFORE_DEFAULT = INV+"testObserveBeforeDefaultMore"
BEFORE_LARGEST = INV+"testObserveBeforeLargestMore"
# B4165I-01 (amended): every listed test runs exactly once and must pass on that first attempt.
FIRST_ATTEMPT = [MATERIAL, EXTRA, LARGEST, MARKS, CHIPS]
ISSUE = "Issue 4199 More menu AX5 "
PREFIXES = ("4165-", ISSUE)
# DR-4165I-10: labels are keyed by (series, test, name). A1-A8 and BF1-BF3 (Design 009402b9); the XXXL test's
# open, last-choice, filtered, dismissal, chips and reveal records are A9; the AX5 test's No NFC reveal is A5 and
# its other reveals A5-support; unlisted kit attachments are "other", XCTest's own "xctest"; Before: BF-other.
REVEAL = "4165-more-reveal-"
NO_NFC_REVEAL = REVEAL+"inventory.filter.no-nfc"
LABELS = {
    ("after", MATERIAL, "4165-more-default-open"): "A1", ("after", MATERIAL, "4165-more-default-selected"): "A2",
    ("after", EXTRA, "4165-more-extra-large-selected"): "A3",
    **{("after", EXTRA, "4165-"+n): "A9" for n in ("chips-extra-large", "more-extra-large-open",
                                                   "more-extra-large-last-choice", "more-extra-large-filtered",
                                                   "more-extra-large-dismissal")},
    ("after", LARGEST, "4165-more-largest-open"): "A4", ("after", LARGEST, "4165-more-largest-last-choice"): "A5",
    ("after", LARGEST, NO_NFC_REVEAL): "A5",
    ("after", LARGEST, "4165-more-largest-selected"): "A6", ("after", LARGEST, "4165-more-largest-filtered"): "A7",
    ("after", LARGEST, "4165-more-largest-dismissal"): "A7",
    ("after", MARKS, ISSUE+"No NFC selected"): "A8", ("after", MARKS, ISSUE+"ABS and No NFC selected"): "A8",
    ("before", BEFORE_DEFAULT, "4165-before-default-open"): "BF1",
    ("before", BEFORE_DEFAULT, "4165-before-default-open-identity"): "BF1",
    ("before", BEFORE_LARGEST, "4165-before-largest-open"): "BF2",
    ("before", BEFORE_LARGEST, "4165-before-largest-open-identity"): "BF2",
    ("before", MARKS, ISSUE+"No NFC selected"): "BF3", ("before", MARKS, ISSUE+"ABS and No NFC selected"): "BF3",
}
BEFORE_LABEL = "Before: 9d493d41, non-landing, visual parity only"
# DR-4165I-11: fixed launch text size per test (None = the simulator default); verified against the executed blobs.
LAUNCH = {
    MATERIAL: None,
    EXTRA: "UICTContentSizeCategoryXXXL",  # 233f08dc L253, applied at L267
    LARGEST: "UICTContentSizeCategoryAccessibilityXXXL",  # 233f08dc L260, applied at L267
    MARKS: "UICTContentSizeCategoryAccessibilityXXXL",  # 233f08dc L77 and b7f7c44a L77
    CHIPS: "UICTContentSizeCategoryXXXL",  # 233f08dc L608
    BEFORE_DEFAULT: None,
    BEFORE_LARGEST: "UICTContentSizeCategoryAccessibilityXXXL",  # b7f7c44a L134
}
# DR-4165I-13: executed mobile/PrintFarmer trees per series.
APP_TREES = {"after": "95f589fbb579e6bdc18c428768b7644d4c433f5f", "before": "b52fb6dff04b614a11f25e7212368b015ba23e0d"}
CALL_ORDER = ("Call order within a test is ascending xcresult attachment timestamp, ties broken by manifestIndex "
              "(position in the exported manifest). Hosted exports list newest first, so manifest order is not call order.")
# DR-4165I-15: mirrors the amendment's "Unchanged" carry-over by ID (non-exhaustive); cited by AMENDMENT (SHA-256).
OPEN = dict(source="binding amendment 1, SHA-256 AMENDMENT", nonExhaustive=True, carriedOver=[
    "H4165D-01", "DR-4165-15", "D4165V5-01", "D4165V5-02", "D4165V5-05", "DR-4165I-01", "DR-4165I-02",
    "B4165D-07 (including: PrinterListUITests file_length residual (675 lines) NOT accepted)", "B4165D-11",
    "R-a not accepted", "R-b not accepted",
    "DR-4165-15 closes without a separator only on a recorded owner decision; B4165D-03 reopens if an ungrouped "
    "head is proposed (amendment B4165I-08)"])


def label_for(variant, selector, name, direct):
    if (variant, selector, name) in LABELS:
        return LABELS[variant, selector, name]
    if variant == "before":
        return "BF-other"
    if not direct:
        return "xctest"
    if selector == EXTRA and name.startswith(REVEAL):
        return "A9"
    if selector == LARGEST and name.startswith(REVEAL):
        return "A5-support"
    return "other"


PAIRS = {"A1": "BF1", "A4": "BF2", "A8": "BF3"}
PUSH_RULE = ("Push the next family only when no run in concurrency group ios-4165-4166-direct is pending or running "
             "(including #4166 kits), and only when 200 minutes of queue plus run cannot cross UTC midnight on DAY.")
# XCUIUserInterfaceSizeClass raw values as printed by the BF1/BF2 harness on iOS 27.2: compact 1, regular 2.
SIZE_CLASSES = {"iPhone": 1, "iPad": 2}


def groups(variant):
    if variant == "after":
        return {"strict": list(FIRST_ATTEMPT)}
    return {"harness": [BEFORE_DEFAULT, BEFORE_LARGEST, MARKS]}


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def git(*args, env=None):
    return subprocess.check_output(["git", *args], env=env, text=True).strip()


def utc_day(stage):
    require(re.fullmatch(r"\d{4}-\d{2}-\d{2}", DAY), stage+": no approved UTC day")
    day = datetime.datetime.now(datetime.timezone.utc).date().isoformat()
    require(day == DAY, stage+": outside the approved UTC day "+DAY)
    return day


def admit(event, sha, attempt):
    require(re.fullmatch(r"[0-9a-f]{64}", AMENDMENT), "Binding amendment 1 is not frozen")
    require(AMENDMENT == FROZEN_AMENDMENT, "Binding amendment 1 is not the frozen 232825ca")
    require(event["ref"] == REFS[os.environ["IOS_SIMULATOR_DEVICE_FAMILY"]] and event["created"] is True
            and event["before"] == "0"*40 and event["after"] == sha and attempt == "1", "Not a fresh creation")
    require(git("rev-list", "--parents", "-1", "HEAD") == sha+" "+PARENT, "Unexpected parent")
    files = [NAME+s for s in ("proof.py", "test_proof.py", *FROZEN, *PATCHES)] + [WORKFLOW]
    require(sorted(git("diff", "--name-status", PARENT, sha).splitlines()) == sorted("A\t"+f for f in files)
            and not git("status", "--porcelain"), "Unexpected branch content")
    for name, blob in FROZEN.items():
        require(git("rev-parse", sha+":"+NAME+name) == blob, "Unexpected "+name)
    for name, digest in PATCHES.items():
        require(hashlib.sha256((KIT/name).read_bytes()).hexdigest() == digest, "Changed "+name)
    utc_day("admission")


def build_tree(variant, env):
    _, executed, mobile, view, test_blob, source_test = VARIANTS[variant]
    apply = lambda name: git("apply", "--cached", "--whitespace=error", str(KIT/name), env=env)
    git("read-tree", PARENT, env=env)
    require(git("write-tree", env=env) == PARENT_TREE, "Wrong parent tree")
    require(git("rev-parse", PARENT_TREE+":mobile") == PARENT_MOBILE, "Wrong parent mobile tree")
    if variant == "after":
        # The rebuilt tree is the unpushed candidate head's tree, byte for byte, with no instrumentation.
        apply("4165-i2p-candidate.patch")
    else:
        require(git("rev-parse", PARENT_TREE+":"+LIST) == source_test, "Wrong Before test")
        apply("4165-i2p-before-harness.patch")
        added = git("diff", "--numstat", PARENT_TREE, git("write-tree", env=env)).splitlines()
        require(added == ["47\t0\t"+LIST], "Harness is not purely additive to the Before test")
    tree = git("write-tree", env=env)
    require(tree == executed and git("rev-parse", tree+":mobile") == mobile
            and git("rev-parse", tree+":"+SPOOLS) == view and git("rev-parse", tree+":"+LIST) == test_blob,
            "Wrong executed tree "+variant)
    for suffix in ("scripts/run-tests.py", "scripts/report-ui-coverage.py", "ui-coverage/catalog.json",
                   "PrintFarmer.xctestplan"):
        path = ":mobile/"+suffix
        require(git("rev-parse", tree+path) == git("rev-parse", PARENT+path), "Changed evidence contract "+suffix)
    return tree


def pair_check():
    after, before = VARIANTS["after"][1], VARIANTS["before"][1]
    require(sorted(git("diff", "--name-only", before, after).splitlines()) == sorted([LIST, SPOOLS]),
            "Before/After differ outside the view and its UI test")


def png(path, family, landscape=False):
    data = path.read_bytes()
    if landscape:
        return native.landscape_png(data, family)
    require(data[:16] == b"\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR" and len(data) >= 45, "Missing PNG header")
    width, height, depth, color, compression, filtering, interlace = struct.unpack(">IIBBBBB", data[16:29])
    require((width, height) == SCREENS[family], "Unexpected screenshot dimensions")
    require(depth == 8 and color in (2, 6) and compression == filtering == interlace == 0,
            "Unsupported screenshot encoding")
    pos, payload = 8, bytearray()
    while pos < len(data):
        size = int.from_bytes(data[pos:pos+4], "big")
        end = pos+8+size
        kind = data[pos+4:pos+8]
        require(end+4 <= len(data) and zlib.crc32(data[pos+4:end]) == int.from_bytes(data[end:end+4], "big"),
                "Incomplete screenshot")
        require(kind != b"IHDR" or pos == 8, "Repeated header")
        if kind == b"IDAT":
            payload.extend(data[pos+8:end])
        if kind == b"IEND":
            require(size == 0 and end+4 == len(data) and payload, "Malformed final chunk")
            stride = width*(3 if color == 2 else 4)+1
            decoder = zlib.decompressobj()
            try:
                pixels = decoder.decompress(payload, stride*height+1)
            except zlib.error as error:
                raise ValueError("Invalid PNG data") from error
            require(decoder.eof and not decoder.unused_data and len(pixels) == stride*height
                    and max(pixels[::stride]) <= 4, "Invalid PNG scanlines")
            return width, height
        pos = end+4
    raise ValueError("Missing PNG end")


def numbers(text, count):
    parts = text.split(",")
    require(len(parts) == count and all(re.fullmatch(r" ?-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?", p) for p in parts),
            "Malformed coordinate")
    values = tuple(map(float, parts))
    require(all(map(math.isfinite, values)), "Nonfinite coordinate")
    return values


def geometry(text, count):
    require(text.startswith("(") and text.endswith(")"), "Malformed geometry")
    return numbers(text[1:-1], count)


def verify_dismissal(text, family):
    match = re.fullmatch(r"point (\([^\n]+\))\navoided \[(.+)\]", text)
    require(match, "Missing protected dismissal")
    point = geometry(match[1], 2)
    frames = [geometry(item, 4) for item in re.split(r"(?<=\)), *(?=\()", match[2])]
    require(3 <= len(frames) <= 7 and all(w > 0 and h > 0 for _, _, w, h in frames), "Incomplete dismissal frames")
    width, height = WINDOWS[family]
    for dx, dy in ((0.02, 0.5), (0.98, 0.5), (0.02, 0.3), (0.98, 0.3)):
        px, py = dx*width, dy*height
        if not any(x-8 <= px < x+w+8 and y-8 <= py < y+h+8 for x, y, w, h in frames):
            require((px, py) == point, "Not the first guarded outside point")
            return point
    raise ValueError("No safe dismissal point")


def read_json(out, file):
    return json.loads((out/file).read_bytes(), object_pairs_hook=ownership.unique)


def verified_destination(out, family, device, plan):
    """The xcresult's own destination, accepted only if it is the owned device on the pinned runtime."""
    summary, tests = read_json(out, "summary.json"), read_json(out, "tests.json")
    target, = summary["devicesAndConfigurations"]
    dest = target["device"]
    config, = json.loads(Path(f"mobile/{plan}.xctestplan").read_bytes())["configurations"]
    require(target["testPlanConfiguration"]["configurationName"] == config["name"]
            and summary["environmentDescription"].startswith(plan+" · Built with macOS 27.")
            and tests["devices"] == [dest], "Wrong test plan or destination")
    require(dest["deviceId"] == device and dest["modelName"] == FAMILIES[family] and dest["osBuildNumber"] == "24B8117"
            and dest["osVersion"] == "27.2" and dest["platform"] == "iOS Simulator", "Wrong simulator")
    return dest


def verify_native(out, family, device, code, selector, plan):
    verified_destination(out, family, device, plan)
    summary, timing = read_json(out, "summary.json"), read_json(out, "Run.timing.json")
    events = runpy.run_path("mobile/scripts/run-tests.py")["TestEvents"]()
    with (out/"Run.events.jsonl").open() as stream:
        events.read(stream, 0)
    expected = [selector+"()"]
    attempt, = timing["attempt_results"]
    require(not events.partial_line and not events.active and events.invocation_started == events.invocation_finished
            == events.action_started == events.action_finished == 1, "Incomplete event stream")
    require(not events.unclassified_issues, "Unclassified XCTest issues")
    require(not events.failure_issues, "XCTest reported failures: "+str(len(events.failure_issues)))
    require(code == timing["exit_code"] == attempt["exit_code"] == attempt["xcodebuild_exit_code"] == 0
            and timing["xcodebuild_exit_codes"] == [0] and attempt["attempt"] == timing["max_attempts_per_test"] == 1
            and attempt["tests"] == events.tests
            and sorted((t["identifier"], t["status"]) for t in events.tests) == [(n, "Success") for n in expected]
            and timing["tests"] == [dict(t, attempt=1) for t in events.tests]
            and timing["attempts_by_test"] == {t["identifier"]: [t] for t in timing["tests"]}
            and attempt["stream_error"] is timing["stream_error"] is attempt["termination_reason"]
            is timing["termination_reason"] is None
            and attempt["finalization_budget_seconds"] == timing["finalization_budget_seconds"] == 120
            and attempt["flush_seconds_included"] == timing["flush_seconds_included"] == 10
            and all(not timing[k] for k in ("flaky_tests", "failed_tests", "repetition_errors", "retry_selectors"))
            and attempt["invocation_budget_seconds"] == timing["invocation_budget_seconds"] == LIMIT
            and "Restarting after" not in (out/"test.log").read_text(errors="replace"),
            "Failed, repeated, or incomplete execution")
    require(summary["result"] == "Passed" and summary["totalTestCount"] == summary["passedTests"] == 1
            and summary["skippedTests"] == summary["failedTests"] == summary["expectedFailures"] == 0,
            "Incomplete results")




def expected_for(selector):
    """Map each required attachment name to whether it is a text record."""
    expected = {}
    if selector == MATERIAL:
        expected |= {n: False for n in ("4165-chips-default", "4165-more-default-open", "4165-more-default-selected",
                                         "4165-chip-default-selected", "4165-chip-default-deselected")}
    if selector in (EXTRA, LARGEST):
        size = "extra-large" if selector == EXTRA else "largest"
        expected["4165-chips-"+size] = False
        expected |= {f"4165-more-{size}-{stage}": False for stage in ("open", "last-choice", "filtered", "selected")}
        expected[f"4165-more-{size}-dismissal"] = True
    if selector == MARKS:
        expected |= {ISSUE+"No NFC selected": False, ISSUE+"ABS and No NFC selected": False}
    if selector in (BEFORE_DEFAULT, BEFORE_LARGEST):
        name = "4165-before-"+("default" if selector == BEFORE_DEFAULT else "largest")+"-open"
        expected |= {name: False, name+"-identity": True}
    return expected


def verify_reveals(reveals, family, selector):
    # One record per revealInMoreMenu call; same-named records pair by order (D4165V5-04).
    for record in reveals:
        lines = record["text"].splitlines()
        require(lines and all(line.endswith((": true", ": false")) or line == "target missing"
                              or line.endswith("has no menu container") for line in lines), "Malformed reveal")
        record["drawn"] = lines[-1].endswith(": true")
    if selector == LARGEST and family == "iPhone":
        # D4165V5-01 (1): No NFC must be reached by a recorded false->true reveal.
        nfc = [r for r in reveals if r["name"] == "4165-more-reveal-inventory.filter.no-nfc"]
        require(any(r["drawn"] and any(l.endswith(": false") for l in r["text"].splitlines()) for r in nfc),
                "No NFC reveal did not record not-drawn then drawn")


def jpeg_extent(data):
    """Width and height from the first JPEG start-of-frame segment."""
    require(data[:2] == b"\xff\xd8", "Missing JPEG header")
    pos = 2
    while pos+4 <= len(data):
        require(data[pos] == 0xFF, "Invalid JPEG marker")
        marker = data[pos+1]
        if marker == 0xFF:
            pos += 1
            continue
        size = int.from_bytes(data[pos+2:pos+4], "big")
        require(size >= 2 and pos+2+size <= len(data), "Incomplete JPEG segment")
        if 0xC0 <= marker <= 0xCF and marker not in (0xC4, 0xC8, 0xCC):
            require(size >= 7, "Short JPEG frame")
            height, width = struct.unpack(">HH", data[pos+5:pos+9])
            return width, height
        require(marker != 0xDA, "JPEG scan before frame")
        pos += 2+size
    raise ValueError("Missing JPEG frame")


def screenshot(path, family):
    data = path.read_bytes()
    if data[:3] == b"\xff\xd8\xff":
        # DR-4165I-14: JPEG captures get the same portrait extent check as PNG.
        require(jpeg_extent(data) == SCREENS[family], "Unexpected screenshot dimensions")
        return "jpeg"
    png(path, family)
    return "png"


def verify_identity(text, name, family):
    lines = text.splitlines()
    # Exact harness header; a trailing space or any other size-class rendering is rejected.
    head = re.fullmatch(r"(\S+) XCUIUserInterfaceSizeClass\(rawValue: (\d+)\) (\(.+\))", lines[0]) if lines else None
    require(head and head[1] == name, "Wrong harness record")
    require(int(head[2]) == SIZE_CLASSES[family], "Wrong harness size class")
    require(geometry(head[3], 4) == (0, 0, *WINDOWS[family]), "Wrong harness window")
    counts = {}
    for line in lines[1:]:
        match = re.fullmatch(r"(inventory\.filter\.\S+) count=(\d+)", line)
        if match:
            counts[match[1]] = int(match[2])
    require(counts.get("inventory.filter.no-nfc") == 1 and counts.get("inventory.filter.more") == 1,
            "Harness did not record an open More menu")
    return counts


# RUN4165-01: XCTest inserts its "_<n>_<UUID>" uniquifier before the last "." of a title, so a dotted name such as
# "4165-more-reveal-inventory.filter.no-nfc" is exported as "4165-more-reveal-inventory.filter_0_<UUID>.no-nfc".
UNIQUIFIER = r"_\d+_"+ownership.UUID.pattern
EXTENSIONS = ("txt", "png", "jpeg", "jpg", "mp4", "heic")


def attachment_name(title):
    """The attachment name the test passed to XCTest, recovered from its exported title."""
    match = re.fullmatch(r"(.*)"+UNIQUIFIER+r"(?:\.([^.]*))?", title, re.S)
    if match:
        return match[1] if match[2] is None or match[2] in EXTENSIONS else match[1]+"."+match[2]
    return re.sub(r"\.(?:"+"|".join(EXTENSIONS)+r")\Z", "", title)


def inventory(out, device, family, selector, variant, tree):
    """Record every exported attachment, with provenance and label, before any semantic check (H4165K-02)."""
    directory = out/"exports"
    entries, files, index = [], set(), 0
    for group in json.loads((directory/"manifest.json").read_bytes(), object_pairs_hook=ownership.unique):
        for item in group["attachments"]:
            index += 1
            title = item["suggestedHumanReadableName"]
            raw = item["exportedFileName"]
            path = directory/raw
            valid = (Path(raw).name == raw and "\\" not in raw and not path.is_symlink()
                     and path.is_file() and path.resolve() not in files)
            name = attachment_name(title)
            direct = title.startswith(PREFIXES)
            entry = dict(name=name, title=title, file=os.path.relpath(path, Path.cwd()), sha256=None, fileValid=valid,
                         failure=item.get("isAssociatedWithFailure"), owner=group.get("testIdentifier"),
                         exportDeviceId=item.get("deviceId"), configurationName=item.get("configurationName"),
                         direct=direct, kind="invalid", manifestIndex=index, timestamp=item.get("timestamp"))
            if valid:
                files.add(path.resolve())
                data = path.read_bytes()
                entry["sha256"] = hashlib.sha256(data).hexdigest()
                # XCTest's own attachments ("xctest") are listed with their digests, never treated as observations.
                entry["kind"] = ("other" if not direct else "jpeg" if data[:3] == b"\xff\xd8\xff"
                                 else "png" if data[:8] == b"\x89PNG\r\n\x1a\n" else "text")
            label = label_for(variant, selector, name, direct)
            # D4165V5-02: XXXL and iPad screenshots carry no kit pixel check; listed unverified until a reviewer checks.
            image = entry["kind"] in ("png", "jpeg")
            check = ("unverified (D4165V5-02)" if image and ("extra-large" in name or family == "iPad")
                     else "pending reviewer (D4165V5-01 points 2-5)" if image and label == "A5" else "n/a")
            entries.append(dict(entry, label=label, variant=variant, test=selector, deviceId=device, family=family,
                                model=FAMILIES[family], runtime=None, runtimeBuild=None, destinationVerified=False,
                                tree=tree, appTree=APP_TREES[variant], launchContentSize=LAUNCH.get(selector),
                                beforeLabel=BEFORE_LABEL if variant == "before" else None, pixelCheck=check))
    return entries


def verify_images(out, device, family, selector, entries):
    config, = json.loads(Path(f"mobile/{PLAN}.xctestplan").read_bytes())["configurations"]
    expected = expected_for(selector)
    found, records, reveals = {}, {}, []
    for entry in entries:
        require(entry["fileValid"], "Invalid or repeated attachment file")
        if not entry["direct"]:
            continue
        title, name, path = entry["title"], entry["name"], Path(entry["file"])
        # RUN4165-01: fail closed, never mislabel, if a title escapes normalization.
        require(not re.search(UNIQUIFIER, name), "Unnormalized attachment name "+title)
        require(entry["owner"] == selector+"()" and entry["exportDeviceId"] == device
                and entry["configurationName"] == config["name"], "Invalid direct capture "+title)
        require(entry["failure"] is False, "Failed capture "+title)
        if name.startswith("4165-more-reveal") and selector in (EXTRA, LARGEST):
            require(not title.endswith(".png"), "Reveal record must be text")
            reveals.append(dict(entry, text=path.read_text(encoding="utf-8")))
            continue
        require(name in expected and name not in found, "Unexpected or repeated "+title)
        if expected[name]:
            require(not title.endswith(".png"), "Wrong text receipt type")
            records[name] = path.read_text(encoding="utf-8")
            require(records[name].strip(), "Empty receipt")
        else:
            require(not title.endswith(".txt"), "Wrong screenshot type")
            screenshot(path, family)
        found[name] = entry
    require(found.keys() == expected.keys(),
            "Missing direct evidence: "+", ".join(sorted(expected.keys()-found.keys())))
    if selector in (MATERIAL, EXTRA, LARGEST):
        size = {MATERIAL: "default", EXTRA: "extra-large", LARGEST: "largest"}[selector]
        require(found["4165-more-"+size+"-open"]["sha256"] != found["4165-more-"+size+"-selected"]["sha256"],
                "No visible selection difference")
        if selector == LARGEST:
            same = found["4165-more-largest-last-choice"]["sha256"] == found["4165-more-largest-open"]["sha256"]
            found["4165-more-largest-last-choice"]["lastChoiceEqualsOpen"] = same
            # B4165I-10: D4165V5-01 point 3 (scrolled last choice) is compact iPhone only; on iPad the whole AX5
            # menu fits unscrolled (D4165V5-02), so equality is a diagnostic there, never a failure.
            if family == "iPhone":
                require(not same, "Last choice identical to open menu")
        if selector == MATERIAL:
            require(found["4165-chip-default-selected"]["sha256"] != found["4165-chip-default-deselected"]["sha256"],
                    "No PLA change")
        else:
            require(reveals, "Missing reveal records")
            verify_reveals(reveals, family, selector)
    if selector == MARKS:
        require(len({found[n]["sha256"] for n in expected}) == 2, "No visible #4216 selection difference")
    for key, text in records.items():
        if key.endswith("-dismissal"):
            verify_dismissal(text, family)
        if key.endswith("-identity"):
            verify_identity(text, key[:-len("-identity")], family)


def collect(variant, group, selectors, mobile, out, metadata, check_tree):
    family, device = metadata["family"], metadata["udid"]
    results = []
    index = out/"methods.json"
    for number, selector in enumerate(selectors, 1):
        method = selector.split("/")[1]
        current = out/f"{number:02d}-{method}"
        current.mkdir()
        bundle = str(current/"Run.xcresult")
        cmd = [sys.executable, "scripts/run-tests.py", "--invocation-timeout", str(LIMIT), "--",
               *native.args_for(PLAN, device), "-testLanguage", "en", "-testRegion", "US",
               "-parallel-testing-enabled", "NO", "-disable-concurrent-destination-testing",
               "-test-timeouts-enabled", "YES", "-maximum-test-execution-time-allowance", "600",
               "test-without-building", "-only-testing:PrintFarmerUITests/"+selector, "-resultBundlePath", bundle]
        (current/"source.json").write_text(json.dumps(dict(metadata, selector=selector, group=group,
                                                         command=cmd), indent=2))
        check_tree()
        utc_day(variant+" "+method+" before")
        ownership.destination("direct", variant+"-"+method+"-test")
        result = dict(selector=selector, status="incomplete", firstAttemptRequired=selector in FIRST_ATTEMPT)
        results.append(result)
        index.write_text(json.dumps(results, indent=2))
        started = time.monotonic()
        attachments = current/"attachments.json"
        try:
            with (current/"test.log").open("xb") as log:
                code = subprocess.run(cmd, cwd=mobile, stdout=log, stderr=subprocess.STDOUT).returncode
            result.update(exit=code, seconds=time.monotonic()-started)
            native.export_bundle(mobile, current, bundle)
            # Every exported attachment is recorded before any judgement, so a negative keeps its provenance.
            entries = inventory(current, device, family, selector, variant, metadata["tree"])
            attachments.write_text(json.dumps(entries, indent=2))
            dest = verified_destination(current, family, device, PLAN)
            for entry in entries:
                entry.update(runtime=dest["osVersion"], runtimeBuild=dest["osBuildNumber"], destinationVerified=True)
            attachments.write_text(json.dumps(entries, indent=2))
            verify_images(current, device, family, selector, entries)
            attachments.write_text(json.dumps(entries, indent=2))
            verify_native(current, family, device, code, selector, PLAN)
            utc_day(variant+" "+method+" after")
            result["status"] = "passed"
        except Exception as error:
            # Any failure is negative or incomplete for this selector only; the rest of the group still runs.
            result.update(status="negative-or-incomplete", reason=type(error).__name__+": "+str(error))
        index.write_text(json.dumps(results, indent=2))
        check_tree()
    require(all(r["status"] == "passed" for r in results), variant+" "+group+": negative or incomplete")


def root_for(variant):
    return Path(os.environ["RUNNER_TEMP"])/("i2p-"+variant)


def run(variant, step):
    root = root_for(variant)
    work = "--work-tree="+str(root/"app")
    env = dict(os.environ, GIT_INDEX_FILE=str(root/"source.index"))
    label, tree, mobile_tree, view, test_blob, source_test = VARIANTS[variant]
    if step == "prepare":
        (root/"app").mkdir(parents=True)
        require(build_tree(variant, env) == tree, "Wrong prepared tree")
        git(work, "checkout-index", "--all", "--index", env=env)
        git(work, "diff-files", "--exit-code", env=env)
        return
    family = os.environ["SIMULATOR_FAMILY"]
    device = os.environ["SIMULATOR_UDID"]
    require(family in FAMILIES and device == Path("evidence/created.txt").read_text().strip(), "Device changed")

    def check_tree():
        require(git("write-tree", env=env) == tree, "Unexpected source tree")
        git(work, "diff-files", "--exit-code", env=env)
    check_tree()
    out = Path.cwd()/"evidence"/variant/step
    out.mkdir(parents=True)
    metadata = dict(label=label, parent=PARENT, head=HEAD, headTree=HEAD_TREE, headMobile=HEAD_MOBILE,
                    tree=tree, mobile=mobile_tree, view=view, executedTestBlob=test_blob, sourceTestBlob=source_test,
                    variant=variant, step=step, appTree=APP_TREES[variant],
                    launchContentSize={sel: LAUNCH[sel] for g in groups(variant).values() for sel in g},
                    callOrder=CALL_ORDER, amendment=AMENDMENT, patches=PATCHES, groups=groups(variant),
                    udid=device, family=family, model=FAMILIES[family], day=DAY, kit=os.environ["GITHUB_SHA"],
                    run=os.environ["GITHUB_RUN_ID"], runAttempt=os.environ["GITHUB_RUN_ATTEMPT"],
                    job=os.environ["GITHUB_JOB"], runner=os.environ.get("RUNNER_NAME", ""))
    (out/"source.json").write_text(json.dumps(metadata, indent=2))
    mobile = root/"app"/"mobile"
    if step == "build":
        with (out/(PLAN+".log")).open("w") as log:
            ownership.destination("direct", variant+"-build")
            subprocess.run(["xcodebuild", *native.args_for(PLAN, device), "build-for-testing"], cwd=mobile, stdout=log,
                           env=runpy.run_path("mobile/scripts/run-tests.py")["xcodebuild_environment"](),
                           stderr=subprocess.STDOUT, timeout=1200, check=True)
        git(work, "diff-files", "--exit-code", env=env)
        (root/"compiled").write_text(tree)
        return
    require((root/"compiled").read_text() == tree, "Missing build")
    ownership.destination("direct", variant+"-"+step+"-appearance-test")
    appearance = ownership.record(variant+"-"+step+"-appearance.txt", (*ownership.SIM, "ui", device, "appearance"), 20)
    require(re.fullmatch(rb"(?:current appearance:\s*)?light", appearance.strip().lower()), "Expected light simulator")
    require(step in groups(variant), "Unknown group")
    collect(variant, step, groups(variant)[step], mobile, out, metadata, check_tree)


def manifest(root):
    """Aggregate per-test attachment records and hash every retained original, never editing it."""
    attachments, methods = [], {}
    for path in sorted(root.glob("*/*/[0-9][0-9]-*/attachments.json")):
        attachments.extend(json.loads(path.read_bytes()))
    for path in sorted(root.glob("*/*/methods.json")):
        methods[str(path.parent.relative_to(root))] = json.loads(path.read_bytes())
    for item in attachments:
        require(item["sha256"] is None or hashlib.sha256(Path(item["file"]).read_bytes()).hexdigest() == item["sha256"],
                "Edited "+item["file"])
    labels = {}
    for item in attachments:
        labels.setdefault(item["label"], []).append(item["file"])
    record = dict(head=HEAD, tree=HEAD_TREE, mobile=HEAD_MOBILE, view=VARIANTS["after"][3],
                  test=VARIANTS["after"][4], before=dict(commit=PARENT, mobile=PARENT_MOBILE,
                                                         label=VARIANTS["before"][0],
                                                         executedTree=VARIANTS["before"][1],
                                                         executedMobile=VARIANTS["before"][2],
                                                         test=VARIANTS["before"][4],
                                                         harnessPatchSha256=PATCHES["4165-i2p-before-harness.patch"],
                                                         appTree=APP_TREES["before"]),
                  appTree=APP_TREES["after"], launchContentSize=LAUNCH, callOrder=CALL_ORDER,
                  amendment=AMENDMENT, run=os.environ.get("GITHUB_RUN_ID"), kit=os.environ.get("GITHUB_SHA"),
                  family=os.environ.get("IOS_SIMULATOR_DEVICE_FAMILY"), firstAttempt=FIRST_ATTEMPT,
                  pairs=PAIRS, pushRule=PUSH_RULE, methods=methods, labels=labels, attachments=attachments,
                  open=dict(OPEN, source="binding amendment 1, SHA-256 "+(AMENDMENT or "UNFROZEN")),
                  reviewPacket="Job and artifact IDs, artifact digest and reviewer pixel checks (keyed by SHA-256) "
                               "belong in the separate review packet, never in this record.")
    (root/"run-record.json").write_text(json.dumps(record, indent=2))
    lines = []
    for path in sorted(p for p in root.rglob("*") if p.is_file() and not p.is_symlink() and p.name != "SHA256SUMS"):
        lines.append(hashlib.sha256(path.read_bytes()).hexdigest()+"  "+str(path.relative_to(root)))
    (root/"SHA256SUMS").write_text("\n".join(lines)+"\n")


if __name__ == "__main__":
    command, *rest = sys.argv[1:]
    require(os.environ["GITHUB_REPOSITORY"] == "OlyForge3D/PrintFarmer"
            and os.environ["GITHUB_REF"] == REFS[os.environ["IOS_SIMULATOR_DEVICE_FAMILY"]]
            and os.environ["GITHUB_EVENT_NAME"] == "push" and os.environ["GITHUB_RUN_ATTEMPT"] == "1", "Wrong event")
    if command == "admit":
        event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_bytes(), object_pairs_hook=ownership.unique)
        admit(event, os.environ["GITHUB_SHA"], os.environ["GITHUB_RUN_ATTEMPT"])
        for variant in ORDER:
            run(variant, "prepare")
        pair_check()
        with open(os.environ["GITHUB_ENV"], "a") as stream:
            print("I2P_ADMITTED="+os.environ["GITHUB_SHA"], file=stream)
    elif command == "manifest":
        manifest(Path.cwd()/"evidence")
    elif os.environ.get("I2P_ADMITTED") != os.environ["GITHUB_SHA"]:
        raise ValueError("Admission closed")
    elif command in ownership.STEPS:
        if command == "boot":
            utc_day("before status bar override")
        ownership.STEPS[command]("direct")
    else:
        variant, = rest
        require(variant in VARIANTS and command in ("build", *groups(variant)), "Unknown step")
        run(variant, command)
