"""Shared only by the two disposable diagnostics. Run from the checkout root."""
import hashlib
import json
import math
import os
from pathlib import Path
import re
import subprocess
import time
import datetime

OUT = Path("evidence")
SIM = ("xcrun", "simctl")
LIST = (*SIM, "list", "devices", "-j")
BOOTED_INVENTORY_TIMEOUT = 240
CHROME_TIMEOUT = 120
AFTER_INVENTORY_TIMEOUT = 60
RETRY_LIST_NAMES = frozenset({"cleanup.json"})
RESOLVE = ("../scripts/ci/resolve-ios-simulator.sh", "--udid")
RUNTIME = "com.apple.CoreSimulator.SimRuntime.iOS-27-2"
# r8 L66-73: pin the displayed date and time with one ISO 8601 override in the verified host/simulator zone.
# simctl accepts ISO 8601 only with fractional seconds: run 50698237945 rejected
# "2026-12-18T09:41:00+00:00" as "Invalid, non-ISO date/time string" (exit 22).
STATUS_LOCAL = datetime.datetime(2026, 12, 18, 9, 41)


def status_time():
    offset = STATUS_LOCAL.astimezone().utcoffset()
    require(offset is not None and offset.total_seconds() % 60 == 0, "Unverifiable zone offset")
    minutes = int(offset.total_seconds() // 60)
    sign = "-" if minutes < 0 else "+"
    return STATUS_LOCAL.isoformat(timespec="milliseconds")+f"{sign}{abs(minutes)//60:02d}:{abs(minutes)%60:02d}"


UUID = re.compile(r"[0-9A-Fa-f]{8}-(?:[0-9A-Fa-f]{4}-){3}[0-9A-Fa-f]{12}")


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


def unique(pairs):
    obj = dict(pairs)
    require(len(obj) == len(pairs), "Duplicate JSON key")
    return obj


def digest(raw):
    return hashlib.sha256(raw).hexdigest()


def save(name, data):
    with (OUT/name).open("x") as stream:
        json.dump(data, stream, indent=2, sort_keys=True)
    return digest((OUT/name).read_bytes())


def record(name, args, timeout=20, env=None):
    path = OUT/name
    error_log = OUT/("resolver.log" if args == RESOLVE else name+".stderr")

    def run_once(stdout_path, stderr_path):
        result = dict(argv=list(args), exit=None, timeoutSeconds=timeout)
        error = None
        started = time.monotonic()
        with stdout_path.open("xb") as stdout, stderr_path.open("xb") as stderr:
            try:
                proc = subprocess.run(args, stdout=stdout, stderr=stderr, env=env,
                                      cwd="mobile", timeout=timeout, check=False)
                result["exit"] = proc.returncode
            except (OSError, subprocess.TimeoutExpired, KeyboardInterrupt, SystemExit) as caught:
                result["error"] = str(caught)
                result["errorType"] = type(caught).__name__
                error = caught
            finally:
                stdout.flush()
                result["sha256"] = digest(stdout_path.read_bytes())
                result["elapsedSeconds"] = round(time.monotonic() - started, 3)
        return result, error

    result, error = run_once(path, error_log)
    if (args == LIST and name in RETRY_LIST_NAMES and isinstance(error, subprocess.TimeoutExpired)
            and path.stat().st_size == 0):
        attempt_stdout = OUT/(name+".attempt1.stdout")
        attempt_stderr = OUT/(name+".attempt1.stderr")
        path.rename(attempt_stdout)
        error_log.rename(attempt_stderr)
        save(name+".attempt1.result.json", result)
        retry_result, retry_error = run_once(path, error_log)
        succeeded = retry_error is None and retry_result["exit"] == 0
        save(name+".retry.json", dict(argv=list(args), timeoutSeconds=timeout,
                                      attempts=[result, retry_result],
                                      outcome="succeeded" if succeeded else "failed"))
        result, error = retry_result, retry_error

    if error:
        save(name+".result.json", result)
        raise error

    save(name+".result.json", result)
    return read(name, args)


def read(name, args):
    status = json.loads((OUT/(name+".result.json")).read_bytes(), object_pairs_hook=unique)
    raw = (OUT/name).read_bytes()
    require(set(status) == {"argv", "exit", "sha256", "timeoutSeconds", "elapsedSeconds"},
            f"Invalid command receipt for {name}")
    require(status.get("argv") == list(args) and type(status.get("exit")) is int
            and status["exit"] == 0, f"Failed or changed {name}, exit {status.get('exit')}")
    require(type(status.get("timeoutSeconds")) is int and status["timeoutSeconds"] > 0
            and type(status.get("elapsedSeconds")) in (int, float)
            and math.isfinite(status["elapsedSeconds"]) and status["elapsedSeconds"] >= 0,
            f"Missing or invalid command timing receipt for {name}")
    require(status.get("sha256") == digest(raw), f"Changed command output for {name}")
    if name == "chrome.txt":
        require(status["timeoutSeconds"] == CHROME_TIMEOUT and status["elapsedSeconds"] <= CHROME_TIMEOUT
                and not (OUT/(name+".retry.json")).exists() and not any(OUT.glob(name+".attempt*")),
                "Invalid status bar timing or repeated mutation")
    if args == LIST:
        limit = {"booted.json": BOOTED_INVENTORY_TIMEOUT, "after.json": AFTER_INVENTORY_TIMEOUT}.get(name, 20)
        require(status["timeoutSeconds"] == limit, "Wrong inventory timeout: "+name)
        retry = OUT/(name+".retry.json")
        attempts = {p.name for p in OUT.glob(name+".attempt*")}
        if retry.exists() or attempts:
            require(name in RETRY_LIST_NAMES and retry.is_file() and
                    attempts == {name+".attempt1."+part for part in ("stdout","stderr","result.json")},
                    "Unexpected inventory retry: "+name)
            first = json.loads((OUT/(name+".attempt1.result.json")).read_bytes(), object_pairs_hook=unique)
            require(isinstance(first, dict) and set(first) == set(status) | {"error", "errorType"}
                    and isinstance(first["error"], str) and first["error"].strip()
                    and type(first["elapsedSeconds"]) in (int, float)
                    and math.isfinite(first["elapsedSeconds"]) and first["elapsedSeconds"] >= 0
                    and type(first["timeoutSeconds"]) is int and first["timeoutSeconds"] == 20
                    and first["argv"] == list(LIST) and first["exit"] is None
                    and first["errorType"] == "TimeoutExpired" and first["sha256"] == digest(b"")
                    and not (OUT/(name+".attempt1.stdout")).read_bytes(), "Invalid initial cleanup timeout")
            # JSON types matter: Python equality alone accepts false in place of exit 0.
            actual = json.loads(retry.read_bytes(), object_pairs_hook=unique)
            expected = dict(argv=list(LIST), timeoutSeconds=20, attempts=[first,status], outcome="succeeded")
            require(json.dumps(actual,sort_keys=True,allow_nan=False) == json.dumps(expected,sort_keys=True),
                    "Inconsistent cleanup retry")
    return raw


def single(raw):
    value = raw.decode("ascii").removesuffix("\n")
    require(UUID.fullmatch(value), "Expected exactly one canonical device UUID")
    return value


def inventory(raw, required):
    groups = json.loads(raw, object_pairs_hook=unique)["devices"]
    require(isinstance(groups, dict) and required <= groups.keys(), "Incomplete runtime inventory")
    found = {}
    for runtime, devices in groups.items():
        require(runtime and isinstance(devices, list), "Malformed device inventory")
        for device in devices:
            uid = device["udid"]
            require(UUID.fullmatch(uid) and uid.upper() not in found, "Invalid or duplicate device UUID")
            require(all(isinstance(device[k], str) and device[k].strip()
                        for k in ("name", "deviceTypeIdentifier", "state"))
                    and type(device["isAvailable"]) is bool, "Incomplete device record")
            found[uid.upper()] = (runtime, device["deviceTypeIdentifier"], device["name"],
                                  device["state"], device["isAvailable"])
    require(found, "Empty device inventory")
    return found


def plan(kind, capture=False):
    env = os.environ
    run, family = env["GITHUB_RUN_ID"], env["IOS_SIMULATOR_DEVICE_FAMILY"]
    require(run.isdecimal() and env["GITHUB_RUN_ATTEMPT"] == "1" and env["RUNTIME"] == RUNTIME,
            "Wrong run or runtime")
    phone = {"mounted": "17", "direct": "15"}[kind]
    model, suffix = {"iPhone": ("iPhone "+phone, "iPhone-"+phone),
                     "iPad": ("iPad Pro 13-inch (M5)", "iPad-Pro-13-inch-M5-12GB")}[family]
    device_type = "com.apple.CoreSimulator.SimDeviceType." + suffix
    require((model, device_type) == (env["MODEL"], env["DEVICE_TYPE"]), "Wrong matrix destination")
    get = record if capture else read
    runtimes = json.loads(get("runtimes.json", (*SIM, "list", "runtimes", "-j")),
                          object_pairs_hook=unique)["runtimes"]
    ids = {row["identifier"] for row in runtimes}
    require(len(ids) == len(runtimes) and RUNTIME in ids, "Missing or duplicate runtime")
    runtime, = [row for row in runtimes if row["identifier"] == RUNTIME]
    require(runtime["isAvailable"] is True and runtime["version"] == "27.2"
            and runtime["buildversion"] == "24B8117", "Unapproved runtime")
    types = json.loads(get("types.json", (*SIM, "list", "devicetypes", "-j")),
                       object_pairs_hook=unique)["devicetypes"]
    match, = [t for t in types if t["identifier"] == device_type
              or (t["productFamily"], t["name"]) == (family, model)]
    require((match["identifier"], match["productFamily"], match["name"]) ==
            (device_type, family, model), "Wrong device type")
    lane = env.get("KIT_LANE", "")
    require(lane == "" or re.fullmatch(r"[a-z]+(?:-[a-z]+)*", lane), "Invalid lane")
    name = f"{model} {kind}-{lane+'-' if lane else ''}{run}"
    raw = get("before.json", LIST)
    before = inventory(raw, ids)
    require(not any(row[2] == name for row in before.values()), "Device name already exists")
    info = dict(run=run, head=env["GITHUB_SHA"], family=family, name=name, type=device_type,
                runtime=RUNTIME, build="24B8117", before=digest(raw))
    return info, before, ids


def create_args(info):
    return (*SIM, "create", info["name"], info["type"], info["runtime"])


def preserved(before, current, stage):
    # Availability can change with runtime profile discovery, even on unrelated platforms.
    return dict(stage=stage, lost=sorted(before.keys()-current.keys()),
                added=sorted(current.keys()-before.keys()),
                changed=sorted(k for k in before.keys() & current.keys() if before[k][:4] != current[k][:4]),
                availabilityChanged=sorted(k for k in before.keys() & current.keys() if before[k][4] != current[k][4]))


def inspect_device(context, stage, states, get=record):
    info, before, ids = context
    if get is record and stage in ("booted", "after"):
        timeout = BOOTED_INVENTORY_TIMEOUT if stage=="booted" else AFTER_INVENTORY_TIMEOUT
        raw = get(stage+".json", LIST, timeout=timeout)
    else:
        raw = get(stage+".json", LIST)
    try:
        rows = inventory(raw, ids)
    except (ValueError, TypeError, KeyError) as error:
        if get is record and states:
            save("identity-conflict.json", dict(stage=stage, error=str(error)))
        raise
    row = rows.pop(info["udid"].upper(), None)
    diff = preserved(before, rows, stage)
    matches = bool(row and row[:3] == (RUNTIME, info["type"], info["name"])
                   and all(r[2] != info["name"] for r in rows.values()))
    drift = any(diff[k] for k in ("lost", "added", "changed"))
    if get is record:
        save(stage+".comparison.json", dict(diff, target=row, identityMatches=matches))
        if states and (not matches or drift):
            save("identity-conflict.json", dict(stage=stage, target=row))
    require(not drift, stage+": unrelated device drift")
    if not states:
        require(row is None, "Created device still present after delete")
        return
    require(matches and row[3] in states and row[4],
            stage+": missing, ambiguous, unavailable or mismatched device")
    return row[3]


def create(kind):
    context = plan(kind, capture=True)
    info, before, _ = context
    uid = single(record("created.txt", create_args(info), 60))
    require(uid.upper() not in before, "Create returned a pre-existing UUID")
    info["udid"] = uid
    # Do not wait for the resolver to publish the recovery evidence. It may fail
    # or return a different device. A claim alone never permits a mutation.
    claim = save("recovery.json", info)
    with open(os.environ["GITHUB_ENV"], "a") as stream:
        print("DEVICE_CLAIM="+claim, file=stream)
    inspect_device(context, "devices", {"Shutdown"})
    env = dict(os.environ, IOS_SIMULATOR_DEVICE_PREFIX=info["name"],
               IOS_SIMULATOR_DEVICE_PREFERENCE=info["name"])
    del env["GITHUB_ENV"]
    require(single(record("selected.txt", RESOLVE, 60, env)) == uid, "Resolver selected another device")
    with open(os.environ["GITHUB_ENV"], "a") as stream:
        print("SIMULATOR_UDID="+uid, "SIMULATOR_FAMILY="+info["family"],
              "SIMULATOR_NAME="+info["name"], "SIMULATOR_RUNTIME=iOS 27.2", sep="\n", file=stream)


def recover(kind):
    require(not (OUT/"identity-conflict.json").exists(), "Earlier inventory contradicted ownership")
    context = plan(kind)
    info, before, _ = context
    uid = single(read("created.txt", create_args(info)))
    info["udid"] = uid
    claim = (OUT/"recovery.json").read_bytes()
    require(digest(claim) == os.environ["DEVICE_CLAIM"] and json.loads(claim, object_pairs_hook=unique) == info
            and uid.upper() not in before, "Untrusted creation receipt")
    return context


def destination(kind, stage):
    context = recover(kind)
    info = context[0]
    uid = info["udid"]
    inspect_device(context, "devices", {"Shutdown"}, read)
    require(single(read("selected.txt", RESOLVE)) == uid == os.environ["SIMULATOR_UDID"]
            and os.environ["SIMULATOR_FAMILY"] == info["family"]
            and os.environ["SIMULATOR_NAME"] == info["name"]
            and os.environ["SIMULATOR_RUNTIME"] == "iOS 27.2", "Selection changed")
    if stage == "preboot":
        states = {"Shutdown"}
    elif kind == "direct" and stage.endswith("-test"):
        # An implicit reboot would lose the catalog status bar override.
        states = {"Booted"}
    else:
        states = {"Booted", "Shutdown"}
    inspect_device(context, stage, states)
    return context


def boot(kind):
    deadline = time.monotonic() + 1200
    context = destination(kind, "preboot")
    uid = context[0]["udid"]
    record("boot.txt", (*SIM, "boot", uid), 1200)
    record("bootstatus.txt", (*SIM, "bootstatus", uid), 1200)
    inspect_device(context, "booted", {"Booted"})
    if kind == "direct":
        require(deadline - time.monotonic() >= CHROME_TIMEOUT, "Insufficient boot budget for status bar")
        when = status_time()
        save("zone.json", dict(source="host local zone (simulator inherits it)", tz=os.environ.get("TZ"),
                               tzname=list(time.tzname), localtime=os.path.realpath("/etc/localtime"),
                               statusTime=when, recordedAt=datetime.datetime.now().astimezone().isoformat()))
        record("chrome.txt", (*SIM, "status_bar", uid, "override", "--time", when, "--dataNetwork",
                              "wifi", "--wifiMode", "active", "--wifiBars", "3", "--batteryState",
                              "charged", "--batteryLevel", "100"), CHROME_TIMEOUT)
        require(time.monotonic() <= deadline, "Boot budget exceeded")


def cleanup(kind):
    if not (OUT/"recovery.json").exists():
        require(not (OUT/"created.txt").exists(), "Unverified create; no device touched by cleanup")
        print("No create attempted")
        return
    context = recover(kind)
    uid = context[0]["udid"]
    # A failed initial list can be recovered from a fresh full inventory. A
    # successful list that contradicts ownership must not be disregarded.
    status = OUT/"devices.json.result.json"
    if status.exists() and json.loads(status.read_bytes(), object_pairs_hook=unique)["exit"] == 0:
        inspect_device(context, "devices", {"Shutdown"}, read)
    state = inspect_device(context, "cleanup", {"Booted", "Shutdown"})
    if state == "Booted":
        record("shutdown.txt", (*SIM, "shutdown", uid), 45)
        inspect_device(context, "stopped", {"Shutdown"})
    try:
        record("delete.txt", (*SIM, "delete", uid), 45)
    finally:
        inspect_device(context, "after", set())
    print("Verified deletion and unrelated identities/states:", uid)


STEPS = {"create": create, "boot": boot, "cleanup": cleanup}
