#!/usr/bin/env python3
"""Hold iOS UI tests until a freshly booted CI host has settled (#4248, #4268).

Hosted xcode-27 runners start XCUI about 10 minutes after the VM boots. At that
point host load is 300-600 on 3 CPUs: Spotlight indexes the new volume and
build output, and the just-booted simulator runs its first-boot work. XCTest's
launch handshake and accessibility queries then run 100-800x slower, so the
app watchdog fires or XCTest loses the launched process. Load decays to about
4 per CPU within roughly 15 minutes, and later steps ran at about 4-33 per CPU.

By default it polls the one-minute load average until it stays at or below
the per-CPU threshold for --settle-samples consecutive samples, or until
--timeout passes; it never changes Spotlight. CI separately passes
--spotlight-only right after checkout to turn off indexing (best effort) and
exit. It never
fails the job: on timeout, or if load cannot be read, it warns and lets the
tests run. The JSON it writes records the wait. The 6-per-CPU threshold is
provisional; retune it from those records.
"""

from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import time
from pathlib import Path
from typing import Callable, Sequence

SPOTLIGHT_COMMAND = ("sudo", "-n", "mdutil", "-a", "-i", "off")


def disable_spotlight(run: Callable[..., subprocess.CompletedProcess] = subprocess.run) -> dict:
    try:
        completed = run(
            list(SPOTLIGHT_COMMAND),
            capture_output=True,
            text=True,
            errors="replace",
            timeout=60,
            check=False,
        )
    except (OSError, subprocess.SubprocessError) as error:
        return {"command": " ".join(SPOTLIGHT_COMMAND), "ok": False, "error": str(error)}
    return {
        "command": " ".join(SPOTLIGHT_COMMAND),
        "ok": completed.returncode == 0,
        "returncode": completed.returncode,
        "output": (completed.stdout + completed.stderr).strip()[-2000:],
    }


def wait_for_quiescence(
    *,
    cpu_count: int,
    max_load_per_cpu: float,
    settle_samples: int,
    interval: float,
    timeout: float,
    load: Callable[[], Sequence[float]] | None = None,
    clock: Callable[[], float] | None = None,
    sleep: Callable[[float], None] | None = None,
) -> dict:
    load = load or os.getloadavg
    clock = clock or time.monotonic
    sleep = sleep or time.sleep
    threshold = max_load_per_cpu * max(1, cpu_count)
    start = clock()
    samples: list[dict] = []
    calm = 0
    while True:
        elapsed = clock() - start
        load1 = float(load()[0])
        samples.append({"seconds": round(elapsed, 1), "load1": round(load1, 2)})
        calm = calm + 1 if load1 <= threshold else 0
        if calm >= settle_samples:
            outcome = "quiescent"
            break
        if elapsed + interval >= timeout:
            outcome = "timeout"
            break
        sleep(interval)
    return {
        "outcome": outcome,
        "threshold_load1": round(threshold, 2),
        "cpu_count": cpu_count,
        "waited_seconds": round(clock() - start, 1),
        "samples": samples,
    }


def write_result(output: Path | None, result: dict) -> None:
    if not output:
        return
    try:
        output.parent.mkdir(parents=True, exist_ok=True)
        output.write_text(json.dumps(result, indent=2) + "\n")
    except OSError as error:
        print(f"::warning::Could not write {output}: {error}")


def main(argv: Sequence[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--output", type=Path, help="Write the result JSON here.")
    parser.add_argument("--max-load-per-cpu", type=float, default=6.0)
    parser.add_argument("--settle-samples", type=int, default=2)
    parser.add_argument("--interval", type=float, default=15.0)
    parser.add_argument("--timeout", type=float, default=900.0)
    parser.add_argument(
        "--spotlight-only",
        action="store_true",
        help="Turn off Spotlight indexing on every volume (sudo -n mdutil -a -i off) and exit without waiting. "
        "Only CI should pass this; without it the script never changes indexing.",
    )
    args = parser.parse_args(argv)
    if args.settle_samples < 1 or args.interval <= 0 or args.timeout < 0 or args.max_load_per_cpu <= 0:
        parser.error("settle samples, interval and load threshold must be positive; timeout non-negative")

    result: dict = {"spotlight": None}
    if args.spotlight_only:
        result["spotlight"] = disable_spotlight()
        state = "off" if result["spotlight"]["ok"] else "unchanged (" + result["spotlight"].get(
            "error", result["spotlight"].get("output", "")
        ) + ")"
        print(f"IOS_HOST: Spotlight indexing {state}")
    if args.spotlight_only:
        write_result(args.output, result)
        return 0
    try:
        result.update(
            wait_for_quiescence(
                cpu_count=os.cpu_count() or 1,
                max_load_per_cpu=args.max_load_per_cpu,
                settle_samples=args.settle_samples,
                interval=args.interval,
                timeout=args.timeout,
            )
        )
    except Exception as error:  # never block the tests on the gate itself
        result.update({"outcome": "unavailable", "error": f"{type(error).__name__}: {error}"})
        print(f"::warning::Host load could not be sampled ({result['error']}); running UI tests without waiting.")
    else:
        first = result["samples"][0]["load1"]
        last = result["samples"][-1]["load1"]
        print(
            f"IOS_HOST: {result['outcome']} after {result['waited_seconds']}s; load1 {first} -> {last}; "
            f"threshold {result['threshold_load1']} on {result['cpu_count']} CPUs"
        )
        if result["outcome"] == "timeout":
            print(
                "::warning::Host load stayed above "
                f"{result['threshold_load1']} for {result['waited_seconds']}s; running UI tests on a starved host."
            )
    write_result(args.output, result)
    return 0


if __name__ == "__main__":
    sys.exit(main())
