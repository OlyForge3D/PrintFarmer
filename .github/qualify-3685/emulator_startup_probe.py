#!/usr/bin/env python3
"""Temporary #3685 qualification probe; never part of PR #4087.

Reproduces the live-sensor harness up to its Moonraker emulator readiness check
by calling the real mobile/scripts/run-live-sensor-e2e.py main() (same
environment, preflight, API and emulator builds, isolated simulator,
build-for-testing, first boot, LocalBackend launch and 90 s wait_http). Only
instrumentation wraps those functions; the probe stops before the API starts
and the harness's own finally block performs cleanup.

Cycle 1 is the cold reproduction (first emulator execution on the runner).
Later cycles repeat the harness warm; an idle launch without a simulator runs
last so it cannot pre-warm the comparison. Spawn, post-spawn readiness and each
cleanup action are reported separately. Observation runs on its own threads so
harness polling is never blocked, and sample(1) runs only after the harness's
own deadline has expired. A run that does not reproduce the stall is
inconclusive, not a clearance. Run from mobile/, as the live workflow does.
"""

import argparse
import importlib.util
import json
import os
import signal
import socket
import subprocess
import sys
import threading
import time
import traceback
import urllib.error
import urllib.request
from pathlib import Path

READY_SUFFIX = "/__emulator/printer"
KNOWN_DIFFERENCES = [
    "Separate runner VM and time on the same xcode-27 label; runner image version is recorded per run.",
    "The probe job adds a provenance step (scratch git worktree apply) before the harness preamble.",
    "Instrumentation: a 2 s host sampler (ps, vm_stat, sysctl), a 0.1 s log/process observer, ps/lsof snapshots "
    "at 30 s and 60 s post-spawn, and PROBE marker lines; sample(1) runs only after the 90 s window, so "
    "post-window timings may be perturbed.",
    "The harness is stopped at the emulator readiness check; the API is never started, as in the failed run.",
    "The inherited environment also carries the qualification workflow's variables (patch digests and paths).",
    "Only cycle 1 matches the failed run's cold state; later cycles rebuild incrementally and relaunch a "
    "previously executed emulator.",
]


class ProbeStop(Exception):
    """Raised from the wrapped wait_http to stop the harness before the API starts."""


def clock():
    return {"wall": round(time.time(), 3), "mono": round(time.monotonic(), 3)}


def since(start, mark):
    if start is None or mark is None:
        return None
    return {"wall": round(mark["wall"] - start["wall"], 3), "mono": round(mark["mono"] - start["mono"], 3)}


def marker(label, **details):
    record = {"probe": label, **clock(), **details}
    print("PROBE " + json.dumps(record), flush=True)
    return record


def capture(command, path, timeout):
    try:
        completed = subprocess.run(command, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                                   timeout=timeout)
        text, code = completed.stdout, completed.returncode
    except (OSError, subprocess.SubprocessError) as error:
        text, code = repr(error), None
    with path.open("a", encoding="utf-8") as handle:
        handle.write(f"$ {' '.join(command)}  # {json.dumps(clock())} exit={code}\n{text}\n")
    return code


def log_state(path):
    try:
        return {"present": True, "bytes": Path(path).stat().st_size}
    except FileNotFoundError:
        return {"present": False, "bytes": None}
    except OSError as error:
        return {"present": None, "bytes": None, "error": repr(error)}


def port_open(port):
    with socket.socket() as sock:
        sock.settimeout(0.5)
        return sock.connect_ex(("127.0.0.1", port)) == 0


def ready(url):
    try:
        with urllib.request.urlopen(url, timeout=2) as response:
            return 200 <= response.status < 300
    except (OSError, urllib.error.URLError):
        return False


class HostSampler(threading.Thread):
    def __init__(self, path, interval=2.0):
        super().__init__(daemon=True)
        self.path = path
        self.interval = interval
        self.finished = threading.Event()
        self.phase = "setup"

    def snapshot(self):
        record = {"phase": self.phase, **clock(), "load": os.getloadavg()}
        try:
            vm = {}
            for line in subprocess.run(["vm_stat"], capture_output=True, text=True, timeout=5).stdout.splitlines()[1:]:
                name, _, value = line.partition(":")
                value = value.strip().rstrip(".")
                if value.isdigit():
                    vm[name.strip()] = int(value)
            record["vm"] = vm
            record["swap"] = subprocess.run(["sysctl", "-n", "vm.swapusage"], capture_output=True, text=True,
                                            timeout=5).stdout.strip()
            record["memorystatusLevel"] = subprocess.run(["sysctl", "-n", "kern.memorystatus_level"],
                                                         capture_output=True, text=True, timeout=5).stdout.strip()
            record["top"] = subprocess.run(["ps", "-A", "-r", "-o", "pcpu=,rss=,pid=,comm="], capture_output=True,
                                           text=True, timeout=5).stdout.splitlines()[:8]
        except (OSError, subprocess.SubprocessError) as error:
            record["error"] = repr(error)
        return record

    def run(self):
        with self.path.open("a", encoding="utf-8") as out:
            while not self.finished.is_set():
                out.write(json.dumps(self.snapshot()) + "\n")
                out.flush()
                self.finished.wait(self.interval)


class Observer(threading.Thread):
    """Watches the emulator log and process without touching the harness's polling."""

    def __init__(self, process, log_path, out_dir, label, spawned, snapshot_seconds):
        super().__init__(daemon=True)
        self.snapshot_seconds = list(snapshot_seconds)
        self.process = process
        self.log_path = log_path
        self.out_dir = out_dir
        self.label = label
        self.spawned = spawned
        self.finished = threading.Event()
        self.ready_seen = threading.Event()
        self.first_output = None
        self.exited = None
        self.log_sizes = []
        self.snapshot_threads = []

    def run(self):
        snapshots = self.snapshot_seconds
        last_size = 0
        while not self.finished.is_set():
            now = clock()
            try:
                size = self.log_path.stat().st_size
            except OSError:
                size = 0
            if size != last_size:
                last_size = size
                self.log_sizes.append({"at": since(self.spawned, now), "bytes": size})
                if self.first_output is None and size > 0:
                    self.first_output = now
            # Read returncode only: a concurrent poll() could make the harness's own poll() miss an exit.
            if self.exited is None and self.process.returncode is not None:
                self.exited = {**now, "code": self.process.returncode}
            if snapshots and now["mono"] - self.spawned["mono"] >= snapshots[0]:
                at = snapshots.pop(0)
                if self.exited is None and not self.ready_seen.is_set():
                    snapshot = threading.Thread(target=self.process_snapshot, args=(f"{int(at)}s",), daemon=True)
                    snapshot.start()
                    self.snapshot_threads.append(snapshot)
            self.finished.wait(0.1)

    def process_snapshot(self, tag):
        path = self.out_dir / f"{self.label}.process-{tag}.txt"
        pid = str(self.process.pid)
        capture(["ps", "-o", "pid,ppid,pgid,stat,wchan,etime,time,pcpu,rss,command", "-p", pid], path, 10)
        capture(["ps", "-M", "-p", pid], path, 10)
        capture(["lsof", "-n", "-P", "-p", pid], path, 20)


class Probe:
    def __init__(self, harness, out, observe_seconds, snapshot_seconds=(30.0, 60.0), sampler_join_seconds=180.0):
        self.harness = harness
        self.out = out
        self.observe_seconds = observe_seconds
        self.sampler_join_seconds = sampler_join_seconds
        self.snapshot_seconds = snapshot_seconds
        self.cycle = None
        self.abort = None
        self.last_env = None
        self.active_sampler = None
        self.sampler = HostSampler(out / "host-samples.jsonl")
        self.original = {name: getattr(harness, name) for name in (
            "run_logged", "wait_http", "create_isolated_simulator", "delete_isolated_simulator", "LocalBackend")}
        self.moonraker_port = harness.loopback_port("PRINTFARM_SENSOR_E2E_MOONRAKER_URL", harness.MOONRAKER_URL)
        self.install()

    def install(self):
        probe = self
        original_backend = self.original["LocalBackend"]

        class ObservedBackend(original_backend):
            def __init__(self, command, cwd, env, log_path):
                super().__init__(command, cwd, env, log_path)
                self.observed = log_path.name == "moonraker.log"
                if self.observed:
                    probe.last_env = env
                    probe.cycle["runDir"] = str(log_path.parent)
                    probe.cycle["emulatorCommand"] = [str(part) for part in command]
                    probe.cycle["emulatorCwd"] = str(cwd)

            def start(self):
                if not self.observed:
                    return super().start()
                begin = marker("spawn-begin", cycle=probe.cycle["label"])
                super().start()
                end = marker("spawn-end", cycle=probe.cycle["label"], pid=self.process.pid)
                probe.cycle["spawn"] = {"begin": begin, "end": end, "seconds": since(begin, end), "pid": self.process.pid}
                return None

            def stop(self):
                process = self.process
                if not self.observed or process is None:
                    return super().stop()
                record = {"aliveAtStop": process.poll() is None}
                sampling = probe.sampler_running()
                begin = marker("emulator-stop-begin", cycle=probe.cycle["label"])
                try:
                    super().stop()
                finally:
                    end = marker("emulator-stop-end", cycle=probe.cycle["label"])
                    record.update({"seconds": since(begin, end), "returncode": process.returncode,
                                   "killed": process.returncode == -signal.SIGKILL,
                                   "perturbedBySample": sampling or probe.sampler_running()})
                    record["groupSurvivors"] = probe.reap_group(process.pid)
                    record["portRelease"] = probe.await_port_release()
                    probe.cycle["emulatorStop"] = record
                return None

        def run_logged(command, cwd, env, log_path, display_command=None, *, timeout=None):
            step = {"log": Path(log_path).name, "begin": marker("step-begin", log=Path(log_path).name)}
            try:
                return probe.original["run_logged"](command, cwd, env, log_path, display_command, timeout=timeout)
            finally:
                step["end"] = marker("step-end", log=step["log"])
                step["seconds"] = since(step["begin"], step["end"])
                probe.cycle["steps"].append(step)

        def create_isolated_simulator(*args):
            begin = clock()
            udid = probe.original["create_isolated_simulator"](*args)
            probe.cycle["simulator"] = {"udid": udid, "createSeconds": since(begin, clock())}
            return udid

        def delete_isolated_simulator(simulator_udid, run_dir):
            # Same commands, log and failure rule as the harness, timed per action.
            record = probe.cycle.setdefault("simulatorCleanup", {})
            log_path = run_dir / "isolated-simulator-cleanup.log"
            with log_path.open("w", encoding="utf-8") as log:
                for action in ("shutdown", "delete"):
                    command = ["xcrun", "simctl", action, simulator_udid]
                    begin = marker(f"simulator-{action}-begin", cycle=probe.cycle["label"])
                    result = subprocess.run(command, env=os.environ.copy(), capture_output=True, text=True)
                    end = marker(f"simulator-{action}-end", cycle=probe.cycle["label"], code=result.returncode)
                    log.write(f"$ {' '.join(command)}\n{result.stdout}{result.stderr}")
                    record[action] = {"seconds": since(begin, end), "returncode": result.returncode}
                    if action == "delete" and result.returncode:
                        probe.abort = f"simulator {simulator_udid} was not deleted; see {log_path}"
                        raise RuntimeError(
                            f"Could not delete the isolated simulator {simulator_udid}; see {log_path}"
                        )

        def wait_http(url, process, log_path, timeout=90):
            if not url.endswith(READY_SUFFIX):
                raise ProbeStop(f"probe stops before waiting on {url}")
            probe.observe(url, process, log_path, timeout)
            raise ProbeStop("stopped at the emulator readiness check; the API is never started")

        self.harness.LocalBackend = ObservedBackend
        self.harness.run_logged = run_logged
        self.harness.create_isolated_simulator = create_isolated_simulator
        self.harness.delete_isolated_simulator = delete_isolated_simulator
        self.harness.wait_http = wait_http

    def reap_group(self, pgid):
        # start_new_session=True makes the emulator its own process-group leader.
        try:
            os.killpg(pgid, 0)
        except ProcessLookupError:
            return False
        except PermissionError:
            return "unknown"
        try:
            os.killpg(pgid, signal.SIGKILL)
        except ProcessLookupError:
            return False
        return True

    def sampler_running(self):
        return self.active_sampler is not None and self.active_sampler.is_alive()

    def await_port_release(self, seconds=30.0):
        begin = time.monotonic()
        while time.monotonic() - begin < seconds:
            if not port_open(self.moonraker_port):
                return {"released": True, "seconds": round(time.monotonic() - begin, 3)}
            time.sleep(0.25)
        self.abort = f"127.0.0.1:{self.moonraker_port} still accepts connections after the emulator stopped"
        return {"released": False, "seconds": seconds}

    def observe(self, url, process, log_path, timeout):
        cycle = self.cycle
        spawned = cycle["spawn"]["end"]
        label = cycle["label"]
        self.sampler.phase = f"{label}-window"
        observer = Observer(process, Path(log_path), self.out, label, spawned, self.snapshot_seconds)
        observer.start()
        window = {"timeoutSeconds": timeout, "begin": marker("window-begin", cycle=label)}
        cycle["window"] = window
        sampler_thread = None
        try:
            try:
                self.original["wait_http"](url, process, log_path, timeout)
                window["outcome"] = "ready"
                observer.ready_seen.set()
            except RuntimeError as error:
                window["outcome"] = "exited" if "exited" in str(error) else "timeout"
                window["error"] = str(error)
            # Read synchronously as the harness deadline resolves, before any post-window sampling.
            window["atDeadline"] = {**clock(), "log": log_state(log_path), "alive": process.poll() is None}
            window["end"] = marker("window-end", cycle=label, outcome=window["outcome"])
            window["postSpawn"] = since(spawned, window["end"])
            window["deadlineAfterSpawn"] = since(spawned, window["begin"])
            if window["outcome"] == "timeout":
                self.sampler.phase = f"{label}-after-window"
                sampler_thread = threading.Thread(target=self.sample_stalled, args=(process, label), daemon=True)
                self.active_sampler = sampler_thread
                sampler_thread.start()
                after = {"outcome": "still-not-ready"}
                while time.monotonic() - spawned["mono"] < self.observe_seconds:
                    if process.poll() is not None:
                        after = {"outcome": "exited", "code": process.returncode}
                        break
                    if ready(url):
                        after = {"outcome": "ready", "perturbedBySample": True}
                        observer.ready_seen.set()
                        break
                    time.sleep(0.25)
                after["at"] = since(spawned, clock())
                cycle["afterWindow"] = after
        finally:
            observer.finished.set()
            observer.join(timeout=10)
            for snapshot in observer.snapshot_threads:
                snapshot.join(timeout=30)
            if sampler_thread is not None:
                # Worst case is about 150 s (ps 10, lsof 20, sample 60, sudo sample 60).
                sampler_thread.join(timeout=self.sampler_join_seconds)
                cycle["samplerStillRunning"] = sampler_thread.is_alive()
                if sampler_thread.is_alive():
                    self.abort = self.abort or (
                        f"{label}: post-window sampler still running after {self.sampler_join_seconds:g} s"
                    )
            cycle["firstOutput"] = since(spawned, observer.first_output)
            end_log = log_state(log_path)
            log_bytes = end_log["bytes"]
            cycle["logAtObservationEnd"] = end_log
            if observer.first_output is None and log_bytes:
                # Written between the observer's last 0.1 s poll and the end of observation.
                cycle["firstOutputUpperBound"] = since(spawned, clock())
            cycle["exitedDuringObservation"] = (
                None if observer.exited is None else {**since(spawned, observer.exited), "code": observer.exited["code"]}
            )
            cycle["logSizes"] = observer.log_sizes[:50]
            self.sampler.phase = f"{label}-cleanup"

    def sample_stalled(self, process, label):
        path = self.out / f"{label}.sample.txt"
        report = self.out / f"{label}.process-after-window.txt"
        pid = str(process.pid)
        capture(["ps", "-o", "pid,ppid,pgid,stat,wchan,etime,time,pcpu,rss,command", "-p", pid], report, 10)
        capture(["lsof", "-n", "-P", "-p", pid], report, 20)
        if capture(["sample", pid, "5", "-file", str(path)], report, 60) != 0:
            capture(["sudo", "-n", "sample", pid, "5", "-file", str(path)], report, 60)

    def new_cycle(self, label, kind):
        self.cycle = {"label": label, "kind": kind, "steps": [], "begin": clock(),
                      "image": {"os": os.environ.get("ImageOS"), "version": os.environ.get("ImageVersion")}}
        self.sampler.phase = label
        return self.cycle

    def run_harness_cycle(self, label, kind):
        cycle = self.new_cycle(label, kind)
        marker("cycle-begin", cycle=label, kind=kind)
        try:
            self.harness.main(["--proof", "backend-ui"])
            cycle["result"] = "harness-returned-unexpectedly"
            self.abort = self.abort or "harness main() returned without reaching the readiness check"
        except ProbeStop as stop:
            cycle["result"] = "stopped-before-api"
            cycle["stop"] = str(stop)
        except Exception as error:  # noqa: BLE001 - evidence collection must record every failure
            cycle["result"] = "error"
            cycle["error"] = "".join(traceback.format_exception(type(error), error, error.__traceback__))[-4000:]
            self.abort = self.abort or f"{label}: {error!r}"
        udid = cycle.get("simulator", {}).get("udid")
        if udid:
            listed = subprocess.run(["xcrun", "simctl", "list", "devices", "-j"], capture_output=True, text=True)
            leaked = listed.returncode != 0 or udid in listed.stdout
            cycle["simulatorAbsentAfterCleanup"] = not leaked
            if leaked:
                self.abort = self.abort or f"{label}: simulator {udid} still listed after cleanup"
        cycle["end"] = marker("cycle-end", cycle=label, result=cycle["result"])
        return cycle

    def run_idle(self, label):
        cycle = self.new_cycle(label, "idle launch, no simulator activity, after all harness cycles")
        marker("cycle-begin", cycle=label, kind=cycle["kind"])
        command = [str(part) for part in self.previous_command]
        try:
            self.harness.ensure_port_free(self.moonraker_port)
            run_dir = self.out / label
            run_dir.mkdir(parents=True, exist_ok=True)
            backend = self.harness.LocalBackend(command, Path(self.previous_cwd), self.last_env,
                                                run_dir / "moonraker.log")
            try:
                backend.start()
                self.harness.wait_http(f"{self.harness.MOONRAKER_URL}{READY_SUFFIX}", backend.process,
                                       backend.log_path)
            finally:
                backend.close()
        except ProbeStop:
            cycle["result"] = "observed"
        except Exception as error:  # noqa: BLE001
            cycle["result"] = "error"
            cycle["error"] = "".join(traceback.format_exception(type(error), error, error.__traceback__))[-4000:]
            self.abort = self.abort or f"{label}: {error!r}"
        cycle["end"] = marker("cycle-end", cycle=label, result=cycle.get("result"))
        return cycle


def classify(item):
    window = item.get("window")
    if not window:
        return {"label": item["label"], "outcome": item.get("result")}
    outcome = window.get("outcome")
    at_deadline = window.get("atDeadline") or {}
    log = at_deadline.get("log") or {}
    # Silence needs a successful stat of the expected log showing exactly zero bytes.
    silent = (log["bytes"] == 0) if log.get("present") is True and isinstance(log.get("bytes"), int) else None
    alive = at_deadline.get("alive")
    exited = item.get("exitedDuringObservation") or {}
    post_spawn = window.get("postSpawn") or {}
    if "mono" in exited and ("mono" not in post_spawn or exited["mono"] <= post_spawn["mono"]):
        alive = False
    return {
        "label": item["label"],
        "outcome": outcome,
        "silentAtDeadline": silent,
        "aliveAtDeadline": alive,
        # Job 153937485039: the 90 s deadline expired while the emulator was alive and had written nothing.
        "matchesFailedRun": outcome == "timeout" and silent is True and alive is True,
        "afterWindow": (item.get("afterWindow") or {}).get("outcome"),
    }


def verdict(results):
    runs = [classify(item) for item in results]
    cold = next((run for run in runs if run["label"] == "cycle-1-cold"), None)
    controls = [run for run in runs if run["label"] != "cycle-1-cold"]
    cold_match = bool(cold and cold.get("matchesFailedRun"))
    control_matches = [run["label"] for run in controls if run.get("matchesFailedRun")]
    other_timeouts = [run for run in runs if run.get("outcome") == "timeout" and not run.get("matchesFailedRun")]
    evidence_missing = [run["label"] for run in other_timeouts
                        if run.get("silentAtDeadline") is None or run.get("aliveAtDeadline") is None]
    exited_at_deadline = [run["label"] for run in other_timeouts
                          if run["label"] not in evidence_missing and run.get("aliveAtDeadline") is False]
    not_silent = [run["label"] for run in other_timeouts
                  if run["label"] not in evidence_missing and run.get("aliveAtDeadline") is True
                  and run.get("silentAtDeadline") is False]
    exits = [run["label"] for run in runs if run.get("outcome") == "exited"]
    if cold_match:
        interpretation = "the cold harness run reproduced the failed run's silent deadline expiry"
    elif control_matches:
        interpretation = "only a warm or idle control reproduced the silent deadline expiry; the cold run did not"
    elif evidence_missing:
        interpretation = "inconclusive: a deadline expiry lacked complete deadline evidence"
    elif exits or exited_at_deadline or not_silent:
        interpretation = ("a different failure was observed (early exit, or a deadline expiry with output or "
                          "after exit); not a reproduction")
    else:
        interpretation = "inconclusive: no stall in these runs does not exclude the failure mode"
    return {
        "failedRun": "job 153937485039: timeout, emulator alive and silent",
        "cold": cold,
        "controls": controls,
        "coldReproduced": cold_match,
        "controlReproductions": control_matches,
        "earlyExits": exits,
        "timeoutsNotSilent": not_silent,
        "timeoutsExitedAtDeadline": exited_at_deadline,
        "timeoutsEvidenceMissing": evidence_missing,
        "interpretation": interpretation,
    }


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--harness", required=True, type=Path)
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--warm-cycles", type=int, default=2)
    parser.add_argument("--observe-seconds", type=float, default=240.0)
    parser.add_argument("--budget-seconds", type=float, default=3600.0)
    parser.add_argument("--warm-cycle-reserve", type=float, default=1200.0)
    parser.add_argument("--idle-reserve", type=float, default=420.0)
    parser.add_argument("--snapshot-seconds", default="30,60")
    parser.add_argument("--sampler-join-seconds", type=float, default=180.0)
    args = parser.parse_args()
    started = time.monotonic()
    out = args.out.resolve()
    out.mkdir(parents=True, exist_ok=True)
    spec = importlib.util.spec_from_file_location("run_live_sensor_e2e", args.harness.resolve())
    harness = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(harness)
    probe = Probe(harness, out, args.observe_seconds,
                  tuple(float(value) for value in args.snapshot_seconds.split(",")), args.sampler_join_seconds)
    probe.sampler.start()
    results = []
    summary_path = out / "summary.json"

    def safe_verdict():
        try:
            return verdict(results)
        except Exception as error:  # noqa: BLE001 - the summary must always show the abort state
            probe.abort = probe.abort or f"verdict failed: {error!r}"
            return {"error": repr(error)}

    def write_summary(in_progress=None):
        summary = {"inProgress": in_progress, "knownDifferences": KNOWN_DIFFERENCES, "verdict": safe_verdict(),
                   "abort": probe.abort,
                   "harnessWindowSeconds": 90, "observeSeconds": args.observe_seconds, "cycles": results}
        summary_path.write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")

    def remaining():
        return args.budget_seconds - (time.monotonic() - started)

    try:
        plan = [("cycle-1-cold", "harness: cold emulator after fresh first boot")]
        plan += [(f"cycle-{index}-warm", "harness: warm emulator after fresh first boot")
                 for index in range(2, args.warm_cycles + 2)]
        for index, (label, kind) in enumerate(plan):
            if probe.sampler_running():
                probe.abort = probe.abort or f"{label}: a previous post-window sampler is still running"
            if probe.abort:
                results.append({"label": label, "kind": kind, "result": "skipped-abort"})
                continue
            if index and remaining() < args.warm_cycle_reserve:
                results.append({"label": label, "kind": kind, "result": "skipped-budget"})
                continue
            write_summary(in_progress=label)
            results.append(probe.run_harness_cycle(label, kind))
            write_summary()
        if probe.sampler_running():
            probe.abort = probe.abort or "idle-last: a previous post-window sampler is still running"
        if probe.abort is None and probe.last_env is not None and results[0].get("emulatorCommand"):
            probe.previous_command = results[0]["emulatorCommand"]
            probe.previous_cwd = results[0]["emulatorCwd"]
            if remaining() >= args.idle_reserve:
                write_summary(in_progress="idle-last")
                results.append(probe.run_idle("idle-last"))
            else:
                results.append({"label": "idle-last", "kind": "idle", "result": "skipped-budget"})
    except BaseException as error:
        probe.abort = probe.abort or f"probe interrupted: {error!r}"
        raise
    finally:
        probe.sampler.finished.set()
        probe.sampler.join(timeout=10)
        write_summary()
    for item in results:
        print(json.dumps({key: item.get(key) for key in (
            "label", "result", "spawn", "window", "afterWindow", "firstOutput", "emulatorStop",
            "simulatorCleanup")}, default=str))
    print(json.dumps({"verdict": safe_verdict(), "abort": probe.abort}))
    return 1 if probe.abort else 0


if __name__ == "__main__":
    sys.exit(main())
