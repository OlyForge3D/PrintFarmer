"""Temporary, first-attempt-only diagnostic. Never invokes the catalog or changes its tests."""
import hashlib
import json
import os
from pathlib import Path
import runpy
import subprocess
import sys

from observations import DIRECTIONS, history, material, node, require

KIT = Path(__file__).resolve().parent
BASE = "5ce873440f92d098e78d3ccc4058dc086dc98ca7"
PR = "e3c650d69e33ae844c81302c034d8482ac98ebf2"
DEV = "ad33ba6e45b810092a0c0b1512a57c295fb3347c"
MOUNTED = "00612602f7c87c62dbb28211c2d2d2189d15f775"
HELD = [MOUNTED+":.github/qualify-4162/"+name for name in ("readiness.patch","relaunch.patch")]
X = "bb69e1ee0b0dfb0d23fa82dd64bf290563d062ed"
X_TREE = "9d6f6b776d8a4002aac949cf03cce2d18920c836"
REAL = "4141372329e5683da66d8f9ebc0d5af177bb8d3d"
HISTORY = "f5d91367a2cd4176fe20242c8c7b5d23b9e8255c"
VARIANTS = "c1d65dbe46228db479c9a1c6219ae3dc31e632af"
FAMILIES = {"iPhone":"iPhone 15", "iPad":"iPad Pro 13-inch (M5)"}
METHOD = "CatalogVisualAccessibilityUITests/testProbe"
SIZES = {"Large": "L", "XXXL": "XXXL", "AX5": "AccessibilityXXXL"}
LIMIT = {"real": 1440, "variants": 1440, "history": 2700}


def git(*args, env=None):
    return subprocess.check_output(["git", *args], env=env, text=True).strip()


def admit(event, sha, attempt):
    require(event["ref"] == "refs/heads/jpapiez-squad-4087-catalog-controls" and event["created"] is True
            and event["before"] == "0"*40 and event["after"] == sha and attempt == "1", "Not a fresh creation")
    require(git("rev-list","--parents","-1","HEAD") == sha+" "+PR, "Unexpected parent")
    files = [".github/qualify-4087/"+s for s in ("catalog-tests.patch","menu-control.patch","history-signal.patch",
                                                "observations.py","probe.py")] + [".github/workflows/ios-4087-catalog-controls.yml"]
    require(sorted(git("diff","--name-status",PR,sha).splitlines())==sorted("A\t"+f for f in files)
            and not git("status","--porcelain"), "Unexpected branch content")
    for obj in (BASE+"^{commit}", DEV+"^{commit}", *HELD):
        git("cat-file", "-e", obj)


def prepare(root, tree):
    env = dict(os.environ, GIT_INDEX_FILE=str(root/"source.index"))
    git("read-tree",PR,env=env)
    git("read-tree","-i","-m",BASE,PR,DEV,env=env)
    # Only take the two held patches from the immutable public source, never executable code.
    for obj in HELD:
        source = subprocess.check_output(["git","show",obj])
        subprocess.run(["git","apply","--cached","--whitespace=error","-"],input=source,env=env,check=True)
    require(git("write-tree",env=env) == X_TREE, "Integrated base changed")
    runner = ":mobile/scripts/run-tests.py"
    require(git("rev-parse", X_TREE+runner) == git("rev-parse", PR+runner), "Different native event parser")
    patches = ["catalog-tests.patch"]
    if tree != REAL:
        patches.append("history-signal.patch")
    if tree == VARIANTS:
        patches.append("menu-control.patch")
    for name in patches:
        git("apply","--cached","--whitespace=error",str(KIT/name),env=env)
    require(git("write-tree",env=env) == tree, "Wrong experimental input")
    return env, {p:hashlib.sha256((KIT/p).read_bytes()).hexdigest() for p in patches}


def inventory(leg):
    if leg == "history":
        return {METHOD+"History"+s+d.title():["history-"+s.lower()+"-"+d]
                for s in ("Large","AX5") for d in DIRECTIONS}
    if leg == "real":
        return {METHOD+"RealPETG"+s:["real-"+v] for s,v in SIZES.items()}
    return {METHOD+method+s:[f"probe-{v}-{state}-{n}" for n in ["profile", *range(count)]]
            for s,v in SIZES.items() for method,state,count in (("Variants","default",7),("Selected","selected",1))}


def verify_native(leg, out, family, device, code):
    def read(file):
        return json.loads((out/file).read_bytes())
    summary, timing = read("summary.json"), read("Run.timing.json")
    target, = summary["devicesAndConfigurations"]
    dest = target["device"]
    require(dest["deviceId"]==device and dest["modelName"]==FAMILIES[family] and dest["osBuildNumber"]=="24B8117"
            and dest["osVersion"]=="27.2" and dest["platform"]=="iOS Simulator", "Wrong simulator")
    events = runpy.run_path("mobile/scripts/run-tests.py")["TestEvents"]()
    with (out/"Run.events.jsonl").open() as stream:
        events.read(stream,0)
    expected = sorted(k+"()" for k in inventory(leg))
    attempt, = timing["attempt_results"]
    require(code == timing["exit_code"] == attempt["exit_code"] == attempt["xcodebuild_exit_code"] == 0
            and timing["xcodebuild_exit_codes"] == [0] and attempt["attempt"] == timing["max_attempts_per_test"] == 1
            and not events.partial_line and not events.active and events.invocation_started == events.invocation_finished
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
            and sorted(cases(read("tests.json")))==[(n,"Passed") for n in expected], "Incomplete results")


def observations(leg,out,device):
    records, owners, seen, images = {}, {}, set(), {}
    directory = (out/"exports").resolve()
    for group in json.loads((directory/"manifest.json").read_bytes()):
        for a in group["attachments"]:
            name = a["suggestedHumanReadableName"]
            if not name.startswith(("history-","probe-","real-")):
                continue
            file = (directory/a["exportedFileName"]).resolve()
            require(file.parent==directory and file not in seen and a["deviceId"]==device,
                    "Foreign or duplicate attachment")
            seen.add(file)
            data = file.read_bytes()
            key = name.split("_",1)[0]
            owner = group["testIdentifier"]
            if data.startswith((b"\x89PNG\r\n\x1a\n",b"\xff\xd8\xff")) or data[4:12] in (b"ftypheic",b"ftypheix",b"ftypmif1"):
                require(key not in images and len(data)>1024, "Invalid screenshot")
                images[key] = owner
                continue
            row = json.loads(data)
            require(row["key"]==key and key not in records,"Record identity or duplication")
            records[key], owners[key] = row,owner
    expected, screens = {}, {}
    results = {}
    def save():
        (out/"observations.json").write_text(json.dumps(dict(owners=owners,screens=images,results=results),indent=2))
    save()
    for selector,keys in inventory(leg).items():
        if leg=="real":
            base, = keys
            chip = base=="real-L"
            keys = ([base+"-chip-"+n for n in ("before","applied")] if chip else
                    [base+"-menu-"+n for n in ("before","unselected","applied","selected")])
        for key in keys:
            expected[key] = selector+"()"
            if key.endswith("-left"):
                screens[key+"-origin"] = selector+"()"
            if key.endswith(("-0","-unselected","-selected")):
                screens[key] = selector+"()"
    unresolved = []
    if leg=="history":
        for size in ("large","ax5"):
            try:
                result = history(records,size)
                results[size] = result
                if not result["matchingIdentityAndGeometry"] or any(
                        result[a]["measured"]!="at least 44" for a in ("width","height")):
                    unresolved.append(size)
            except (ValueError,KeyError,TypeError,IndexError) as e:
                results[size] = {"inconclusive":str(e)}
                unresolved.append(size)
    else:
        for key,row in records.items():
            if key.endswith("-profile"):
                results[key]=row["size"]
                _, size, state, _ = key.split("-")
                if len(row["size"])!=1 or row["size"][0].get("label")!=f"compact {size} {state}":
                    unresolved.append(key)
                continue
            result = material(row)
            results[key]=result
            if key.endswith("-menu-applied"):
                if len(row["more"])!=1 or row["more"][0].get("value")!="A material filter is active":
                    unresolved.append(key)
            # A closed More menu cannot expose its nested PETG item.
            if key.endswith(("-menu-before","-menu-applied")):
                if row["chips"] or row["byLabel"] or row["byID"]:
                    unresolved.append(key)
                continue
            if "-chip-" in key:
                if len(row["chips"])!=1 or not row["byID"] or node(row["chips"][0])!=node(row["byID"][0]):
                    unresolved.append(key)
            elif len(row["control"])!=1 or row["control"][0].get("id")!="inventory.filter.no-nfc" or row["chips"]:
                unresolved.append(key)
            if result["observation"]!="matching button identity and geometry":
                unresolved.append(key)
    save()
    require(owners==expected and images==screens and not unresolved,
            f"Unresolved measurements {unresolved}, missing or foreign attachments; inspect original evidence")


def run(leg):
    family = os.environ["SIMULATOR_FAMILY"]
    device = os.environ["SIMULATOR_UDID"]
    require(family in FAMILIES and (family=="iPhone" or leg=="history"),"Unplanned leg")
    tree = REAL if leg=="real" else HISTORY if family=="iPad" else VARIANTS
    root = Path(os.environ["RUNNER_TEMP"])/tree
    source = root/"app"
    out = Path.cwd()/"evidence"/leg
    out.mkdir()
    root.mkdir(exist_ok=True)
    work = "--work-tree="+str(source)
    build = leg!="variants"
    if build:
        source.mkdir()
        env, hashes = prepare(root,tree)
        git(work,"checkout-index","--all","--index",env=env)
    else:
        env = dict(os.environ,GIT_INDEX_FILE=str(root/"source.index"))
        hashes = json.loads((out.parent/"history"/"source.json").read_bytes())["patches"]
        require((root/"compiled").read_text()==tree, "Missing shared build")
    require(git("write-tree",env=env)==tree,"Unexpected source tree")
    git(work,"diff-files","--exit-code",env=env)
    args = ["-project","PrintFarmer.xcodeproj","-scheme","PrintFarmer","-testPlan","CatalogVisualAccessibility",
            "-configuration","Debug","-destination","platform=iOS Simulator,id="+device,
            "-derivedDataPath","build","-clonedSourcePackagesDirPath","build/SourcePackages",
            "CODE_SIGN_IDENTITY=-","CODE_SIGNING_REQUIRED=NO"]
    metadata = dict(source=X,tree=tree,leg=leg,patches=hashes,tests=list(inventory(leg)),udid=device,family=family,
                    head=os.environ["GITHUB_SHA"],run=os.environ["GITHUB_RUN_ID"],build=build)
    (out/"source.json").write_text(json.dumps(metadata,indent=2))
    mobile = source/"mobile"
    if build:
        with (out/"build.log").open("w") as log:
            subprocess.run(["xcodebuild",*args,"build-for-testing"],cwd=mobile,stdout=log,stderr=subprocess.STDOUT,
                           timeout=1200,check=True)
        (root/"compiled").write_text(tree)
    bundle = str(out/"Run.xcresult")
    with (out/"test.log").open("w") as log:
        code = subprocess.run([sys.executable,"scripts/run-tests.py","--invocation-timeout",str(LIMIT[leg]),"--",
            *args,"-testLanguage","en","-testRegion","US","-parallel-testing-enabled","NO",
            "-disable-concurrent-destination-testing","-test-timeouts-enabled","YES","-maximum-test-execution-time-allowance","600",
            "test-without-building",*["-only-testing:PrintFarmerUITests/"+s for s in inventory(leg)],"-resultBundlePath",bundle],
            cwd=mobile,stdout=log,stderr=subprocess.STDOUT).returncode
    (out/"exit.txt").write_text(str(code))
    for report in ("summary","tests"):
        with (out/(report+".json")).open("w") as log:
            subprocess.run(["xcrun","xcresulttool","get","test-results",report,"--path",bundle],
                           cwd=mobile,stdout=log,check=True,timeout=60)
    subprocess.run(["xcrun","xcresulttool","export","attachments","--path",bundle,"--output-path",str(out/"exports")],
                   cwd=mobile,check=True,timeout=180)
    git(work,"diff-files","--exit-code",env=env)
    try:
        observations(leg,out,device)
    finally:
        verify_native(leg,out,family,device,code)
    print(leg,"diagnostic collected, not catalog acceptance")


if __name__=="__main__":
    command, = sys.argv[1:]
    if command=="admit":
        admit(json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_bytes()),os.environ["GITHUB_SHA"],os.environ["GITHUB_RUN_ATTEMPT"])
    else:
        require(command in LIMIT,"Unknown diagnostic")
        run(command)
