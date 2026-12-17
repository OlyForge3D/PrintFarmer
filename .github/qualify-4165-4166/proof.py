"""Focused native candidate check; never a full catalog or integration verdict."""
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
import ownership

KIT = Path(__file__).resolve().parent
BASE = "5ce873440f92d098e78d3ccc4058dc086dc98ca7"
PR = "e3c650d69e33ae844c81302c034d8482ac98ebf2"
DEV = "ad33ba6e45b810092a0c0b1512a57c295fb3347c"
MOUNTED = "00612602f7c87c62dbb28211c2d2d2189d15f775"
HELD = [MOUNTED+":.github/qualify-4162/"+name for name in ("readiness.patch","relaunch.patch")]
X = "bb69e1ee0b0dfb0d23fa82dd64bf290563d062ed"
X_TREE = "9d6f6b776d8a4002aac949cf03cce2d18920c836"
PATCHES = {
    "inventory.patch": "9858f3e424651ad40a92cf30da09abde3d80ed54b7511a9977b6a0b593a4dbae",
    "inventory-tests.patch": "8861a7fe7e5df60d916a6e4518b3ec867ed8d0793d74c3edbb3215f79a4869fa",
    "history-b1.patch": "51ea99a8c0a51aba63e744a3bf74f0a012f2c998c1fecebea94ab9ca9215577d",
    "history-tests.patch": "599756273e7922e391f5de683cbb124469c127bdb95fb14a246dc636e25b1069",
}
CANDIDATE = "ab0666684310d6b4e90cb7a5aa7e58580ea78fac"
REF = "refs/heads/jpapiez-squad-4165-4166-direct"
FAMILIES = {"iPhone":"iPhone 15", "iPad":"iPad Pro 13-inch (M5)"}
MODELS = {"iPhone":"iPhone15,4", "iPad":"iPad17,4"}
# Full-screen pixel extents from the standard 27.2 originals, not points times nominal scale.
SCREENS = {"iPhone":(1178,2556), "iPad":(2064,2752)}
# Window points and raw AX5 frames in the 49995730872 History origin receipts.
WINDOWS = {"iPhone":(393,852), "iPad":(1032,1376)}
AX5 = {"iPhone":(120.66666666666663,63.333333333333314), "iPad":(120.5,63.5)}
PLANS = {"catalog": "CatalogVisualAccessibility", "regular": "PrintFarmer"}
LIMIT = {plan:1440 for plan in PLANS}
CAPTURE = "CatalogVisualAccessibilityUITests/testCaptureHistoryAndJobDetail"
HISTORY = "CatalogVisualAccessibilityUITests/testJobHistoryDoneFrameDismissesFromEachCorner"
MATERIAL = "PrinterListUITests/testInventoryMoreMaterialKeepsIdentifierAcrossSelection"
EXTRA = "PrinterListUITests/testInventoryMoreChoicesKeepIdentifiersAtExtraLargeText"
LARGEST = "PrinterListUITests/testInventoryMoreChoicesReachableAtLargestText"
TESTS = {
    "catalog": (
        CAPTURE,
        "CatalogVisualAccessibilityUITests/testJobHistoryNavigationAndReopening",
        "CatalogVisualAccessibilityUITests/testJobHistoryDoneScalesAtAccessibilitySize",
        "CatalogVisualAccessibilityUITests/testNFCWritePreviewAtLargestText",
        HISTORY,
    ),
    "regular": (
        "RootTitleAlignmentLargeTypeUITests/testFilamentFilterChipsScrollOnOneLineAtLargeType",
        MATERIAL, EXTRA, LARGEST,
    ),
}
SIZES = tuple("UICTContentSizeCategory"+s for s in ("L","XXXL","AccessibilityXXXL"))
TAPS = {"centre":(0.5,0.5), "top-leading":(0.1,0.1), "top-trailing":(0.9,0.1),
        "bottom-leading":(0.1,0.9), "bottom-trailing":(0.9,0.9)}
IMAGES = {
    "catalog": {"4166-history-done-"+size: HISTORY for size in SIZES},
    "regular": {
        **{"4165-more-default-"+stage: MATERIAL for stage in ("open", "selected")},
        **{f"4165-more-{size}-{stage}": owner
           for size,owner in (("extra-large", EXTRA), ("largest", LARGEST))
           for stage in ("open", "last-choice", "filtered", "selected")},
        **{"4165-chips-"+size: owner
           for size,owner in (("default", MATERIAL), ("extra-large", EXTRA), ("largest", LARGEST))},
        **{"4165-chip-default-"+stage: MATERIAL for stage in ("selected","deselected")},
    },
}
RECORDS = {
    "catalog": {"4166-history-done-activations-"+size: HISTORY for size in SIZES},
    "regular": {"4165-more-extra-large-dismissal": EXTRA, "4165-more-largest-dismissal": LARGEST},
}


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def git(*args, env=None):
    return subprocess.check_output(["git", *args], env=env, text=True).strip()


def admit(event, sha, attempt):
    require(event["ref"] == REF and event["created"] is True
            and event["before"] == "0"*40 and event["after"] == sha and attempt == "1", "Not a fresh creation")
    require(git("rev-parse",sha+":.github/qualify-4165-4166/ownership.py")=="61e5f22b4bdd720a6e3ce0cffc9cc56aa5983b1b",
            "Unexpected ownership logic")
    require(git("rev-list","--parents","-1","HEAD") == sha+" "+PR, "Unexpected parent")
    files = [".github/qualify-4165-4166/"+s for s in ("proof.py", "ownership.py", *PATCHES)] + [".github/workflows/ios-4165-4166-direct.yml"]
    require(sorted(git("diff","--name-status",PR,sha).splitlines())==sorted("A\t"+f for f in files)
            and not git("status","--porcelain"), "Unexpected branch content")
    for obj in (BASE+"^{commit}", DEV+"^{commit}", MOUNTED+"^{commit}", *HELD):
        git("cat-file", "-e", obj)


def baseline(root):
    env = dict(os.environ, GIT_INDEX_FILE=str(root/"source.index"))
    git("read-tree",PR,env=env)
    git("read-tree","-i","-m",BASE,PR,DEV,env=env)
    # Only take the two held patches from the immutable public source, never executable code.
    for obj in HELD:
        source = subprocess.check_output(["git","show",obj])
        subprocess.run(["git","apply","--cached","--whitespace=error","-"],input=source,env=env,check=True)
    require(git("write-tree",env=env) == X_TREE, "Integrated base changed")
    return env


def prepare(root):
    env = baseline(root)
    require(PATCHES and CANDIDATE, "Missing product/test inputs")
    for name, digest in PATCHES.items():
        require(hashlib.sha256((KIT/name).read_bytes()).hexdigest()==digest, "Changed " + name)
        git("apply","--cached","--whitespace=error",str(KIT/name),env=env)
    require(git("write-tree",env=env)==CANDIDATE,"Wrong product/test input")
    for suffix in ("scripts/run-tests.py","scripts/report-ui-coverage.py","ui-coverage/catalog.json",
                   "PrintFarmer.xctestplan","CatalogVisualAccessibility.xctestplan"):
        path=":mobile/"+suffix
        require(git("rev-parse",CANDIDATE+path)==git("rev-parse",X_TREE+path)==git("rev-parse",PR+path),
                "Changed evidence contract "+suffix)
    return env


def verify_native(leg, out, family, device, code):
    def read(file):
        return json.loads((out/file).read_bytes())
    summary, timing, tests = read("summary.json"), read("Run.timing.json"), read("tests.json")
    target, = summary["devicesAndConfigurations"]
    dest = target["device"]
    plan = PLANS[leg]
    config, = json.loads(Path(f"mobile/{plan}.xctestplan").read_bytes())["configurations"]
    require(target["testPlanConfiguration"]["configurationName"] == config["name"]
            and summary["environmentDescription"].startswith(plan + " · Built with macOS 27.")
            and tests["devices"] == [dest], "Wrong test plan or destination")
    require(dest["deviceId"]==device and dest["modelName"]==FAMILIES[family] and dest["osBuildNumber"]=="24B8117"
            and dest["osVersion"]=="27.2" and dest["platform"]=="iOS Simulator", "Wrong simulator")
    events = runpy.run_path("mobile/scripts/run-tests.py")["TestEvents"]()
    with (out/"Run.events.jsonl").open() as stream:
        events.read(stream,0)
    expected = sorted(k+"()" for k in TESTS[leg])
    attempt, = timing["attempt_results"]
    require(code == timing["exit_code"] == attempt["exit_code"] == attempt["xcodebuild_exit_code"] == 0
            and timing["xcodebuild_exit_codes"] == [0] and attempt["attempt"] == timing["max_attempts_per_test"] == 1
            and not events.partial_line and not events.active and not events.unclassified_issues and not events.failure_issues
            and events.invocation_started == events.invocation_finished
            == events.action_started == events.action_finished == 1 and attempt["tests"]==events.tests
            and sorted((t["identifier"],t["status"]) for t in events.tests)==[(n,"Success") for n in expected]
            and timing["tests"]==[dict(t,attempt=1) for t in events.tests]
            and timing["attempts_by_test"]=={t["identifier"]:[t] for t in timing["tests"]}
            and attempt["stream_error"] is timing["stream_error"] is attempt["termination_reason"] is timing["termination_reason"] is None
            and attempt["invocation_budget_seconds"]==timing["invocation_budget_seconds"]==LIMIT[leg]
            and attempt["finalization_budget_seconds"]==timing["finalization_budget_seconds"]==120
            and attempt["flush_seconds_included"]==timing["flush_seconds_included"]==10
            and all(not timing[k] for k in ("flaky_tests","failed_tests","repetition_errors","retry_selectors"))
            and "Restarting after" not in (out/"test.log").read_text(errors="replace"), "Failed, repeated, or incomplete execution")
    def cases(node):
        if isinstance(node,dict):
            if node.get("nodeType")=="Test Case":
                yield node["nodeIdentifier"],node["result"]
            for child in node.values():
                yield from cases(child)
        if isinstance(node,list):
            for child in node:
                yield from cases(child)
    require(summary["result"]=="Passed" and summary["totalTestCount"]==summary["passedTests"]==len(expected)
            and summary["skippedTests"]==summary["failedTests"]==summary["expectedFailures"]==0
            and sorted(cases(tests))==[(n,"Passed") for n in expected], "Incomplete results")


def portrait_png(path, family):
    data = path.read_bytes()
    require(data[:16] == b"\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR" and len(data) >= 45,
            "Missing PNG header")
    width, height, depth, color, compression, filtering, interlace = struct.unpack(">IIBBBBB", data[16:29])
    require((width,height)==SCREENS[family], "Unexpected screenshot dimensions")
    require(depth == 8 and color in (2,6) and compression == filtering == interlace == 0,
            "Unsupported screenshot encoding")
    pos, payload = 8, bytearray()
    while pos < len(data):
        size = int.from_bytes(data[pos:pos+4], "big")
        end = pos + 8 + size
        kind = data[pos+4:pos+8]
        require(end+4 <= len(data) and zlib.crc32(data[pos+4:end]) == int.from_bytes(data[end:end+4], "big"),
                "Incomplete screenshot")
        require(kind != b"IHDR" or pos == 8, "Repeated header")
        if kind == b"IDAT":
            payload.extend(data[pos+8:end])
        if kind == b"IEND":
            require(size == 0 and end+4 == len(data) and payload, "Malformed final chunk")
            stride = width*(3 if color==2 else 4)+1
            decoder = zlib.decompressobj()
            try:
                pixels = decoder.decompress(payload, stride*height+1)
            except zlib.error as error:
                raise ValueError("Invalid PNG data") from error
            require(decoder.eof and not decoder.unused_data and len(pixels)==stride*height
                    and max(pixels[::stride])<=4, "Invalid PNG scanlines")
            return width, height
        pos = end + 4
    raise ValueError("Missing PNG end")


def numbers(text, count):
    parts = text.split(",")
    require(len(parts)==count and all(re.fullmatch(r" ?-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?", p)
                                     for p in parts), "Malformed coordinate")
    values = tuple(map(float,parts))
    require(all(map(math.isfinite,values)), "Nonfinite coordinate")
    return values


def geometry(text, count):
    require(text.startswith("(") and text.endswith(")"), "Malformed geometry")
    return numbers(text[1:-1],count)


def point_matches(actual, expected):
    # CGRect.midX/Y and min + width/height * 0.5 can differ by one binary step.
    # This comparison never applies to the reported frame or size floors.
    return all(abs(a-b)<=math.ulp(b) for a,b in zip(actual,expected,strict=True))


def verify_activations(records, family):
    width,height = WINDOWS[family]
    frames = {}
    for size in SIZES:
        text = records["4166-history-done-activations-"+size]
        header,*rows = text.splitlines()
        require(header=="size\tpoint\tnormalized\tframe\tscreenPoint" and len(rows)==len(TAPS),
                "Missing History activation")
        for row,(name,offset) in zip(rows,TAPS.items(),strict=True):
            category,point,normalized,frame,screen = row.split("\t")
            require((category,point)==(size,name) and numbers(normalized,2)==offset, "Wrong History point")
            x,y,w,h = rect = geometry(frame,4)
            require(w>=44 and h>=44 and x>=0 and y>=0 and x+w<=width and y+h<=height,
                    "Undersized or offscreen Done")
            if size==SIZES[-1]:
                min_w,min_h = AX5[family]
                require(w>=min_w and h>=min_h and h>frames[SIZES[0]][3]+10,
                        f"{family} AX5 Done shrank or failed scaling at {point}: {frame}")
            require(frames.setdefault(size,rect)==rect, "Changed Done frame on reopening")
            dx,dy = offset
            require(point_matches(geometry(screen,2),(x+dx*w,y+dy*h)), "History point differs from settled frame")
    return frames


def verify_dismissal(text, family):
    match = re.fullmatch(r"point (\([^\n]+\))\navoided \[(.+)\]",text)
    require(match, "Missing protected dismissal")
    point = geometry(match[1],2)
    frames = [geometry(item,4) for item in re.split(r"(?<=\)), *(?=\()",match[2])]
    # XCTest emits existing rows only, then More and the filter strip. These are
    # anonymous frames, not evidence of individual identifiers or a VoiceOver action.
    require(3<=len(frames)<=7 and all(w>0 and h>0 for _,_,w,h in frames), "Incomplete dismissal frames")
    width,height = WINDOWS[family]
    for dx,dy in ((0.02,0.5),(0.98,0.5),(0.02,0.3),(0.98,0.3)):
        px,py = dx*width,dy*height
        if not any(x-8<=px<x+w+8 and y-8<=py<y+h+8 for x,y,w,h in frames):
            require((px,py)==point, "Not the first guarded outside point")
            return point
    raise ValueError("No safe dismissal point")


def verify_images(leg, out, device, family):
    directory = out/"exports"
    config, = json.loads(Path(f"mobile/{PLANS[leg]}.xctestplan").read_bytes())["configurations"]
    expected = IMAGES[leg] | RECORDS[leg]
    found, files, records = {}, set(), {}
    for group in json.loads((directory/"manifest.json").read_bytes(),object_pairs_hook=ownership.unique):
        for item in group["attachments"]:
            title = item["suggestedHumanReadableName"]
            if title.startswith(("catalog-","4165-","4166-")):
                raw = item["exportedFileName"]
                path = directory/raw
                require(Path(raw).name == raw and "\\" not in raw and not path.is_symlink()
                        and path.is_file() and path.resolve() not in files, "Invalid or repeated screenshot file")
                files.add(path.resolve())
                require(item["isAssociatedWithFailure"] is False, "Failed capture "+title)
            if not title.startswith(("4165-", "4166-")):
                require(leg=="catalog" or not title.startswith("catalog-"), "Unexpected catalog capture")
                continue
            name = re.sub(r"(?:_\d+_"+ownership.UUID.pattern+r")?(?:\.(?:txt|png))?\Z", "", title)
            require(name in expected and name not in found and group["testIdentifier"] == expected[name]+"()"
                    and item["deviceId"] == device and item["configurationName"] == config["name"]
                    and item["isAssociatedWithFailure"] is False, "Invalid direct capture "+title)
            if name in RECORDS[leg]:
                require(not title.endswith(".png"), "Wrong text receipt type")
                records[name] = path.read_text(encoding="utf-8")
            else:
                require(not title.endswith(".txt"), "Wrong screenshot type")
                portrait_png(path,family)
            found[name] = hashlib.sha256(path.read_bytes()).hexdigest()
    require(found.keys() == expected.keys(), "Missing direct evidence")
    # The open and last-choice screens may be identical when the full menu fits.
    if leg == "regular":
        for size in ("default", "extra-large", "largest"):
            prefix = "4165-more-"+size+"-"
            require(found[prefix+"open"] != found[prefix+"selected"], "No visible selection difference")
        require(found["4165-chip-default-selected"]!=found["4165-chip-default-deselected"], "No PLA change")
        for text in records.values():
            verify_dismissal(text,family)
    else:
        require(len({found[key] for key in IMAGES[leg]})==len(IMAGES[leg]), "Repeated size capture")
        verify_activations(records,family)
    # Keep each digest tied to the executed combined tree, not just the product
    # blob shared with other candidates. Width class is not an attachment field.
    return {name:dict(sha256=digest, tree=CANDIDATE, deviceId=device, owner=expected[name],
                      model=FAMILIES[family], runtime="27.2", runtimeBuild="24B8117",
                      requestedSize=name.split("-")[-1] if leg=="catalog" else
                      {MATERIAL:"launch default", EXTRA:SIZES[1], LARGEST:SIZES[2]}[expected[name]])
            for name,digest in found.items()}


def verify_history(out, device, family, head):
    directory = out/"exports"
    contract = runpy.run_path("mobile/scripts/report-ui-coverage.py")
    files = contract["exported_attachments"](directory)
    required = ("17-job-history","18-job-detail")
    require(set(files)=={f"catalog.{key}.{ext}" for key in required for ext in ("png","json")},
            "Missing or unexpected catalog pair")
    owners = []
    for group in json.loads((directory/"manifest.json").read_bytes()):
        for item in group["attachments"]:
            if item["suggestedHumanReadableName"].startswith("catalog-"):
                require(item["deviceId"]==device and item["configurationName"]=="Native candidates"
                        and group["testIdentifier"]==CAPTURE+"()",
                        "Unexpected catalog owner")
                owners.append(item["exportedFileName"])
    require(len(set(owners))==len(owners)==4 and set(owners)=={f.name for f in files.values()},
            "Duplicate, failed or unsettled catalog capture")
    catalog = json.loads(Path("mobile/ui-coverage/catalog.json").read_bytes())
    results = contract["report"](catalog, files, family, head)["scenarioResults"]
    frames = set()
    for key in required:
        frames.add(portrait_png(files["catalog."+key+".png"],family))
        require(results[key]["status"]=="captured-audit-passed", "Missing or failed audit: " + key)
        require(results[key]["device"]==MODELS[family], "Unexpected catalog model: " + key)
    require(len(frames)==1 and len({results[key]["sha256"] for key in required})==2,
            "History and job detail require different images of the same screen size")


def args_for(plan,device):
    return ["-project","PrintFarmer.xcodeproj","-scheme","PrintFarmer","-testPlan",plan,
            "-configuration","Debug","-destination","platform=iOS Simulator,id="+device,
            "-derivedDataPath","build","-clonedSourcePackagesDirPath","build/SourcePackages",
            "-sdk","iphonesimulator27.2"]


def run(leg):
    root = Path(os.environ["RUNNER_TEMP"])/"direct"
    work = "--work-tree="+str(root/"app")
    if leg=="prepare":
        (root/"app").mkdir(parents=True)
        env=prepare(root)
        git(work,"checkout-index","--all","--index",env=env)
        git(work,"diff-files","--exit-code",env=env)
        return
    family = os.environ["SIMULATOR_FAMILY"]
    device = os.environ["SIMULATOR_UDID"]
    require(family in FAMILIES and device == Path("evidence/created.txt").read_text().strip(), "Device changed")
    env = dict(os.environ,GIT_INDEX_FILE=str(root/"source.index"))
    require(git("write-tree",env=env)==CANDIDATE,"Unexpected source tree")
    git(work,"diff-files","--exit-code",env=env)
    out = Path.cwd()/"evidence"/leg
    out.mkdir()
    metadata = dict(source=X,tree=CANDIDATE,leg=leg,patches=PATCHES,plans=PLANS,tests=TESTS,udid=device,family=family,
                    head=os.environ["GITHUB_SHA"],run=os.environ["GITHUB_RUN_ID"])
    (out/"source.json").write_text(json.dumps(metadata,indent=2))
    mobile = root/"app"/"mobile"
    if leg=="build":
        deadline = time.monotonic()+1200
        for plan in PLANS.values():
            with (out/(plan+".log")).open("w") as log:
                ownership.destination("direct", plan+"-build")
                subprocess.run(["xcodebuild",*args_for(plan,device),"build-for-testing"],cwd=mobile,stdout=log,
                               env=runpy.run_path("mobile/scripts/run-tests.py")["xcodebuild_environment"](),
                               stderr=subprocess.STDOUT,timeout=deadline-time.monotonic(),check=True)
        git(work,"diff-files","--exit-code",env=env)
        (root/"compiled").write_text(CANDIDATE)
        return
    require((root/"compiled").read_text()==CANDIDATE, "Missing shared build")
    args = args_for(PLANS[leg],device)
    bundle = str(out/"Run.xcresult")
    with (out/"test.log").open("w") as log:
        ownership.destination("direct", leg+"-test")
        code = subprocess.run([sys.executable,"scripts/run-tests.py","--invocation-timeout",str(LIMIT[leg]),"--",
            *args,"-testLanguage","en","-testRegion","US","-parallel-testing-enabled","NO",
            "-disable-concurrent-destination-testing","-test-timeouts-enabled","YES","-maximum-test-execution-time-allowance","600",
            "test-without-building",*["-only-testing:PrintFarmerUITests/"+s for s in TESTS[leg]],"-resultBundlePath",bundle],
            cwd=mobile,stdout=log,stderr=subprocess.STDOUT).returncode
    (out/"exit.txt").write_text(str(code))
    for report in ("summary","tests"):
        with (out/(report+".json")).open("w") as log:
            subprocess.run(["xcrun","xcresulttool","get","test-results",report,"--path",bundle],
                           cwd=mobile,stdout=log,check=True,timeout=60)
    subprocess.run(["xcrun","xcresulttool","export","attachments","--path",bundle,"--output-path",str(out/"exports")],
                   cwd=mobile,check=True,timeout=180)
    git(work,"diff-files","--exit-code",env=env)
    verify_native(leg,out,family,device,code)
    images = verify_images(leg,out,device,family)
    if leg=="catalog":
        verify_history(out,device,family,metadata["head"])
    (out/"focused-images.json").write_text(json.dumps(images, indent=2))
    print(leg,"focused native evidence only",CANDIDATE)


if __name__=="__main__":
    command, = sys.argv[1:]
    require(os.environ["GITHUB_REPOSITORY"] == "OlyForge3D/PrintFarmer"
            and os.environ["GITHUB_REF"] == REF and os.environ["GITHUB_EVENT_NAME"] == "push"
            and os.environ["GITHUB_RUN_ATTEMPT"] == "1", "Wrong event")
    if command=="admit":
        admit(json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_bytes()),os.environ["GITHUB_SHA"],os.environ["GITHUB_RUN_ATTEMPT"])
        run("prepare")
        with open(os.environ["GITHUB_ENV"], "a") as stream:
            print("DIRECT_ADMITTED="+os.environ["GITHUB_SHA"],file=stream)
    elif os.environ.get("DIRECT_ADMITTED")!=os.environ["GITHUB_SHA"]:
        raise ValueError("Admission closed")
    elif command in ownership.STEPS:
        ownership.STEPS[command]("direct")
    else:
        require(command in (*PLANS,"build"),"Unknown step")
        run(command)
