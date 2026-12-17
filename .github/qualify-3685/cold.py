"""One cold backend-ui setup, stopping at API health. Never a live proof."""

import contextlib
import errno
import importlib.util
import json
import os
from pathlib import Path
import signal
import socket
import subprocess
import sys
import time


class HealthReached(Exception):
    pass


class InvalidObservation(RuntimeError):
    pass


def require(condition, reason):
    if not condition:
        raise InvalidObservation(reason)


def observe(h, output):
    now = time.monotonic
    report = {
        "source": os.environ.get("GITHUB_SHA"), "attempt": os.environ.get("GITHUB_RUN_ATTEMPT"),
        "started": now(), "status": "incomplete", "steps": [], "services": {},
    }
    services = report["services"]
    children = {}
    config = h.MOBILE / "build/sensor-e2e-3419-config.json"
    run_logged, create, prepare, backend, wait, delete = (
        h.run_logged, h.create_isolated_simulator, h.prepare_test, h.LocalBackend,
        h.wait_http, h.delete_isolated_simulator,
    )

    def save():
        temp = output.with_suffix(".tmp")
        temp.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
        temp.replace(output)

    def step(command, cwd, env, log_path, *args, **kwargs):
        require(log_path.name in ("api-build.log", "moonraker-build.log", "ios-boot.log", "ios-build.log"),
                "Unexpected command after setup")
        item = {"name": log_path.name, "begin": now(), "timeout": kwargs.get("timeout"), "ok": False}
        report["steps"].append(item)
        try:
            run_logged(command, cwd, env, log_path, *args, **kwargs)
            item["ok"] = True
        finally:
            item["end"] = now()
            save()

    def create_device(template, devices, runtimes, directory):
        report["createBegin"] = now()
        udid = create(template, devices, runtimes, directory)
        report.update(createEnd=now(), udid=udid, template=template)
        return udid

    def prepare_device(proof, udid, directory, env):
        identity = json.loads((directory / "isolated-simulator.json").read_text())
        require(proof == "backend-ui" and udid == identity["udid"] != report["template"]
                and identity["runtime"] == "com.apple.CoreSimulator.SimRuntime.iOS-27-2"
                and identity["runtimeBuild"] == "24B8117", "Wrong device or proof")
        report.update(runtime=identity["runtime"], build=identity["runtimeBuild"], proof=proof,
                      type=identity["deviceTypeIdentifier"])
        save()
        remaining = prepare(proof, udid, directory, env)
        report["remainingXCTestSeconds"] = remaining
        return remaining

    def snapshot(process, log):
        result = {"alive": process.poll() is None, "bytes": None, "present": None}
        try:
            result["bytes"] = log.stat().st_size
            result["present"] = True
        except FileNotFoundError:
            result["present"] = False
        except OSError as error:
            result["statError"] = type(error).__name__
        return result

    class Service(backend):
        def start(self):
            name = self.log_path.stem
            require(name in ("moonraker", "api") and name not in services, "Unexpected service start")
            item = services[name] = {"spawnBegin": now()}
            super().start()
            item.update(spawnEnd=now(), pid=self.process.pid)
            children[name] = self

        def stop(self):
            if "beforeCleanup" not in report:
                report["beforeCleanup"] = {
                    key: snapshot(child.process, child.log_path) for key, child in children.items()
                }
                report["cleanupBegin"] = now()
                report["noConfigBeforeCleanup"] = not os.path.lexists(config)
            proc = self.process
            if proc is None:
                return super().stop()
            item = services[self.log_path.stem]
            item["aliveAtStop"] = proc.poll() is None
            item["stopBegin"] = now()
            try:
                super().stop()
            finally:
                item.update(stopEnd=now(), returncode=proc.poll())

    def check(url, process, log_path, timeout=90):
        name = log_path.stem
        item = services[name]
        expected = {"moonraker": h.MOONRAKER_URL + "/__emulator/printer", "api": h.API_URL + "/healthz"}
        require(url == expected[name] and timeout == 90 and process is children[name].process, "Wrong endpoint")
        item.update(waitBegin=now(), timeout=timeout, outcome="error")
        try:
            wait(url, process, log_path, timeout)
            item["outcome"] = "ready"
        except RuntimeError as error:
            if str(error).startswith("Timed out waiting for "):
                item["outcome"] = "timeout"
            elif str(error).startswith("Service exited with code "):
                item["outcome"] = "exited"
            raise
        finally:
            item["waitEnd"] = now()
            item["atReturn"] = snapshot(process, log_path)
            save()
        if name == "api":
            raise HealthReached()

    def remove(udid, directory):
        report["deleteBegin"] = now()
        delete(udid, directory)
        report["deleteEnd"] = now()
        report["deleted"] = udid

    def forbidden(*args, **kwargs):
        raise RuntimeError("Probe went beyond health check")

    h.run_logged, h.create_isolated_simulator, h.prepare_test = step, create_device, prepare_device
    h.LocalBackend, h.wait_http, h.delete_isolated_simulator = Service, check, remove
    h.seed_unknown_printer_model = h.create_initial_admin = h.BackendControl = h.build_test_command = forbidden
    save()
    try:
        try:
            h.main(["--proof", "backend-ui"])
        except HealthReached:
            report["healthReached"] = True
        finally:
            report["harnessEnd"] = now()
            report["noConfigAfterCleanup"] = not os.path.lexists(config)
            save()
            for name, child in children.items():
                item = services[name]
                item["closed"] = child.log.closed and child.process is None and item.get("returncode") is not None
                try:
                    os.killpg(item["pid"], 0)
                    item["groupGone"] = False
                except ProcessLookupError:
                    item["groupGone"] = True
                url = h.API_URL if name == "api" else h.MOONRAKER_URL
                with socket.socket() as sock:
                    sock.settimeout(0.5)
                    item["portCheck"] = sock.connect_ex(("127.0.0.1", h.loopback_port(name, url)))
                    item["portReleased"] = item["portCheck"] == errno.ECONNREFUSED
            if report.get("udid"):
                result = subprocess.run(["xcrun", "simctl", "list", "devices", "-j"],
                                        check=True, capture_output=True, timeout=30)
                devices = json.loads(result.stdout)["devices"]
                ids = [device["udid"] for group in devices.values() for device in group]
                report["deviceRemoved"] = (report["template"] in ids and report["udid"] not in ids
                                           and report.get("deleted") == report["udid"])
        require(report.get("healthReached") and report.get("deviceRemoved"), "Incomplete setup or teardown")
        require(report["noConfigBeforeCleanup"] and report["noConfigAfterCleanup"], "Unexpected config")
        require([entry["name"] for entry in report["steps"] if entry["ok"]] ==
                ["api-build.log", "moonraker-build.log", "ios-boot.log", "ios-build.log"],
                "Missing or out-of-order build evidence")
        require(list(services) == ["moonraker", "api"], "Missing or out-of-order service evidence")
        for name, item in services.items():
            require(item["outcome"] == "ready" and item["closed"] and item["groupGone"]
                    and item["portReleased"] and item["aliveAtStop"]
                    and item["returncode"] in (0, -signal.SIGTERM), "Incomplete readiness or teardown")
            require(item["waitEnd"] - item["waitBegin"] <= item["timeout"], "HTTP response past deadline")
            for state in (item["atReturn"], report["beforeCleanup"][name]):
                require(state["alive"] and state["present"], "Missing process or log evidence")
        report["status"] = "both-ready-and-cleaned"
    except BaseException as error:
        report.update(status="failed", error=type(error).__name__)
        if isinstance(error, InvalidObservation):
            report["reason"] = str(error)
        raise
    finally:
        report["finished"] = now()
        save()


if __name__ == "__main__":
    spec = importlib.util.spec_from_file_location("live", "scripts/run-live-sensor-e2e.py")
    harness = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(harness)
    # Upload only structured timings and process metadata, never service logs or environment values.
    with open(os.devnull, "w") as sink, contextlib.redirect_stdout(sink), contextlib.redirect_stderr(sink):
        try:
            observe(harness, Path("cold-readiness.json"))
        except Exception as failure:
            print(f"Cold readiness failed: {type(failure).__name__}; inspect cold-readiness.json",
                  file=sys.__stderr__)
            sys.exit(1)
