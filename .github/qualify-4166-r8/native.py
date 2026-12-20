import json
from pathlib import Path
import runpy
import struct
import subprocess
import xml.etree.ElementTree as ET
import zlib
import ownership
from ownership import require

FAMILIES = {"iPhone":"iPhone 15", "iPad":"iPad Pro 13-inch (M5)"}
SCREENS = {"iPhone":(2556,1178), "iPad":(2752,2064)}
PLANS = {"regular": "PrintFarmer"}
LIMIT = 900


def verify_native(leg, out, family, device, code, selector):
    def read(file):
        return json.loads((out/file).read_bytes(), object_pairs_hook=ownership.unique)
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
    expected = [selector+"()"]
    attempt, = timing["attempt_results"]
    require(not events.partial_line and not events.active and events.invocation_started == events.invocation_finished
            == events.action_started == events.action_finished == 1, "Incomplete event stream")
    require(not events.unclassified_issues, "Unclassified XCTest issues")
    require(not events.failure_issues, "XCTest reported failures: "+str(len(events.failure_issues)))
    require(code == timing["exit_code"] == attempt["exit_code"] == attempt["xcodebuild_exit_code"] == 0
            and timing["xcodebuild_exit_codes"] == [0] and attempt["attempt"] == timing["max_attempts_per_test"] == 1
            and attempt["tests"]==events.tests
            and sorted((t["identifier"],t["status"]) for t in events.tests)==[(n,"Success") for n in expected]
            and timing["tests"]==[dict(t,attempt=1) for t in events.tests]
            and timing["attempts_by_test"]=={t["identifier"]:[t] for t in timing["tests"]}
            and attempt["stream_error"] is timing["stream_error"] is attempt["termination_reason"] is timing["termination_reason"] is None
            and attempt["invocation_budget_seconds"]==timing["invocation_budget_seconds"]==LIMIT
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


def exif_orientation(data):
    require(len(data) >= 8 and data[:2] in (b"II", b"MM"), "Invalid EXIF byte order")
    order = "<" if data[:2] == b"II" else ">"
    magic, offset = struct.unpack_from(order+"HI", data, 2)
    require(magic == 42, "Invalid TIFF header")

    def directory(start, minimum, types):
        require(minimum <= start <= len(data)-6 and start % 2 == 0, "Invalid EXIF directory offset")
        count, = struct.unpack_from(order+"H", data, start)
        end = start + 2 + 12*count
        require(count and end+4 <= len(data) and data[end:end+4] == bytes(4), "Invalid or chained EXIF directory")
        entries = {}
        for pos in range(start+2, end, 12):
            tag, kind, size, value = struct.unpack_from(order+"HHII", data, pos)
            require(tag not in entries and types.get(tag) == kind and size, "Duplicate or invalid EXIF entry")
            length = size * {2:1, 3:2, 4:4, 7:1}[kind]
            if length > 4:
                require(end+4 <= value <= len(data)-length, "Invalid EXIF value offset")
            entries[tag] = (kind, size, value, pos+8)
        return entries, end+4

    # Only the primary IFD describes the screen. Never follow a thumbnail or a second orientation.
    fields, end = directory(offset, 8, {0x010E:2, 0x0112:3, 0x8769:4})
    if 0x8769 in fields:
        _, count, child, _ = fields[0x8769]
        require(count == 1, "Invalid ExifIFD pointer")
        directory(child, end, {0x9286:7, 0xA002:4, 0xA003:4})
    if 0x0112 not in fields:
        return None
    kind, count, _, pos = fields[0x0112]
    require((kind,count) == (3,1) and data[pos+2:pos+4] == bytes(2), "Invalid EXIF Orientation")
    return struct.unpack_from(order+"H", data, pos)[0]


def landscape_png(data, family):
    require(data[:16] == b"\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR" and len(data) >= 45,
            "Missing PNG header")
    width, height, depth, color, compression, filtering, interlace = struct.unpack(">IIBBBBB", data[16:29])
    stored = (width,height)
    require(stored in (SCREENS[family], SCREENS[family][::-1]), "Unexpected screenshot dimensions")
    require(depth == 8 and color in (2,6) and compression == filtering == interlace == 0,
            "Unsupported screenshot encoding")
    pos, payload = 8, bytearray()
    seen_data = seen_exif = False
    orientation = None
    xmp = []
    while pos < len(data):
        size = int.from_bytes(data[pos:pos+4], "big")
        end = pos + 8 + size
        kind = data[pos+4:pos+8]
        require(end+4 <= len(data) and zlib.crc32(data[pos+4:end]) == int.from_bytes(data[end:end+4], "big"),
                "Incomplete screenshot")
        require(kind != b"IHDR" or pos == 8, "Repeated header")
        if kind == b"eXIf":
            require(not seen_exif and not seen_data, "Repeated or late eXIf")
            seen_exif = True
            orientation = exif_orientation(data[pos+8:end])
        if kind == b"iTXt" and data[pos+8:end].startswith(b"XML:com.adobe.xmp\0"):
            # XCTest also writes XMP. It may corroborate EXIF, never replace it.
            chunk = data[pos+8:end]
            require(chunk.startswith(b"XML:com.adobe.xmp\0\0\0\0\0"), "Unexpected XMP encoding")
            try:
                root = ET.fromstring(chunk.split(b"\0",5)[5])
            except ET.ParseError as error:
                raise ValueError("Invalid screenshot XMP") from error
            key = "{http://ns.adobe.com/tiff/1.0/}Orientation"
            xmp.extend(node.text for node in root.iter(key))
            xmp.extend(node.attrib[key] for node in root.iter() if key in node.attrib)
        if kind == b"IDAT":
            seen_data = True
            payload.extend(data[pos+8:end])
        if kind == b"IEND":
            require(size == 0 and end+4 == len(data) and payload, "Malformed final chunk")
            require(orientation in (None,1) if stored == SCREENS[family] else orientation == 8,
                    "Unexpected landscapeLeft orientation")
            require(not xmp or xmp == [str(orientation or 1)], "Conflicting screenshot XMP")
            stride = width*(3 if color==2 else 4)+1
            decoder = zlib.decompressobj()
            try:
                pixels = decoder.decompress(payload, stride*height+1)
            except zlib.error as error:
                raise ValueError("Invalid PNG data") from error
            require(decoder.eof and not decoder.unused_data and len(pixels)==stride*height
                    and max(pixels[::stride])<=4, "Invalid PNG scanlines")
            return stored[::-1] if orientation == 8 else stored
        pos = end + 4
    raise ValueError("Missing PNG end")


def args_for(plan,device):
    return ["-project","PrintFarmer.xcodeproj","-scheme","PrintFarmer","-testPlan",plan,
            "-configuration","Debug","-destination","platform=iOS Simulator,id="+device,
            "-derivedDataPath","build","-clonedSourcePackagesDirPath","build/SourcePackages",
            "-sdk","iphonesimulator27.2"]


def export_bundle(mobile, out, bundle):
    # Export attachments even for a failed session or an unreadable results summary.
    exports = {}
    for name in ("attachments","summary","tests"):
        args = (["export","attachments","--output-path",str(out/"exports")] if name=="attachments"
                else ["get","test-results",name])
        with (out/(name+".json")).open("xb") as log, (out/(name+".stderr")).open("xb") as errors:
            try:
                exports[name] = subprocess.run(["xcrun","xcresulttool",*args,"--path",bundle],
                    cwd=mobile,stdout=log,stderr=errors,timeout=180 if name=="attachments" else 60).returncode
            except subprocess.TimeoutExpired:
                exports[name] = "timeout"
        (out/"export-status.json").write_text(json.dumps(exports))
    require(all(status==0 for status in exports.values()), "Incomplete xcresult exports")


