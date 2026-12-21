"""#4166 r10 native receipts (strict and OA-1 capture lanes). Records evidence only; never classifies or passes it."""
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
NAME = ".github/qualify-4166-r10/"
WORKFLOW = ".github/workflows/ios-4166-r10.yml"
# One fresh branch per family; lanes run with max-parallel 1. The shared concurrency group holds one running and at
# most one pending run; a newer queued run cancels the pending one even with cancel-in-progress false, and a cancelled
# run can never be re-run (admission needs attempt 1 of a creation push). PUSH_RULE is the operator rule.
REFS = {"iPhone": "refs/heads/jpapiez-squad-4166-r10-phone", "iPad": "refs/heads/jpapiez-squad-4166-r10-tablet"}
# r8 L23-27 named 9b7c90a4. Re-pinned by the coordinator (2026-12-21) to development 393b2b85, which includes the
# #4307 restoration tolerance (b2e44536); Before product files stay at this parent, the kit commit's only parent.
PARENT = "393b2b85cd43999df3d91a032d686d79f551a14a"
PARENT_TREE = "c3a85113c3f61d8a7d0c32c77ac8194d341daad8"
# Capture source (After commit; r8 L26 named 4310762b): local sync merge 1d1aac0d of #4166 c80b860c with PARENT, whose
# only conflict was mobile/CHANGELOG.md. Rebuilt from 4166-candidate.patch; never the stale merge c80b860c.
SOURCE = "1d1aac0de5c32be635dd4dfcd3a934ba548f00a1"
SOURCE_TREE = "fd9ac0e0545ef2105d7e9058ff10003b6fefaa0d"
# Re-checked development base (Hudson, 2026-12-21): JobListView 9ce5b44c at 9b7c90a4 and here. Of HISTORY_PATHS only
# RootNavigationChrome.swift differs from 9b7c90a4 (#4286, +26: accessibilitySizedTitleDisplayMode, no History caller).
DEVELOPMENT = "393b2b85cd43999df3d91a032d686d79f551a14a"
# Frozen documents every run record cites (r8 L10-11; RN1 closes DR-4166P-16/-17).
DOCUMENTS = {
    "r8": "2a509c3cfa74199a3d4867e2696b3afc598a41b1802384f5ad819b705183af26",
    "A-r8": "ade10ce61a54f4e95ae6ca645d56831ffc73714d4548bb0cb880c307a8600ca7",
    "OA-1": "9c43921bc2cc7d53bf985b39de9edf09e827c4221f92b1d8d3d71e7dac3fb477",
    "RN1": "5862c0629a93b96ca32dc71c62e4eadd1b55ec49641d9500cc7fd100a5e9137e",
    "C1-C8 (R11 scope, owner decision pending)": "5aef73c514e01fbb170da997aa5c412c4d32652afa56f0adf56537eb63335118",
}
# Approved UTC day: unset until approved; admission and every test fail closed.
DAY = "2026-12-22"
PATCHES = {
    "4166-candidate.patch": "b8bcb67e54917fafbee4af27870e84c689eb7eef376a2c56ddcf22422d27d3be",
    "4166-O-R1R4.patch": "faa9a6844a3ba1d4ac3a7b71b23a0e78b953070f02eb809d0246e14d285e68eb",
    "4166-O-CP01.patch": "b3010b6259b0f510893c9782740fb84f5a8c553552c8d58e05503e6efffa4e3d",
}
FROZEN = {"native.py": "e26d41ac00ea12e9c1f2b638a7d13a2ed3ae87be"}
JOBS = "mobile/PrintFarmer/Views/Jobs/JobListView.swift"
SHOTS = "mobile/PrintFarmerUITests/AppStoreScreenshotUITests.swift"
SHIFT = "mobile/PrintFarmerUITests/ShiftTasksUITests.swift"
BEFORE_JOBS = "9ce5b44c46a9dcb3ef7808ec77616507c5b8de25"
AFTER_JOBS = "d988e56f158aa376db4df0b7050f31dcaa5a3993"
STRICT_SHOTS = "21182b102f49dbd503e8cf3caffc6dafd66b08d0"
BASE_SHIFT = "57e1ce85245a62790edec0273d853bf7d7f6a370"
# OA-1 listings: (file, base blob, executed blob, numstat, OA-1 diff SHA-256). OA-1 froze O-R1R4 on dca9d37e -> 75ecd794;
# the unchanged patch replays here onto 21182b10 at L2022 (OA-1 L1789) with a byte-identical hunk body.
OVERLAYS = {
    "O-R1R4": (SHOTS, STRICT_SHOTS, "ecaaeb9ff6f33b1cc700c9f9a0d5966961677903", "187\t0",
               "c99680cdece2feb5cf97504a5b7b347c5c39f3a9468987faf44f191c9e22f490"),
    "O-CP01": (SHIFT, BASE_SHIFT, "9e26daac80bd7b365af7c00f2e3e0a65662a75e1", "143\t0",
               "156b465074fbc47997fe9ed7c701dd080b35fea2482e8909374d49669cff836e"),
}
PROHIBITED = {"b49acf48", "298849ce", "78af04bd", "6209544e"}
# lane -> (leg, executed tree, executed mobile/, JobListView, AppStoreScreenshotUITests, ShiftTasksUITests)
LANES = {
    "strict": ("After", SOURCE_TREE, "8040ab608f1157e4de05c00a48668a292fe6ff57", AFTER_JOBS, STRICT_SHOTS, BASE_SHIFT),
    "capture-after": ("After", "20ff4bacf39662b12b5babea17f7ace6fa557ff9", "d49a683819f2138869b7bd23a974c4b31c8b5d19",
                      AFTER_JOBS, OVERLAYS["O-R1R4"][2], OVERLAYS["O-CP01"][2]),
    "capture-before": ("Before", "5ea9401df6ecddc249a580df948f22853412a670",
                       "0527e4db3ee4115e0efb3232526a8c341069e257",
                       BEFORE_JOBS, OVERLAYS["O-R1R4"][2], OVERLAYS["O-CP01"][2]),
}
ORDER = tuple(LANES)
CONTRACT = ("scripts/run-tests.py", "scripts/report-ui-coverage.py", "ui-coverage/catalog.json",
            "PrintFarmer.xctestplan", "CatalogVisualAccessibility.xctestplan", "PrintFarmerUITests/PrintFarmerUITests.swift")
FAMILIES = {"iPhone": "iPhone 15", "iPad": "iPad Pro 13-inch (M5)"}
MODELS = {"iPhone": "iPhone15,4", "iPad": "iPad17,4"}
SCREENS = {"iPhone": (1178, 2556), "iPad": (2064, 2752)}
WINDOWS = {"iPhone": (393, 852), "iPad": (1032, 1376)}
AX5 = {"iPhone": (120.66666666666663, 63.333333333333314), "iPad": (120.5, 63.5)}
LIMIT = 900
# B4166K-04: workflow job cap in minutes; one lane job, worst case 8 selectors x (15 invocation + 5 export).
JOB_CAP = 270
PUSH_RULE = ("Push a family only when no run in concurrency group ios-4165-4166-direct is pending or running "
             "(#4165 kits included), and only when queue time plus 3 x %d minutes cannot cross UTC midnight on DAY."
             % JOB_CAP)
# DR-4166K-02.
TEST_OPTIONS_NOTE = ("-testLanguage en -testRegion US are xcodebuild test options on every lane, including O-CP01's "
                     "PrintFarmer plan, which PR CI runs without them. They are not overlay launch arguments and are "
                     "not visible in recorded arguments.")
# DR-4166K-03.
CHECKS_NOTE = "kit-assisted, informational, non-gating; never a native negative or an R9/R10 result (r8 L262)"
# B4166K-06 / DR-4166K-06: sources of SCREENS, WINDOWS and AX5, per executed tree and JobListView blob.
CONSTANTS_SOURCE = (
    "SCREENS, WINDOWS and AX5 are carried unchanged from v8 kit 4fdef47b proof.py L59-61 (L58 is MODELS). "
    "Held hosted observations that match them, by executed tree and JobListView blob: "
    "run 49995730872 (artifacts 17094876581 iPhone, 17098955345 iPad), trees c1d65dbe and f5d91367, JobListView "
    "24948655, iPhone AX5 values in catalog-controls/iPhone-17094876581.log L55-57; "
    "run 50114908059 (17148325374, 17151462185), tree ab066668, JobListView 95845a28; "
    "run 50179308889 (17182167897), tree 375477c7, JobListView 95845a28; "
    "run 50203163871 (17189870634), tree b1cdfa16, JobListView 1e0668d9, iPad AX5 frame "
    "(895.5, 86.0, 120.5, 63.5) in testJobHistoryDoneFrameDismissesFromEachCorner/exports/68A2B02C-....txt "
    "(sha256 97fc8d80...). The only tree that executed 01471a19, 41413723, ran the PETG probes and holds no Done "
    "record, so it is not cited. Informational only (CHECKS_NOTE); no claim is made about the JobListView blob that "
    "produced them, or about 9ce5b44c or d988e56f geometry.")
# B4166K-03: History inputs that must be unchanged between the re-checked base and the development tip.
HISTORY_PATHS = ("mobile/PrintFarmer/Views/Jobs/JobListView.swift",
                 "mobile/PrintFarmer/ViewModels/JobListViewModel.swift",
                 "mobile/PrintFarmer/Views/Components/RootNavigationChrome.swift",
                 "mobile/PrintFarmer/Views/ContentView.swift",
                 "mobile/PrintFarmerUITests/ShiftTasksUITests.swift",
                 "mobile/PrintFarmerUITests/PrintFarmerUITests.swift",
                 "mobile/PrintFarmer.xctestplan")
RESTART = "Restarting after unexpected exit, crash, or test timeout"
CAT = "CatalogVisualAccessibilityUITests/"
CAPTURE = CAT+"testCaptureHistoryAndJobDetail"
CORNERS = CAT+"testJobHistoryDoneFrameDismissesFromEachCorner"
LANDSCAPE = "HistoryLandscapeUITests/testHistoryLandscapeLarge"
SIZES = tuple("UICTContentSizeCategory"+s for s in ("L", "XXXL", "AccessibilityXXXL"))
TAPS = {"centre": (0.5, 0.5), "top-leading": (0.1, 0.1), "top-trailing": (0.9, 0.1),
        "bottom-leading": (0.1, 0.9), "bottom-trailing": (0.9, 0.9)}
# selector -> (plan, R gate, legs, families). Strict lanes: unmodified STRICT_SHOTS (r8 L290-297 named dca9d37e).
SELECTORS = {
    CAPTURE: ("CatalogVisualAccessibility", "R9/R10 strict four + catalog 17", ("strict",), ("iPhone", "iPad")),
    CAT+"testJobHistoryNavigationAndReopening": ("CatalogVisualAccessibility", "R9 strict four", ("strict",),
                                                 ("iPhone", "iPad")),
    CAT+"testJobHistoryDoneScalesAtAccessibilitySize": ("CatalogVisualAccessibility", "R9 strict four", ("strict",),
                                                        ("iPhone", "iPad")),
    CORNERS: ("CatalogVisualAccessibility", "R9 strict four (15 activation points)", ("strict",), ("iPhone", "iPad")),
    # OA-1 O-R1R4 (plan CatalogVisualAccessibility, "Native candidates").
    CAT+"testOriginalHistoryLarge": ("CatalogVisualAccessibility", "R1/R4", ("capture-before", "capture-after"),
                                     ("iPhone", "iPad")),
    CAT+"testOriginalHistoryXXXL": ("CatalogVisualAccessibility", "R1/R4", ("capture-before", "capture-after"),
                                    ("iPhone", "iPad")),
    CAT+"testOriginalHistoryAX5": ("CatalogVisualAccessibility", "R1/R4", ("capture-before", "capture-after"),
                                   ("iPhone", "iPad")),
    CAT+"testOriginalHistoryLightLarge": ("CatalogVisualAccessibility", "R2/R6 + DR02",
                                          ("capture-before", "capture-after"), ("iPhone", "iPad")),
    CAT+"testOriginalHistoryLightXXXL": ("CatalogVisualAccessibility", "R2/R6 + DR02", ("capture-after",),
                                         ("iPhone", "iPad")),
    CAT+"testOriginalHistoryLightAX5": ("CatalogVisualAccessibility", "R2/R6 + DR02", ("capture-after",), ("iPhone",)),
    CAT+"testOriginalHistoryLandscapeDragAX5": ("CatalogVisualAccessibility", "R8 (27.2 leg)", ("capture-after",),
                                                ("iPhone",)),
    # OA-1 O-CP01 (plan PrintFarmer, "Default"); returned UNVERIFIED for DR-05 (r8 L6-8).
    LANDSCAPE: ("PrintFarmer", "R3/R5 (DR-05 UNVERIFIED by rule)", ("capture-before", "capture-after"),
                ("iPhone", "iPad")),
}
# Held, not dropped, until the owner decides R11/DR-09(a) in the owner's own words (r8 L276-288). R7 is unfunded.
HELD = ["R11 archived-pin leg (26.5, Xcode 26.6 17F113, iOS-26-5 23F77): dark portrait Large Before+After, AX5 After",
        "R11 26.5 strict lane: the four CatalogVisualAccessibility selectors with catalog 17 receipt",
        "R8 26.5 leg", "DR-09(a)", "CP03 23F77 preinstall block", "R7 (unfunded; no OA-1 listing)"]
NOT_CLAIMED = "Nothing here claims or accepts R7, DR-05 (OPEN on d988e56f) or R11."
# Carry-over condition 5: no captured flow through Certificate Trust, Spool Inventory or Servers.
FORBIDDEN = re.compile(r"certificateTrust\w*|serversList|serversEmptyState|serverEditor\w*|addFirstServerView"
                       r"|serverManagementError|inventory\.\w[\w.-]*|Tap \"?tab\.filament")


def plans(lane):
    return sorted({SELECTORS[s][0] for s in selectors(lane, None)})


def selectors(lane, family):
    return [s for s, (_, _, legs, families) in SELECTORS.items()
            if lane in legs and (family is None or family in families)]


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


def development_check(tip=None):
    """r8 L23-24: re-check the integration base; a changed History input invalidates R1-R11, other files do not."""
    tip = git("rev-parse", tip or "refs/remotes/origin/development")
    # --no-renames lists both sides of a rename, so renaming a History input away still fails closed.
    changed = git("diff", "--no-renames", "--name-only", DEVELOPMENT, tip, "--", "mobile/").splitlines()
    history = sorted(set(changed) & set(HISTORY_PATHS))
    require(not history, "Development History inputs changed since "+DEVELOPMENT[:8]+": "+", ".join(history))
    require(git("rev-parse", tip+":"+JOBS) == BEFORE_JOBS == git("rev-parse", PARENT+":"+JOBS)
            == git("rev-parse", DEVELOPMENT+":"+JOBS), "Development History code changed")
    return dict(tip=tip, recheckedBase=DEVELOPMENT, tipEqualsBase=tip == DEVELOPMENT, jobListView=BEFORE_JOBS,
                mobileChanged=changed, historyPaths=list(HISTORY_PATHS))


def admit(event, sha, attempt):
    require(event["ref"] == REFS[os.environ["IOS_SIMULATOR_DEVICE_FAMILY"]] and event["created"] is True
            and event["before"] == "0"*40 and event["after"] == sha and attempt == "1", "Not a fresh creation")
    require(git("rev-list", "--parents", "-1", "HEAD") == sha+" "+PARENT, "Unexpected parent")
    files = [NAME+s for s in ("proof.py", "test_proof.py", "ownership.py", "test_ownership_retry.py",
                              *FROZEN, *PATCHES)] + [WORKFLOW]
    require(sorted(git("diff", "--name-status", PARENT, sha).splitlines()) == sorted("A\t"+f for f in files)
            and not git("status", "--porcelain"), "Unexpected branch content")
    for name, blob in FROZEN.items():
        require(git("rev-parse", sha+":"+NAME+name) == blob, "Unexpected "+name)
    for name, digest in PATCHES.items():
        require(hashlib.sha256((KIT/name).read_bytes()).hexdigest() == digest, "Changed "+name)
    development_check()
    utc_day("admission")


def overlay_base(tree):
    """Each overlay applies only to its exact base blob; e.g. merge c80b860c (AppStoreScreenshotUITests 6209544e) fails."""
    for listing, (path, base, *_ ) in OVERLAYS.items():
        found = git("rev-parse", tree+":"+path)
        require(found[:8] not in PROHIBITED and found == base, listing+" base is "+found+", not "+base)


def build_tree(lane, env, base=PARENT):
    leg, executed, mobile, jobs, shots, shift = LANES[lane]
    apply = lambda name: git("apply", "--cached", "--whitespace=error", str(KIT/name), env=env)
    git("read-tree", base, env=env)
    require(git("write-tree", env=env) == PARENT_TREE, "Wrong parent tree")
    apply("4166-candidate.patch")
    require(git("write-tree", env=env) == SOURCE_TREE, "Not the capture source tree "+SOURCE_TREE[:8])
    if lane != "strict":
        overlay_base(SOURCE_TREE)
        for listing, (path, _, blob, numstat, _) in OVERLAYS.items():
            before = git("write-tree", env=env)
            apply("4166-"+listing+".patch")
            after = git("write-tree", env=env)
            # Additive only against the exact base (r8 L305-309).
            require(git("diff", "--numstat", before, after) == numstat+"\t"+path
                    and git("rev-parse", after+":"+path) == blob, listing+" is not its frozen OA-1 blob")
        if leg == "Before":
            git("update-index", "--cacheinfo", "100644,"+BEFORE_JOBS+","+JOBS, env=env)
    tree = git("write-tree", env=env)
    require(tree == executed and git("rev-parse", tree+":mobile") == mobile
            and [git("rev-parse", tree+":"+p) for p in (JOBS, SHOTS, SHIFT)] == [jobs, shots, shift],
            "Wrong executed tree "+lane)
    for suffix in CONTRACT:
        path = ":mobile/"+suffix
        require(git("rev-parse", tree+path) == git("rev-parse", PARENT+path), "Changed evidence contract "+suffix)
    return tree


def pair_check():
    trees = {lane: LANES[lane][1] for lane in ORDER}
    names = lambda a, b: sorted(git("diff", "--name-only", a, b).splitlines())
    require(names(trees["capture-before"], trees["capture-after"]) == [JOBS], "Capture pair differs outside JobListView")
    require(names(trees["strict"], trees["capture-after"]) == sorted([SHOTS, SHIFT]), "Strict lane carries an overlay")
    require(names(PARENT_TREE, trees["capture-before"]) == sorted(["mobile/CHANGELOG.md", "mobile/PRODUCT.md", SHOTS, SHIFT]),
            "Before product files differ from "+PARENT[:8])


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


def verify_activations(records, family):
    width, height = WINDOWS[family]
    frames = {}
    for size in SIZES:
        header, *rows = records["4166-history-done-activations-"+size].splitlines()
        require(header == "size\tpoint\tnormalized\tframe\tscreenPoint" and len(rows) == len(TAPS),
                "Missing History activation")
        for row, (name, offset) in zip(rows, TAPS.items(), strict=True):
            category, point, normalized, frame, screen = row.split("\t")
            require((category, point) == (size, name) and numbers(normalized, 2) == offset, "Wrong History point")
            x, y, w, h = box = geometry(frame, 4)
            require(w >= 44 and h >= 44 and x >= 0 and y >= 0 and x+w <= width and y+h <= height,
                    "Undersized or offscreen Done")
            if size == SIZES[-1]:
                min_w, min_h = AX5[family]
                require(w >= min_w and h >= min_h and h > frames[SIZES[0]][3]+10, "AX5 Done failed to scale")
            require(frames.setdefault(size, box) == box, "Changed Done frame on reopening")
            dx, dy = offset
            sx, sy = geometry(screen, 2)
            require(all(abs(a-b) <= math.ulp(b) for a, b in ((sx, x+dx*w), (sy, y+dy*h))),
                    "History point differs from settled frame")
    return frames


def verify_catalog(out, device, family, head):
    directory = out/"exports"
    contract = runpy.run_path("mobile/scripts/report-ui-coverage.py")
    files = contract["exported_attachments"](directory)
    required = ("17-job-history", "18-job-detail")
    require(set(files) == {f"catalog.{key}.{ext}" for key in required for ext in ("png", "json")},
            "Missing or unexpected catalog pair")
    owners = []
    for group in json.loads((directory/"manifest.json").read_bytes(), object_pairs_hook=ownership.unique):
        for item in group["attachments"]:
            if item["suggestedHumanReadableName"].startswith("catalog-"):
                require(item["deviceId"] == device and item["configurationName"] == "Native candidates"
                        and group["testIdentifier"] == CAPTURE+"()", "Unexpected catalog owner")
                owners.append(item["exportedFileName"])
    require(len(set(owners)) == len(owners) == 4 and set(owners) == {f.name for f in files.values()},
            "Duplicate, failed or unsettled catalog capture")
    catalog = json.loads(Path("mobile/ui-coverage/catalog.json").read_bytes())
    results = contract["report"](catalog, files, family, head)["scenarioResults"]
    frames = set()
    for key in required:
        frames.add(png(files["catalog."+key+".png"], family))
        require(results[key]["status"] == "captured-audit-passed", "Missing or failed audit: "+key)
        require(results[key]["device"] == MODELS[family], "Unexpected catalog model: "+key)
    require(len(frames) == 1 and len({results[key]["sha256"] for key in required}) == 2,
            "History and job detail require different images of the same screen size")
    return {key: results[key] for key in required}




def png_facts(path):
    """Pixel extents, EXIF and XMP orientation read on the original bytes; never alters or judges them."""
    data = path.read_bytes()
    facts = dict(bytes=len(data), sha256=hashlib.sha256(data).hexdigest())
    if data[:16] != b"\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR" or len(data) < 45:
        return dict(facts, valid=False, reason="not a PNG")
    facts.update(zip(("width", "height"), struct.unpack(">II", data[16:24])))
    pos, exif, xmp = 8, None, []
    try:
        while pos < len(data):
            size = int.from_bytes(data[pos:pos+4], "big")
            end, kind = pos+8+size, data[pos+4:pos+8]
            require(end+4 <= len(data) and zlib.crc32(data[pos+4:end]) == int.from_bytes(data[end:end+4], "big"),
                    "Incomplete PNG")
            if kind == b"eXIf":
                require(exif is None, "Repeated eXIf")
                exif = native.exif_orientation(data[pos+8:end])
            if kind == b"iTXt" and data[pos+8:end].startswith(b"XML:com.adobe.xmp\0"):
                xmp.extend(re.findall(rb"tiff:Orientation(?:>|=\")(\d)", data[pos+8:end]))
            if kind == b"IEND":
                return dict(facts, valid=end+4 == len(data), exifOrientation=exif,
                            xmpOrientation=[x.decode() for x in xmp])
            pos = end+4
    except (ValueError, struct.error) as error:
        return dict(facts, valid=False, reason=str(error))
    return dict(facts, valid=False, reason="Missing IEND")


def issues(out):
    """Every issueEmitted event verbatim, with its one-based line (OA-1 rule 7: StartingLineNumber + 1).

    Parsed line by line (B4166K-07): an unreadable line is returned as a problem and the rest of the stream is kept.
    """
    found, bad = [], []
    with (out/"Run.events.jsonl").open(errors="replace") as stream:
        for number, line in enumerate(stream, 1):
            try:
                event = json.loads(line)
                kind = event["name"]["_value"]
            except Exception as error:
                bad.append("event line %d: %s: %s" % (number, type(error).__name__, error))
                continue
            if kind != "issueEmitted":
                continue
            payload = event.get("structuredPayload", {})
            text = json.dumps(payload)
            location = re.search(r"StartingLineNumber=(\d+)", text)
            found.append(dict(severity=payload.get("severity", {}).get("_value"),
                              message=payload.get("issue", {}).get("message", {}).get("_value"),
                              testCase=payload.get("issue", {}).get("testCaseName", {}).get("_value"),
                              file=(re.search(r"file://[^#\"]*", text) or [None])[0],
                              oneBasedLine=int(location[1])+1 if location else None, raw=payload))
    return found, bad


def execution(out, family, device, code, selector, plan):
    """Provenance of one invocation (r8 L377): any mismatch rejects that invocation's receipts."""
    def read(file):
        return json.loads((out/file).read_bytes(), object_pairs_hook=ownership.unique)
    summary, timing, tests = read("summary.json"), read("Run.timing.json"), read("tests.json")
    target, = summary["devicesAndConfigurations"]
    dest = target["device"]
    config, = json.loads(Path(f"mobile/{plan}.xctestplan").read_bytes())["configurations"]
    require(target["testPlanConfiguration"]["configurationName"] == config["name"]
            and summary["environmentDescription"].startswith(plan+" · Built with macOS 27.")
            and tests["devices"] == [dest], "Wrong test plan or destination")
    require(dest["deviceId"] == device and dest["modelName"] == FAMILIES[family] and dest["osBuildNumber"] == "24B8117"
            and dest["osVersion"] == "27.2" and dest["platform"] == "iOS Simulator", "Wrong simulator")
    events = runpy.run_path("mobile/scripts/run-tests.py")["TestEvents"]()
    with (out/"Run.events.jsonl").open() as stream:
        events.read(stream, 0)
    attempt, = timing["attempt_results"]
    require(not events.partial_line and not events.active and events.invocation_started == events.invocation_finished
            == events.action_started == events.action_finished == 1, "Incomplete event stream")
    require([t["identifier"] for t in events.tests] == [selector+"()"], "Not exactly the one selected test")
    require(attempt["attempt"] == timing["max_attempts_per_test"] == 1 and not timing["retry_selectors"]
            and timing["attempts_by_test"] == {t["identifier"]: [t] for t in timing["tests"]}
            and "Restarting after" not in (out/"test.log").read_text(errors="replace"),
            "Repeated or restarted execution")
    return dict(deviceId=dest["deviceId"], model=dest["modelName"], osVersion=dest["osVersion"],
                osBuild=dest["osBuildNumber"], configuration=config["name"], exit=code,
                status=events.tests[0]["status"], summaryResult=summary["result"],
                attemptsByTest=timing["attempts_by_test"])


def runner(out, code):
    """H4166K-03: process, timing and stream must agree on one clean invocation; any problem turns the lane red."""
    problems = []
    if code != 0:
        problems.append("runner exit %s" % code)
    log = out/"test.log"
    if log.is_file() and RESTART in log.read_text(errors="replace"):
        problems.append("restarted execution: "+RESTART)
    try:
        timing = json.loads((out/"Run.timing.json").read_bytes(), object_pairs_hook=ownership.unique)
        attempt, = timing["attempt_results"]
        if not (code == timing["exit_code"] == attempt["exit_code"] == attempt["xcodebuild_exit_code"]
                and timing["xcodebuild_exit_codes"] == [code]):
            problems.append("inconsistent exit codes")
        for key in ("stream_error", "termination_reason"):
            if timing.get(key) is not None or attempt.get(key) is not None:
                problems.append("%s: %s" % (key, timing.get(key) or attempt.get(key)))
        if not (attempt["attempt"] == timing["max_attempts_per_test"] == 1 and not timing["retry_selectors"]
                and all(len(v) == 1 for v in timing["attempts_by_test"].values())):
            problems.append("repeated execution")
    except Exception as error:
        problems.append("timing unreadable: %s: %s" % (type(error).__name__, error))
    return dict(exit=code, problems=problems)


def receipts(out, family, device, selector, lane, plan):
    directory = out/"exports"
    attachments, files, texts, integrity, index = [], set(), {}, [], 0
    for group in json.loads((directory/"manifest.json").read_bytes(), object_pairs_hook=ownership.unique):
        for item in group["attachments"]:
            index += 1
            title, raw = item["suggestedHumanReadableName"], item["exportedFileName"]
            path = directory/raw
            name = re.sub(r"(?:_\d+_"+ownership.UUID.pattern+r")?(?:\.(?:txt|png|jpeg|jpg|mp4|heic|json))?\Z", "", title)
            entry = dict(name=name, title=title, file=os.path.relpath(path, Path.cwd()), sha256=None,
                         owner=group.get("testIdentifier"), deviceId=item.get("deviceId"),
                         configuration=item.get("configurationName"),
                         failureAssociated=item.get("isAssociatedWithFailure"), manifestIndex=index,
                         timestamp=item.get("timestamp"))
            attachments.append(entry)
            if not (Path(raw).name == raw and "\\" not in raw and not path.is_symlink() and path.is_file()
                    and path.resolve() not in files):
                entry["note"] = "invalid or repeated attachment file"
                integrity.append(title+": invalid or repeated attachment file")
                continue
            files.add(path.resolve())
            entry["sha256"] = hashlib.sha256(path.read_bytes()).hexdigest()
            if path.read_bytes()[:8] == b"\x89PNG\r\n\x1a\n":
                entry["png"] = png_facts(path)
            elif title.endswith((".txt", ".json")) or name.endswith(("-record", "-hierarchy", "-activations")) \
                    or "activations" in name:
                texts[name] = entry["text"] = path.read_text(encoding="utf-8", errors="replace")
            if name.startswith("catalog-") and lane != "strict":
                entry["note"] = "capture-lane catalog attachment: never a receipt (OA-1)"
            elif not name.startswith(("4166-", "catalog-")):
                entry["note"] = "XCTest automatic or unrelated attachment: not an observation (OA-1 rule 3)"
    by_name = {a["name"]: a for a in attachments}
    for entry in attachments:
        if not entry["name"].endswith("-record") or "text" not in entry:
            continue
        stem = entry["name"][:-len("-record")]
        try:
            record = json.loads(entry["text"])
        except json.JSONDecodeError:
            entry["recordCheck"] = "unparseable record"
            integrity.append(entry["title"]+": unparseable record")
            continue
        if not isinstance(record, dict):
            entry["recordCheck"] = "unexpected record shape"
            integrity.append(entry["title"]+": unexpected record shape")
            continue
        # O-CP01's record (stem 4166-landscape) names only its own -original; O-R1R4 names the stem or its -last.
        if stem == "4166-landscape":
            original = by_name.get(stem+"-original")
        else:
            original = by_name.get(stem) or by_name.get(stem+"-last")
        length = original["png"]["bytes"] if original and "png" in original else None
        entry["recordCheck"] = dict(confirmed=record.get("confirmed"), pngBytes=record.get("pngBytes"),
                                    original=original["file"] if original else None, originalBytes=length,
                                    pngBytesMatch=None if stem == "4166-landscape"
                                    else record.get("pngBytes") == length if "pngBytes" in record else False,
                                    zone=record.get("zone"), gmt=[record.get("gmtBefore"), record.get("gmtAfter")],
                                    dayMatches=DAY in (record.get("gmtBefore"), record.get("gmtAfter"))
                                    if "gmtBefore" in record else None,
                                    arguments=record.get("arguments"))
        # H4166K-02: integrity only (never pairing or classification): the record must name a valid original.
        if original is None:
            integrity.append(entry["title"]+": missing original")
        elif not original.get("png", {}).get("valid"):
            integrity.append(entry["title"]+": invalid PNG original "+original["title"])
        # OA-1 record rule (d): O-R1R4's HistoryRecord.pngBytes is a required Int; O-CP01's Receipt has none.
        elif stem == "4166-landscape":
            pass
        elif "pngBytes" not in record:
            integrity.append(entry["title"]+": missing pngBytes")
        elif record["pngBytes"] != length:
            integrity.append(entry["title"]+": pngBytes %r != original %r" % (record.get("pngBytes"), length))
    # Carry-over condition 5, fail closed: the log and every text receipt are scanned.
    scanned = (out/"test.log").read_text(errors="replace")+"\n".join(e.get("text", "") for e in attachments)
    breaches = sorted(set(FORBIDDEN.findall(scanned)))
    for entry in attachments:
        entry.pop("text", None)
    checks = {}
    if lane == "strict" and selector == CAPTURE:
        try:
            checks["catalog"] = verify_catalog(out, device, family, os.environ["GITHUB_SHA"])
        except Exception as error:
            checks["catalog"] = "missing or rejected: "+str(error)
    if lane == "strict" and selector == CORNERS:
        try:
            frames = verify_activations({k: v for k, v in texts.items()
                                         if k.startswith("4166-history-done-activations-")}, family)
            checks["activations"] = {k: list(v) for k, v in frames.items()}
        except Exception as error:
            checks["activations"] = "missing or rejected: "+str(error)
    if checks:
        checks["note"] = CHECKS_NOTE
    return attachments, breaches, checks, integrity


def collect(lane, mobile, out, metadata, check_tree):
    family, device = metadata["family"], metadata["udid"]
    results, index, failed = [], out/"methods.json", False
    for number, selector in enumerate(selectors(lane, family), 1):
        plan, gate, *_ = SELECTORS[selector]
        method = selector.split("/")[1]
        current = out/f"{number:02d}-{method}"
        current.mkdir()
        bundle = str(current/"Run.xcresult")
        cmd = [sys.executable, "scripts/run-tests.py", "--invocation-timeout", str(LIMIT), "--",
               *native.args_for(plan, device), "-testLanguage", "en", "-testRegion", "US",
               "-parallel-testing-enabled", "NO", "-disable-concurrent-destination-testing",
               "-test-timeouts-enabled", "YES", "-maximum-test-execution-time-allowance", "600",
               "test-without-building", "-only-testing:PrintFarmerUITests/"+selector, "-resultBundlePath", bundle]
        (current/"source.json").write_text(json.dumps(dict(metadata, selector=selector, plan=plan, gate=gate,
                                                         command=cmd), indent=2))
        check_tree()
        utc_day(lane+" "+method+" before")
        ownership.destination("direct", lane+"-"+method+"-test")
        result = dict(selector=selector, plan=plan, gate=gate, status="incomplete")
        results.append(result)
        index.write_text(json.dumps(results, indent=2))
        started = time.monotonic()
        problems, code = [], None

        def attempt(stage, action):
            # Any failure is recorded as Type: message for this selector only; the next stage and selector still run.
            try:
                return action()
            except Exception as error:
                problems.append("%s: %s: %s" % (stage, type(error).__name__, error))
                return None
        with (current/"test.log").open("xb") as log:
            code = attempt("run", lambda: subprocess.run(cmd, cwd=mobile, stdout=log,
                                                         stderr=subprocess.STDOUT).returncode)
        result.update(exit=code, seconds=time.monotonic()-started)
        # One invocation, no retry. Receipts are kept whatever the outcome; reviewers classify them (OA-1, RN1).
        attempt("export", lambda: native.export_bundle(mobile, current, bundle))
        if (current/"exports"/"manifest.json").is_file():
            found = attempt("receipts", lambda: receipts(current, family, device, selector, lane, plan))
            if found:
                attachments, breaches, checks, integrity = found
                (current/"attachments.json").write_text(json.dumps(attachments, indent=2))
                result.update(attachments=os.path.relpath(current/"attachments.json", Path.cwd()),
                              condition5=breaches or "no Certificate Trust, Spool Inventory or Servers identifier",
                              checks=checks, integrity=integrity)
                problems += ["condition 5: "+", ".join(breaches)] if breaches else []
                problems += ["integrity: "+i for i in integrity]
        else:
            problems.append("receipts: no exported attachment manifest")
        if (current/"Run.events.jsonl").is_file():
            parsed = attempt("issues", lambda: issues(current))
            if parsed:
                result["issues"], unreadable = parsed
                problems += ["issues: "+b for b in unreadable]
        result["runner"] = runner(current, code)
        problems += ["runner: "+p for p in result["runner"]["problems"]]
        # Provenance is recorded as a field, never a gate on the inventory above.
        try:
            result["execution"] = execution(current, family, device, code, selector, plan)
        except Exception as error:
            result["executionRejected"] = "%s: %s" % (type(error).__name__, error)
            problems.append("execution: "+result["executionRejected"])
        if result.get("execution", {}).get("status") not in (None, "Success"):
            problems.append("test status "+result["execution"]["status"])
        result.update(problems=problems, status=status(problems))
        failed |= bool(problems)
        index.write_text(json.dumps(results, indent=2))
        check_tree()
    # Red when anything failed so negatives are visible; never retried, never treated as a pass.
    require(not failed, lane+": failed, negative, rejected or incomplete receipts recorded")


def status(problems):
    """DR-4166K-07: a clean negative (timing-consistent nonzero exit plus test status Failure only) is recorded."""
    if not problems:
        return "recorded"
    if any(p.startswith("condition 5") for p in problems):
        return "rejected: condition 5"
    exits = [p for p in problems if re.fullmatch(r"runner: runner exit -?\d+", p)]
    if len(exits) == 1 and sorted(problems) == sorted(exits+["test status Failure"]):
        return "recorded: test failure (unclassified)"
    return "rejected-or-incomplete"


def root_for(lane):
    return Path(os.environ["RUNNER_TEMP"])/("r10-"+lane)


def blob_records(lane, metadata):
    """Executed-blob record per leg device and lane (r8 L363-372, OA-1 companion pinning)."""
    tree = LANES[lane][1]
    rows = []
    for path, listing in ((SHOTS, "O-R1R4"), (SHIFT, "O-CP01")):
        _, base, blob, _, diff = OVERLAYS[listing]
        overlay = None if lane == "strict" else dict(listing=listing, oa1=DOCUMENTS["OA-1"], diffSha256=diff,
                                                     patch="4166-"+listing+".patch", reviewers="Hicks, Bishop, Design")
        rows.append(dict(lane=lane, laneType="strict" if lane == "strict" else "capture", leg=LANES[lane][0],
                         gates=sorted({SELECTORS[s][1] for s in selectors(lane, metadata["family"])}),
                         profile="migration 27.2", family=metadata["family"], model=metadata["model"],
                         udid=metadata["udid"], run=metadata["run"], attempt=metadata["runAttempt"],
                         job=metadata["job"], plans=plans(lane), selectors=selectors(lane, metadata["family"]),
                         sourceCommit=SOURCE, sourceTree=SOURCE_TREE, executedTree=tree, path=path,
                         expectedBase=base, overlay=overlay, executedBlob=git("rev-parse", tree+":"+path)))
    return rows


def run(lane, step):
    root = root_for(lane)
    work = "--work-tree="+str(root/"app")
    env = dict(os.environ, GIT_INDEX_FILE=str(root/"source.index"))
    tree = LANES[lane][1]
    if step == "prepare":
        (root/"app").mkdir(parents=True)
        require(build_tree(lane, env) == tree, "Wrong prepared tree")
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
    out = Path.cwd()/"evidence"/lane/step
    out.mkdir(parents=True)
    metadata = dict(lane=lane, leg=LANES[lane][0], parent=PARENT, source=SOURCE, sourceTree=SOURCE_TREE, tree=tree,
                    mobile=LANES[lane][2], jobListView=LANES[lane][3], documents=DOCUMENTS,
                    development=development_check(), patches=PATCHES, udid=device, family=family,
                    model=FAMILIES[family], day=DAY, kit=os.environ["GITHUB_SHA"], run=os.environ["GITHUB_RUN_ID"],
                    runAttempt=os.environ["GITHUB_RUN_ATTEMPT"], job=os.environ["GITHUB_JOB"],
                    runner=os.environ.get("RUNNER_NAME", ""), held=HELD, notClaimed=NOT_CLAIMED,
                    pushRule=PUSH_RULE, testOptions=TEST_OPTIONS_NOTE)
    metadata["executedBlobs"] = blob_records(lane, metadata)
    (out/"source.json").write_text(json.dumps(metadata, indent=2))
    mobile = root/"app"/"mobile"
    if step == "build":
        build_env = runpy.run_path("mobile/scripts/run-tests.py")["xcodebuild_environment"]()
        for plan in plans(lane):
            with (out/(plan+".log")).open("w") as log:
                ownership.destination("direct", lane+"-"+plan+"-build")
                subprocess.run(["xcodebuild", *native.args_for(plan, device), "build-for-testing"], cwd=mobile,
                               stdout=log, env=build_env, stderr=subprocess.STDOUT, timeout=1200, check=True)
        git(work, "diff-files", "--exit-code", env=env)
        (root/"compiled").write_text(tree)
        return
    require((root/"compiled").read_text() == tree and step == "observe", "Missing build or unknown step")
    ownership.destination("direct", lane+"-appearance-test")
    appearance = ownership.record(lane+"-appearance.txt", (*ownership.SIM, "ui", device, "appearance"), 20)
    require(re.fullmatch(rb"(?:current appearance:\s*)?light", appearance.strip().lower()), "Expected light simulator")
    collect(lane, mobile, out, metadata, check_tree)


def manifest(root, lane):
    """Run record plus SHA-256 of every retained file; originals are re-hashed, never edited."""
    methods, attachments = {}, []
    for path in sorted(root.glob("*/*/methods.json")):
        methods[str(path.parent.relative_to(root))] = json.loads(path.read_bytes())
    for path in sorted(root.glob("*/*/[0-9][0-9]-*/attachments.json")):
        # Partial and negative invocations write attachments.json too, so they are counted here.
        for item in json.loads(path.read_bytes()):
            require(item["sha256"] is None or hashlib.sha256(Path(item["file"]).read_bytes()).hexdigest()
                    == item["sha256"], "Edited "+item["file"])
            attachments.append(item)
    sources = sorted(root.glob("*/observe/source.json")) or sorted(root.glob("*/build/source.json"))
    source = json.loads(sources[0].read_bytes()) if sources else {}
    record = dict(lane=lane, documents=DOCUMENTS, source=SOURCE, sourceTree=SOURCE_TREE, parent=PARENT,
                  development=source.get("development"), executedBlobs=source.get("executedBlobs"),
                  run=os.environ.get("GITHUB_RUN_ID"), job=os.environ.get("GITHUB_JOB"),
                  kit=os.environ.get("GITHUB_SHA"), family=os.environ.get("IOS_SIMULATOR_DEVICE_FAMILY"),
                  methods=methods, attachmentCount=len(attachments), held=HELD, notClaimed=NOT_CLAIMED,
                  pushRule=PUSH_RULE, testOptions=TEST_OPTIONS_NOTE, checksNote=CHECKS_NOTE,
                  constantsSource=CONSTANTS_SOURCE,
                  ids="Job and artifact IDs are added after the run from the Actions API.")
    (root/"run-record.json").write_text(json.dumps(record, indent=2))
    lines = [hashlib.sha256(p.read_bytes()).hexdigest()+"  "+str(p.relative_to(root))
             for p in sorted(root.rglob("*")) if p.is_file() and not p.is_symlink() and p.name != "SHA256SUMS"]
    (root/"SHA256SUMS").write_text("\n".join(lines)+"\n")


if __name__ == "__main__":
    command, *rest = sys.argv[1:]
    lane = os.environ["KIT_LANE"]
    require(lane in LANES, "Unknown lane")
    require(os.environ["GITHUB_REPOSITORY"] == "OlyForge3D/PrintFarmer"
            and os.environ["GITHUB_REF"] == REFS[os.environ["IOS_SIMULATOR_DEVICE_FAMILY"]]
            and os.environ["GITHUB_EVENT_NAME"] == "push" and os.environ["GITHUB_RUN_ATTEMPT"] == "1", "Wrong event")
    if command == "admit":
        event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_bytes(), object_pairs_hook=ownership.unique)
        admit(event, os.environ["GITHUB_SHA"], os.environ["GITHUB_RUN_ATTEMPT"])
        run(lane, "prepare")
        for other in ORDER:
            if other != lane:
                with __import__("tempfile").TemporaryDirectory() as scratch:
                    require(build_tree(other, dict(os.environ, GIT_INDEX_FILE=scratch+"/index"))
                            == LANES[other][1], "Wrong pinned tree "+other)
        pair_check()
        with open(os.environ["GITHUB_ENV"], "a") as stream:
            print("R10_ADMITTED="+os.environ["GITHUB_SHA"], file=stream)
    elif command == "manifest":
        manifest(Path.cwd()/"evidence", lane)
    elif os.environ.get("R10_ADMITTED") != os.environ["GITHUB_SHA"]:
        raise ValueError("Admission closed")
    elif command in ownership.STEPS:
        if command == "boot":
            utc_day("before status bar override")
        ownership.STEPS[command]("direct")
    else:
        require(command in ("build", "observe") and not rest, "Unknown step")
        run(lane, command)
