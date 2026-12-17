"""Disposable #4162 comparison. No mobile changes in the qualification commit."""
import hashlib
import json
import math
import os
import plistlib
from pathlib import Path
import re
import runpy
import struct
import subprocess
import sys
import zlib
import ownership

KIT = Path(__file__).resolve().parent
REF = "refs/heads/jpapiez-squad-3685-s6-hosted-retry"
PR = "e3c650d69e33ae844c81302c034d8482ac98ebf2"
BASE = "5ce873440f92d098e78d3ccc4058dc086dc98ca7"
DEV = "ad33ba6e45b810092a0c0b1512a57c295fb3347c"
INTEGRATED = "a04e1034aee10facd2e489bbec6707ee3a006caf"
RELAUNCH = "bb69e1ee0b0dfb0d23fa82dd64bf290563d062ed"
CALIBRATION = "PrinterDetailPanelsTests/test4162MeasurementControls"
HOME = "JogSubgroupTests/test_textOnlyHomeButtonsFitAndClearTheJogPadAcrossDynamicType"
LONG = "LongHeaderPhoneUITests/testStatusBarReturnsToScrollingHeader"
PHONE_C = "266deaa8fa448bc533f2485d2f0aad5e8ea64ef1"
AX5 = "PrinterDetailPanelsUITests/testAccessibilityTextKeepsReadingColumnAndLabeledEmergencyOnBothPages"
SNAPSHOT = "PrinterDetailControlsSnapshotTests/test_snapshot_printerDetailBorderedDestructiveControls_darkMode"
DETAIL = "PrinterDetailPanelsTests/test"
SCROLL = DETAIL + "ShortAccessibilityWindowScrollsDetailHeaderWithEveryPage"
MODE = DETAIL + "HeaderModeChangeKeepsSelectedPagePosition"
RAPID = DETAIL + "RapidPanelSelectionMovesFocusOnlyToSelectedButtons"
SETTLEMENT = DETAIL + "SelectorFocusWaitsForItsPagerToStopMoving"
PIN = DETAIL + "EmergencyStopFeedbackKeepsHeaderArrangement"
MOVING = DETAIL + "EmergencyStopFeedbackKeepsScrollingPageUsable"
SHORT = DETAIL + "4162ShortLargeFeedback"
TALL = DETAIL + "4162TallLargeFeedback"
TITLES = "PrinterDetailControlsSnapshotTests/test_essentialSelectorRendersBothFullTitlesForEitherSelectionAtAccessibilitySizes"
# (input before the measurement, exact tree built)
TREES = {
    "A": ("1390ccf52ceecf7bade5784a8ecd6df82df049b2", "79dee1ff256af8ed88d715734e84e30261cefd60"),
    "B": ("c7c5267f6872f6b7fbd237c3094094f402debce7", "0c2973ae0d2f4587dd71e526f657703ab9d84114"),
    "C": ("06550f79011c93cd1d9ea15c663c5169c831b93a", "06550f79011c93cd1d9ea15c663c5169c831b93a"),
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
            and event["ref"] == REF and attempt == "1",
            "Only the first branch creation event is allowed")
    require(set(TREES) == {"A","B","C"}, "Unexpected qualification scope")
    verify_sources(sha)


def verify_sources(sha):
    require(git("rev-list", "--parents", "-1", "HEAD") == sha + " " + PR, "Unexpected qualification ancestry")
    frozen = {
        "readiness.patch": "b3520de8cb069b086edbf194cbc604d1b2ef3f39",
        "measure.patch": "5ac1b8625efa8c8b8308fa89f4ef269727c3ed67",
        "relaunch.patch": "44733325785edcd698c8060b4991b23a683b6b0d",
        "product.patch": "f2014253d2781b744b7bccd8cb9b0d6769e60505",
        "scroll.patch": "bb24aab450a04ba1b1bcc8704ad2daf1fb2f4049",
        "ownership.py": "e1472578083b0693ed0efffc4ba523a1df8fee99",
        "test_ownership_retry.py": "4572d3288c9751bf45a7ee2b832b594b2f6bc304",
        "long.patch": "8cd045926dcd84cfda3f9d57bc30cb76d095b94d",
    }
    expected = [".github/workflows/ios-4162-mounted.yml", ".github/qualify-4162/proof.py"]
    for name, blob in frozen.items():
        path = ".github/qualify-4162/" + name
        require(git("rev-parse", sha + ":" + path) == blob, "Changed input: " + name)
        expected.append(path)
    require(sorted(git("diff", "--name-status", PR, sha).splitlines()) == sorted("A\t" + f for f in expected),
            "Out of scope diff")
    require(not git("status", "--porcelain"), "Dirty workflow source")
    for commit in (BASE, DEV):
        git("cat-file", "-e", commit + "^{commit}")


def prepare(leg, root, family):
    # Use a private index, never advance the branch or expose the held PR commits.
    env = dict(os.environ, GIT_INDEX_FILE=str(root / (leg + ".index")))
    def stage(*args):
        return git(*args, env=env)

    stage("read-tree", PR)
    stage("read-tree", "-i", "-m", BASE, PR, DEV)
    digests = {}
    require(family in ("iPad","iPhone") and leg in TREES, "Bad matrix")
    for name, active in [("readiness", True), ("relaunch", leg == "C"), ("product", leg in ("B", "C")),
                         ("measure", leg=="A"), ("scroll", leg=="B"), ("long", leg=="C" and family=="iPhone")]:
        if not active:
            continue
        if name in ("measure","scroll"):
            require(stage("write-tree") == TREES[leg][0], "Unrecognized input source")
        if name=="long":
            require(stage("write-tree") == TREES["C"][0], "Incorrect S6 source before phone overlay")
        patch = KIT / (name + ".patch")
        digests[patch.name] = hashlib.sha256(patch.read_bytes()).hexdigest()
        stage("apply", "--cached", "--whitespace=error", str(patch))
    final = PHONE_C if leg=="C" and family=="iPhone" else TREES[leg][1]
    require(stage("write-tree") == final, "Unrecognized final source")
    return env, digests


def selectors(leg, family):
    if leg == "C":
        return [SNAPSHOT, TITLES, AX5] + ([LONG] if family=="iPhone" else [])
    tests = ["PrinterDetailPanelsTests/test4162" + size + state for size in HOSTS for state in ("Web", "Plain")]
    tests += ["PrinterDetailControlsSnapshotTests/test4162" + mode + "Rows" for mode in PANELS]
    tests += [CALIBRATION, HOME]
    tests += ["JogSubgroupTests/test_selectedInstrumentJogStepKeepsConfiguredFontAcrossDynamicType",
              "PreheatSubgroupTests/test_segmentedButtonTitleHasRoomAtDynamicTypeSizes"]
    if leg == "B":
        tests += [DETAIL+"DetailHeaderScrollsOnlyWhenPinnedAccessibilityLayoutLeavesUnder100Points",
                  DETAIL+"RoomyOrStandardTextDetailKeepsHeaderPinned",
                  DETAIL+"EmergencyStopFeedbackLimitLeavesTheMinimumPage",
                  DETAIL+"SelectorFocusWaitsForItsSettledPage",
                  DETAIL+"SelectorFocusWaitsUntilItsPageScrollShowsIt",
                  SETTLEMENT, SCROLL, MODE, RAPID, PIN, MOVING, SHORT, TALL, TITLES]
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


def verify_motion(record, state, width):
    require(record["state"] == state and record["width"] == width, "Motion input mismatch")
    for title in ("All", "XY", "Z"):
        data = record["home." + title.lower()]
        require(data["title"] == ("Home " if state.endswith(("AX5","AX3","ax5","ax3")) else "") + title
                and data["label"] and data["needed"] and data["pointSize"] > 0, "Home title omitted")
    for axis in "xyz":
        for direction in ("positive", "negative"):
            data = record["jog." + axis + "." + direction]
            require(data["frame"] and data["drawn"] and (axis != "z" or data["title"] == "Z"), "Missing jog axis")


def check_scrolling(key, lines, evidence):
    def matched(prefix, pattern):
        only, = [line[len(prefix):] for line in lines if line.startswith(prefix)]
        match = re.fullmatch(pattern, only)
        require(match, prefix)
        return match.groups()

    def number(text):
        value = float(text)
        require(math.isfinite(value), "Non-finite measurement")
        return value

    modes = {}
    for panel in ("status","control"):
        for stage in STAGES:
            row = f"{key}-{panel}-{stage}"
            prefix = row + " "
            moving, body, offset, origin = matched(prefix+"scrolling=", r"(true|false) atRestBody=(\S+) offset=(\S+) origin=(\S+)")
            height, = matched(prefix+"page=", r".+ usable=.+ height=(\S+)")
            boundary, = matched(prefix+"fixedTop=", r"(\S+) banners=\[.*\]")
            height, body, offset, origin = map(number,(height, body, offset, origin))
            require(number(boundary)>=0 and height>=100 and 0<=body<=height and abs(offset-origin)<=0.5,
                    "Invalid viewport or initial position")
            require(modes.setdefault(stage, moving)==moving, "Arrangement changed on selection")
            if stage=="ax5" and (key.startswith("320x568-") or key=="375x667-web"):
                require(moving=="true", "Missing short AX5 scroll evidence")
            controls = sum(line.startswith(prefix+"pickerControl=") for line in lines)
            for item in ["identity","farm","panel.selector","panel."+panel,"destination.550e8400-e29b-41d4-a716-446655440000",
                         "web","control.emergencyStop"] + (["panel.select."+name for name in ("status","control","filament","queue")]
                                                          if controls==4 else []):
                exposed = prefix+"exposed=printer.detail."+item+" "
                expected = not (item=="web" and key.endswith("-plain") or item=="control.emergencyStop" and panel=="status")
                require([line for line in lines if line.startswith(exposed)]==[exposed+"count=1"]*expected,
                        "Missing, duplicate or hidden-only element: "+item)
            targets = [line.split("reached=")[1].split()[0] for line in lines if line.startswith(prefix+"reached=")]
            if moving=="false":
                require(not targets and body>0, "Missing pinned content or unexpected scroll samples")
                continue
            require(key.startswith(("320x568-", "375x667-")) and stage in ("ax3","ax5"), "Unexpected scrolling")
            required = ["identity","name"] + (["native"] if controls==1 else ["status","control","filament","queue"])
            if key.endswith("-web"):
                required.append("web")
                bottom, top, gap = map(number, matched(prefix+"selectorBottom=", r"(\S+) webTop=(\S+) gap=(\S+)"))
                require(gap>=-0.5 and math.isclose(top-bottom, gap, abs_tol=1e-8), "Inconsistent web link gap")
            require(targets==required,"Missing or ambiguous moving target")
            revealed, = matched(prefix+"bodyRevealed=", r"(\S+) content=.+")
            require(100<=number(revealed)<=height, "Body cannot fill 100pt after scrolling")
            evidence("mounted-"+row+"-body")
            require(sum(line.startswith(prefix+"movement=") for line in lines)==1
                    and sum(line.startswith(prefix+"restored=") for line in lines)==1, "Missing scroll and return")
    if modes["ax5"]=="true":
        left,away,mounted = matched(key+" retained ", r"left=(\S+) away=(\S+) mounted=(true|false)")
        same,returned = matched(key+" reopened ", r"same=(true|false) offset=(\S+)")
        left,away,returned=map(number,(left,away,returned))
        require(mounted=="true" and left>0 and away>0 and abs(left-away)<=0.5, "Retained page detached or moved while away")
        require(same=="true" and abs(returned)<=0.5, "New instance or not back at its header")
        for suffix in ("from-control", "from-status", "retained"):
            evidence(f"mounted-{key}-reentry-{suffix}")


def finite(value):
    require(type(value) in (float, int) and math.isfinite(value), "Not a finite measurement")
    return value


def box(row, name):
    x,y,w,h = map(finite, row[name])
    require(w>0 and h>0, "Empty "+name)
    return x,y,x+w,y+h


def inside(inner, outer):
    return (inner[0]>=outer[0]-0.5 and inner[1]>=outer[1]-0.5
            and inner[2]<=outer[2]+0.5 and inner[3]<=outer[3]+0.5)


def window_image(path, width, height):
    data = path.read_bytes()
    require(data[:8]==b"\x89PNG\r\n\x1a\n", "Wrong window encoding")
    pos=8
    types=[]
    while pos < len(data):
        length=int.from_bytes(data[pos:pos+4],"big")
        kind=data[pos+4:pos+8]
        end=pos+8+length
        require(end+4<=len(data) and zlib.crc32(data[pos+4:end])==int.from_bytes(data[end:end+4],"big"),
                "Incomplete window image")
        types.append(kind)
        pos=end+4
    require(types[:1]==[b"IHDR"] and types[-1:]==[b"IEND"] and b"IDAT" in types
            and struct.unpack(">II",data[16:24]) in [(width*s,height*s) for s in (2,3)], "Wrong window size")


def check_movement(chain, *, controlled=False):
    require(chain and (controlled or chain[0]["paging"] is False),"Missing vertical page")
    roles=[]
    for scroll in chain:
        require(scroll["class"] and all(type(scroll[k]) is bool for k in
                ("paging","tracking","dragging","decelerating")), "Missing motion state")
        roles.append((scroll["class"],scroll["paging"]))
        box(scroll,"frame")
        top,left,foot,trailing=map(finite,scroll["insets"])
        dx,dy=map(finite,scroll["offset"])
        if scroll["paging"]:
            width=scroll["frame"][2]
            require(not (scroll["tracking"] or scroll["dragging"] or scroll["decelerating"])
                    and abs(dx-round(dx/width)*width)<=0.5, "Unsettled pager")
    require(any(paging for _,paging in roles),"No observed pager")
    return roles


def check_settlement(row, motion):
    require(row["observation"]=="controlled-pager-request" and row["motion"]==motion
            and row["sameButton"] is True and all(type(row[k]) is int and row[k]==0
            for k in ("changesBeforeStop","offsetChanges")), "Unconfirmed controlled motion")
    moving,=row["moving"]
    requested,=row["atRequest"]
    settled,=requested
    after,=row["finalState"]
    check_movement(requested,controlled=True)
    check_movement(row["finalState"],controlled=True)
    for pager in (moving,settled,after):
        box(pager,"frame")
        top,left,bottom,right=map(finite,pager["insets"])
        dx,dy=map(finite,pager["offset"])
        require(pager["class"]=="MovingPager" and pager["paging"] is True
                and pager["frame"][2:]==[200,100] and (dx,dy)==(200,0),
                "Wrong controlled pager or boundary")
    require(all(moving[k] is (k==motion) for k in ("tracking","dragging","decelerating")),
            "Expected motion not observed")
    request,=row["requestSteps"]
    via_link,=row["insideStep"]
    boundary,stop,final=row["boundarySteps"],row["stopSteps"],row["finalSteps"]
    require(all(type(n) is int for n in (boundary,stop,request,final))
            and 0<=boundary<=stop<=request<=final, "Missing or inconsistent display-link counts")
    if motion=="decelerating":
        require(stop>boundary, "No display-link step observed during deceleration")
    require(via_link is True and request>stop, "Display-link trigger not established")
    print("Controlled pager only",motion,"link steps after offset",request-boundary,"after stop",request-stop)


def check_focus(row, panel, body):
    require(row["panel"]==row["shown"]==panel and row["selected"] is True and row["pending"] is False
            and row["requestsValid"] is True and row["observation"]=="request-only"
            and row["requests"]==["printer.detail.panel.select."+panel]
            and abs(finite(row["origin"]))<=0.5, "Unconfirmed selection or request")
    x,y,r,b=box(row,"row")
    visible=box(row,"viewport")
    require(min(row["row"][2:])>=44 and row["viewport"][3]>=100 and 0<=body<=row["viewport"][3]
            and inside((x,y,r,y+44),visible) and inside((x,y,r,y+44),box(row,"host")), "Selected row clipped")
    chain=row["ancestors"]
    request,=row["atRequest"]
    require(check_movement(request)==check_movement(chain),"Unmatched request hierarchy")
    for i,scroll in enumerate(chain):
        l,t,right,bottom=box(scroll,"frame")
        top,left,foot,trailing=map(finite,scroll["insets"])
        dx,dy=map(finite,scroll["offset"])
        if scroll["paging"]:
            require(x>=l-0.5 and r<=right+0.5, "Off-page request")
        else:
            shown=(l+left,t+top,right-trailing,bottom-foot)
            require(inside((x,y,r,y+44),shown), "Obscured by scroll inset")
            if not i:
                require(abs(dy+top)<=0.5 and all(abs(a-b)<=0.5 for a,b in zip(shown,visible)),
                        "Wrong adjusted page")


def check_stop(row, phase, ax, width, first):
    pending=phase=="pending"
    moving=ax and width!=393
    require(row["ax"] is ax and row["moving"] is moving and row["pending"] is pending
            and row["selected"] is True and row["shown"]=="control" and row["enabled"] is not pending
            and type(row["enabled"]) is bool and row["hitClass"] and row["observation"]=="mock-only"
            and type(row["announcements"]) is int and row["announcements"]=={"before":0,"repeat":2}.get(phase,1),
            "Selection, availability or mock announcement mismatch")
    host=box(row,"host")
    safe=box(row,"safe")
    bar=box(row,"bar")
    stop=box(row,"stop")
    farm=box(row,"farm")
    nav=box(row,"navigation")
    heading=box(row,"heading")
    page=box(row,"page")
    viewport=box(row,"viewport")
    clipped=box(row,"clipped")
    usable=box(row,"usable")
    x,y=map(finite,row["activation"])
    require(inside(safe,host) and inside(stop,safe) and inside(stop,bar) and min(row["stop"][2:])>=44
            and stop[0]<=x<stop[2] and stop[1]<=y<stop[3] and inside(farm,nav), "Obscured Stop or Farm")
    low,high=finite(row["low"]),finite(row["high"])
    require(low>=max(safe[1],farm[3],nav[3],safe[1] if moving else heading[3])-1e-8
            and high<=min(safe[3],bar[1],stop[1])+1e-8 and all(inside(clipped,b) for b in (viewport,page,safe))
            and inside(usable,clipped), "Inconsistent fixed chrome or clipping")
    # No tolerance on a page minimum. Use the recorded heights, not a rounded display value.
    require(min(row[name][3] for name in ("viewport","page","clipped","usable"))>=100 and high-low>=100
            and abs(usable[1]-max(low,clipped[1]))<1e-8 and abs(usable[3]-min(high,clipped[3]))<1e-8,
            "Under 100pt unobstructed or contradictory page")
    content,header,button,reserve,web,scale,cap,pinned=map(finite,(
        row[k] for k in ("content","header","stopHeight","reserve","web","scale","cap","pinnedHeight")))
    require(min(content,header,button,web)>0 and reserve>4 and scale in (2,3)
            and abs(pinned-(content-(web if moving else 0)-header-button-reserve))<1e-8
            and moving==(ax and pinned<100), "Wrong arrangement budget")
    room=(content-button if moving else pinned+reserve)-104
    require(abs(cap-max(reserve-4,math.floor(room*scale)/scale))<1e-8, "Wrong pixel cap")
    if first:
        require(row["farm"]==first["farm"] and abs(row["stop"][3]-first["stop"][3])<=0.5
                and (not ax or abs(stop[1]-first["stop"][1])<=0.5), "Stationary chrome moved")
    if pending or phase=="before":
        require(not {"area","message","offset","textHeight","scrollHeight","limit","completeText"}.intersection(row),
                "Message should be absent")
        return False
    area=box(row,"area")
    text=box(row,"message")
    height,scroll,offset,limit=map(finite,(row[k] for k in ("textHeight","scrollHeight","offset","limit")))
    require(row["completeText"] is True and min(height,scroll)>0 and scroll<=cap+0.5
            and inside(area,safe) and inside(area,bar) and usable[3]<=area[1]+1e-8
            and (area[3]<=stop[1]+0.5 if ax else area[1]>=stop[3]-0.5)
            and text[0]>=area[0]-0.5 and text[2]<=area[2]+0.5 and min(area[3],text[3])>max(area[1],text[1]),
            "Hidden, clipped or misplaced message")
    overflow=height>scroll+0.5
    if phase=="end":
        require(overflow and offset>0 and abs(limit-offset)<=0.5 and text[3]<=area[3]+0.5, "Missing final line")
    else:
        require(abs(offset)<=0.5 and text[1]>=area[1]-0.5 and (overflow or inside(text,area)), "Missing first or last line")
    return overflow


def check_successor(receipts):
    def one(owner,name):
        item,=receipts(owner+"()",name,1)
        return item

    def sample(owner,key,width,height):
        row=json.loads(one(owner,key+"-geometry").read_bytes())
        require(row["key"]==key and row["host"]==[0,0,width,height] and type(row["voiceOverRunning"]) is bool,
                "Unmatched window or instrumentation")
        window_image(one(owner,key+"-window"),width,height)
        return row

    def parse(pattern,text):
        match=re.fullmatch(pattern,text)
        require(match,"Wrong permanent record: "+text[:90])
        return [finite(float(v)) for v in match.groups()]

    remaining=[p.read_text() for p in receipts(SCROLL+"()","4162-at-rest-body",12)]
    for width,height,web in ((320,568,False),(320,568,True),(375,667,True)):
        for panel in ("control","filament","queue","status"):
            prefix=f"{width}x{height} AX5 web={str(web).lower()} {panel}: page body visible at rest "
            record,=[v for v in remaining if v.startswith(prefix)]
            remaining.remove(record)
            body,=parse(r"(\S+) pt",record[len(prefix):])
            key=f"focus-{width}-{'web' if web else 'plain'}-{panel}"
            check_focus(sample(SCROLL,key,width,height),panel,body)
    y1,y2,y3,*_=parse(r"393x852 AX5 web: Move control minY (\S+) pinned, (\S+) scrolling, (\S+) pinned again; "
                      r"offsets (\S+), (\S+), (\S+)",one(MODE,"4162-mode-change-body-position").read_text())
    require(max(abs(y1-y2),abs(y1-y3))<=1,"Mode change moved body")
    trace=one(RAPID,"4162-rapid-focus-requests").read_text()
    heading,targets=trace.split("; ")
    requests=targets.split(", ")
    motions=json.loads(one(RAPID,"rapid-4162-motion").read_bytes())
    require(len(motions)==len(requests),"Missing rapid request motion")
    for chain in motions:
        check_movement(chain)
    for motion in ("tracking","dragging","decelerating"):
        check_settlement(json.loads(one(SETTLEMENT,"pager-4162-"+motion).read_bytes()),motion)
    require(heading==f"320x568 AX5 rapid: {len(requests)} focus requests"
            and requests[-1].startswith("printer.detail.panel.select.filament ")
            and all(re.fullmatch(r"printer\.detail\.panel\.select\.(control|filament) selected=true shown=true inView=true label=.+",r)
                    for r in requests),"Rapid request sequence")
    name="4162-emergency-stop-feedback"
    summaries=[one(PIN,name).read_text()]+[p.read_text() for p in receipts(MOVING+"()",name+"-scrolling",2)]
    for owner,width,height,ax in ((PIN,393,852,True),(MOVING,320,568,True),(MOVING,375,667,True),
                                  (SHORT,320,568,False),(TALL,393,852,False)):
        key=f"stop-{width}-{'ax5' if ax else 'large'}-"
        def stage(phase):
            return sample(owner,key+phase,width,height)
        first=stage("before")
        check_stop(first,"before",ax,width,None)
        accepted=stage("accepted")
        overflow=check_stop(accepted,"accepted",ax,width,first)
        if overflow:
            end=stage("end")
            check_stop(end,"end",ax,width,first)
            require(end["area"]==accepted["area"] and end["usable"]==accepted["usable"]
                    and abs(accepted["message"][1]-end["message"][1]-end["offset"])<=0.5,"No message travel")
        if not ax:
            continue
        for phase in ("returned","pending","repeat"):
            row=stage(phase)
            require(check_stop(row,phase,ax,width,first)==(phase!="pending" and overflow),"Changed overflow")
        prefix=f"{width}x{height} AX5 web Emergency Stop feedback: "
        summary,=[v[len(prefix):] for v in summaries if v.startswith(prefix)]
        if owner==PIN:
            calibration,summary=summary.split(" pt: ")
            roomy,edge,visible,tested=parse(r"roomy page (\S+) pt; header pinned up to (\S+) pt extra inset "
                                           r"\(page (\S+) pt\); tested at (\S+)",calibration)
            require(overflow and visible>=112 and edge>=7 and tested==edge-7 and abs(roomy-edge-visible)<1e-8,
                    "No pinned edge overflow")
        values=parse(r"page (\S+) pt before, (\S+) pt with the message; message area (\S+) of (\S+) pt; "
                     r"Emergency Stop at (\S+) then (\S+)",summary)
        expected=[first["viewport"][3],accepted["viewport"][3],accepted["scrollHeight"],accepted["textHeight"],
                  first["stop"][1],accepted["stop"][1]]
        require(min(values[:2])>=100 and all(abs(a-b)<1e-8 for a,b in zip(values,expected)),
                "Feedback summary contradicts measurement")


def verify(leg, out, udid, family, status):
    expected = sorted(name + "()" for name in selectors(leg,family))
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
    require(not events.partial_line and not events.active and not events.failure_issues and not events.unclassified_issues
            and events.invocation_started == events.invocation_finished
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
    def take(owner, prefix, test, item):
        require(test==owner and item["deviceId"]==udid and item["configurationName"]=="Default"
                and item["isAssociatedWithFailure"] is False,
                "Missing, duplicated or foreign " + prefix)
        path = (directory / item["exportedFileName"]).resolve()
        require(path.parent == directory.resolve() and path not in seen and path.stat().st_size > 0, "Bad attachment")
        seen.add(path)
        return path
    def receipts(owner, name, count):
        matches=[(test,item) for test,item in items if item["suggestedHumanReadableName"].split("_",1)[0]==name]
        require(len(matches)==count, "Incorrect record count "+name)
        return [take(owner,name,test,item) for test,item in matches]
    def evidence(owner, prefix):
        match, = [(test, item) for test, item in items if item["suggestedHumanReadableName"].startswith(prefix)]
        path=take(owner,prefix,*match)
        if not prefix.endswith("-trace") and prefix != "motion-pad-geometry":
            with path.open("rb") as image:
                header = image.read(12)
                native = header.startswith(b"\xff\xd8\xff") or header[4:12] in (b"ftypheic", b"ftypheix", b"ftypmif1")
                require(header.startswith(b"\x89PNG\r\n\x1a\n") or (owner == AX5+"()" and native), "Bad screenshot " + prefix)
        return path
    require("Restarting after" not in (out / "test.log").read_text(errors="replace"), "Unexpected restart")
    if leg == "B":
        check_successor(receipts)
    if leg in ("B","C"):
        for width in (320,390,1068):
            for size in ("large","accessibility3","accessibility5"):
                for panel in ("status","control","filament","queue"):
                    evidence(TITLES+"()",f"review-only-production-PrinterDetailPanelsHost-empty-page-fixtures-{width}-{size}-{panel}")
    if leg=="C":
        for title in ("Status","Control","Filament","Queue"):
            evidence(AX5+"()", "Essential "+title+" accessibility text")
    if leg=="C" and family=="iPhone":
        owner=LONG+"()"
        trace=evidence(owner,"long-phone-trace").read_text().splitlines()
        markers=["unique status ","unique control ","control displaced by=","unique status ",
                 "unique control ","unique status ","displaced by=","status bar=",
                 "unique status ","restored identity="]
        require(len(trace)==len(markers) and all(s.startswith(m) for s,m in zip(trace,markers)),
                "Missing or unordered phone observations")
        require(trace[1]==trace[4] and trace[0]==trace[3]==trace[5]==trace[8], "Changed header on return")
        distances=[float(trace[i].split("by=")[1].split()[0]) for i in (2,6)]
        require(all(math.isfinite(d) and d>44 for d in distances) and " point=" in trace[7], "No displacement or real tap")
        for stage in ("initial","control","away","reopened","scrolled","restored"):
            evidence(owner,"long-phone-"+stage)
    else:
        require(not any(i["suggestedHumanReadableName"].startswith("long-phone-") for _,i in items),
                "Unexpected phone fixture")
    if leg=="C":
        require(len(seen)==len(items), "Unexpected attachment")
        return
    calibration = evidence(CALIBRATION + "()", "calibration-trace").read_text()
    require(all(f"id=calibration.{kind} " in calibration for kind in ("swift","measured","native"))
            and "calibration native=" in calibration and "alignment=" in calibration, "Missing control")
    motion = json.loads(evidence(HOME + "()", "motion-pad-geometry").read_bytes())
    require(len(motion) == 20, "Incomplete motion matrix")
    for width in (320,390,402,700):
        for stage in ("launch AX3","launch AX5","live Large","live Large to AX5","live AX5 to Large"):
            state = f"{width} {stage}"
            record, = [row for row in motion if row["state"] == state]
            verify_motion(record, state, width)
            if stage.endswith(("AX3","AX5")):
                evidence(HOME + "()", "motion-pad " + state)
    for size, dimensions in HOSTS.items():
        for state in ("web", "plain"):
            test = f"PrinterDetailPanelsTests/test4162{size}{state.title()}()"
            key = dimensions + "-" + state
            lines = evidence(test, "mounted-" + key + "-trace").read_text().splitlines()
            require(lines.count(key + " control-selected-before-resize") == 1, "Unobserved selection")
            if leg!="A":
                check_scrolling(key, lines, lambda prefix: evidence(test, prefix))
            for panel in ("status", "control"):
                for phase in STAGES:
                    row = panel + "-" + phase
                    require(lines.count(key + " sampled " + row) == 1, "Missing measurement " + key + row)
                    prefix = key + "-" + row + " "
                    rows = [line[len(prefix):] for line in lines if line.startswith(prefix)]
                    ids = {line.split(" id=")[1].split(" ")[0] for line in rows if line.startswith("node=")}
                    required = {"printer.detail." + suffix for suffix in ("farm", "identity", "panel.selector",
                                "panel." + panel, "destination.550e8400-e29b-41d4-a716-446655440000")}
                    require(required <= ids and ("printer.detail.web" in ids) == (state=="web")
                            and ("printer.detail.control.emergencyStop" in ids or panel!="control")
                            and (leg!="A" or ("printer.detail.control.emergencyStop" in ids) == (panel=="control")),
                            "Incomplete IDs")
                    require(sum(line.startswith("pickerControl=") and " alignment=" in line and " header=" in line
                                for line in rows) in (1,4), "Missing picker allocation")
                    shell, = [line for line in rows if line.startswith("shell=")]
                    match = re.fullmatch(r"shell=([0-9.]+) quarter=([0-9.]+) identityHeight=([0-9.]+)", shell)
                    require(match, "Missing shell observation")
                    height, quarter, identity = map(float, match.groups())
                    require(math.isfinite(height) and height > 0 and quarter == height / 4
                            and math.isfinite(identity) and identity > 0, "Invalid shell observation")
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
                require(sum(line.startswith(row + f" fixedHost=(0.0, 0.0, {width}.0, 2000.0) safe=")
                            for line in lines) == 1, "Unfixed shared host")
                evidence(test, "review-only-production-PrinterInstrumentPanelControls-mock-" + row + f"-{width}x2000-")
                if mode == "Move":
                    motion, = [line.split(" motion=")[1] for line in lines if line.startswith(row + " motion=")]
                    verify_motion(json.loads(motion), row, int(width))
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
                else:
                    icon_ids = {
                        "Move": ["jog.x.negative","jog.x.positive","jog.y.positive","jog.y.negative"],
                        "Tune": ["runtime.speed-factor.decrease","runtime.speed-factor.increase",
                                 "runtime.flow-factor.decrease","runtime.flow-factor.increase"],
                        "Heat": ["hotend.decrease","hotend.increase","bed.decrease","bed.increase"],
                    }[mode]
                for control in icon_ids:
                    icon, = [line for line in lines if line.startswith(f"{row} {control} icon=")]
                    _, offsets = icon.split(" offsetPixels=")
                    x, y = map(float, offsets.split(","))
                    require(abs(x) <= 0.501 and abs(y) <= 0.501, "Off-centre icon " + control)
    require(len(seen)==len(items), "Unexpected attachment")


def run(leg):
    require(os.environ["SIMULATOR_FAMILY"] in ("iPhone","iPad"), "Wrong family")
    root = Path(os.environ["RUNNER_TEMP"]) / "mounted-4162"
    root.mkdir(exist_ok=True)
    out = Path.cwd() / "evidence" / leg
    out.mkdir(parents=True)
    work = root / leg
    work.mkdir()
    family = os.environ["SIMULATOR_FAMILY"]
    env, digests = prepare(leg, root, family)
    # Each leg gets a separate source directory and DerivedData.
    git("--work-tree=" + str(work), "checkout-index", "--all", "--force", "--index", env=env)
    git("--work-tree=" + str(work), "diff-files", "--exit-code", env=env)
    udid = os.environ["SIMULATOR_UDID"]
    receipt = dict(leg=leg, parent=PR, source=RELAUNCH if leg == "C" else INTEGRATED,
                   trees=TREES[leg], compiledTree=git("write-tree", env=env), patches=digests,
                   run=os.environ["GITHUB_RUN_ID"], head=os.environ["GITHUB_SHA"],
                   udid=udid, family=family, tests=selectors(leg,family))
    (out / "provenance.json").write_text(json.dumps(receipt, indent=2))
    args = ["-project", "PrintFarmer.xcodeproj", "-scheme", "PrintFarmer", "-configuration", "Debug",
            "-destination", "platform=iOS Simulator,id=" + udid, "-destination-timeout", "90",
            "-derivedDataPath", "build", "-clonedSourcePackagesDirPath", "build/SourcePackages",
            "-testPlan", "PrintFarmer", "-sdk", "iphonesimulator27.2"]
    mobile = work / "mobile"
    with (out / "build.log").open("w") as log:
        ownership.destination("mounted", leg+"-build")
        command = ["xcodebuild", *args, "build-for-testing"]
        (out / "build-argv.json").write_text(json.dumps(command))
        subprocess.run(command, cwd=mobile, check=True, stdout=log, stderr=subprocess.STDOUT, timeout=1200,
                       env=runpy.run_path("mobile/scripts/run-tests.py")["xcodebuild_environment"]())
    resolved = mobile / "PrintFarmer.xcodeproj/project.xcworkspace/xcshareddata/swiftpm/Package.resolved"
    if resolved.is_file():
        (out / "Package.resolved").write_bytes(resolved.read_bytes())
    products = mobile / "build/Build/Products"
    binaries = {}
    for target, suffix in (("PrintFarmer","app"), ("PrintFarmerScanWidgets","appex"),
                           ("PrintFarmerTests","xctest"), ("PrintFarmerUITests","xctest")):
        paths = list(products.rglob(f"{target}.{suffix}/{target}"))
        require(paths, "Missing target: "+target)
        for path in paths:
            binaries[str(path.relative_to(products))] = hashlib.sha256(path.read_bytes()).hexdigest()
    (out / "targets.json").write_text(json.dumps(binaries, indent=2))
    plans = {}
    for plan in products.glob("*.xctestrun"):
        raw = plan.read_bytes()
        targets = [t["BlueprintName"] for config in plistlib.loads(raw)["TestConfigurations"]
                   for t in config["TestTargets"]]
        plans[plan.name] = dict(sha256=hashlib.sha256(raw).hexdigest(), targets=targets)
    (out / "plans.json").write_text(json.dumps(plans, indent=2))
    bundle = str(out / "Run.xcresult")
    command = [sys.executable, "scripts/run-tests.py", "--", *args, "-parallel-testing-enabled", "NO",
               "-disable-concurrent-destination-testing", "test-without-building",
               *["-only-testing:"+("PrintFarmerUITests/" if name in (LONG, AX5) else "PrintFarmerTests/")+name
                 for name in selectors(leg,family)], "-resultBundlePath", bundle]
    with (out / "test.log").open("w") as log:
        ownership.destination("mounted", leg+"-test")
        code = subprocess.run(command, cwd=mobile, stdout=log, stderr=subprocess.STDOUT).returncode
    (out / "exit.txt").write_text(str(code))
    for report in ("summary", "tests"):
        with (out / (report + ".json")).open("w") as log:
            subprocess.run(["xcrun", "xcresulttool", "get", "test-results", report, "--path", bundle],
                           cwd=mobile, check=True, stdout=log, timeout=60)
    subprocess.run(["xcrun", "xcresulttool", "export", "attachments", "--path", bundle,
                    "--output-path", str(out / "exports")], cwd=mobile, check=True, timeout=180)
    git("--work-tree=" + str(work), "diff-files", "--exit-code", env=env)
    require((out/"Package.resolved").is_file(), "Missing dependency receipt")
    require(len(plans)==1 and set(next(iter(plans.values()))["targets"]) == {"PrintFarmerTests","PrintFarmerUITests"},
            "Missing build target receipt")
    verify(leg, out, udid, os.environ["SIMULATOR_FAMILY"], code)
    print(leg, "complete", len(selectors(leg,family)), "methods", receipt["compiledTree"], flush=True)


if __name__ == "__main__":
    require(os.environ["GITHUB_REPOSITORY"] == "OlyForge3D/PrintFarmer"
            and os.environ["GITHUB_REF"] == REF and os.environ["GITHUB_EVENT_NAME"] == "push", "Wrong event")
    if sys.argv[1] == "admit":
        admit(json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text()),
              os.environ["GITHUB_SHA"], os.environ["GITHUB_RUN_ATTEMPT"])
        with open(os.environ["GITHUB_ENV"], "a") as stream:
            print("S6_ADMITTED="+os.environ["GITHUB_SHA"],file=stream)
    elif os.environ.get("S6_ADMITTED") != os.environ["GITHUB_SHA"]:
        raise ValueError("Admission closed")
    elif sys.argv[1] in ownership.STEPS:
        ownership.STEPS[sys.argv[1]]("mounted")
    else:
        require(sys.argv[1] in TREES, "Unknown leg")
        run(sys.argv[1])
