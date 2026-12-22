#!/usr/bin/env python3
"""Retain host load and simulator crash reports for an iOS CI step (#4248).

The DEBUG UI-test watchdog aborts the app so its crash report keeps the
blocked main-thread backtrace. Simulator app crash reports land in the host's
DiagnosticReports directory, which CI does not upload, so this copies the
PrintFarmer reports written since the first snapshot into the artifact
directory together with host load snapshots taken before and after the tests.

Diagnostics must never fail the job they describe: collection problems are
recorded in the index and the script still exits 0.
"""

import argparse
import json
import os
import shutil
import subprocess
import time
from pathlib import Path

MARKER = "started-epoch"
REPORT_PREFIX = "PrintFarmer"
REPORT_SUFFIXES = (".ips", ".crash", ".hang")
MAX_REPORTS = 40
MAX_REPORT_BYTES = 25 * 1024 * 1024
COMMAND_TIMEOUT_SECONDS = 20
# All host commands together; a starved runner must not stall the job (#4308).
HOST_COMMAND_BUDGET_SECONDS = 45
HOST_COMMANDS = (
    ("uptime", ["uptime"]),
    ("sysctl", ["sysctl", "hw.ncpu", "hw.memsize", "vm.loadavg", "kern.boottime"]),
    ("vm_stat", ["vm_stat"]),
    # top's first sample has no CPU delta; the second ranks real per-process CPU.
    ("top", ["top", "-l", "2", "-s", "1", "-n", "15", "-o", "cpu",
             "-stats", "pid,command,cpu,mem,state"]),
)


def snapshot_host(output, label, commands=None):
    commands = HOST_COMMANDS if commands is None else commands
    deadline = time.monotonic() + HOST_COMMAND_BUDGET_SECONDS
    lines = [f"# host snapshot: {label} at {time.strftime('%Y-%m-%dT%H:%M:%S%z')}"]
    try:
        lines.append(f"loadavg: {' '.join(f'{value:.2f}' for value in os.getloadavg())}")
    except OSError as exc:
        lines.append(f"loadavg: unavailable ({exc})")
    lines.append(f"cpu_count: {os.cpu_count()}")
    for name, command in commands:
        lines.append(f"\n## {name}: {' '.join(command)}")
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            lines.append("skipped: host command budget exhausted")
            continue
        try:
            result = subprocess.run(command, capture_output=True, text=True, errors="replace",
                                    timeout=min(COMMAND_TIMEOUT_SECONDS, remaining))
            lines.append(result.stdout.rstrip())
            if result.returncode:
                lines.append(f"(exit {result.returncode}) {result.stderr.strip()}")
        except (OSError, subprocess.TimeoutExpired) as exc:
            lines.append(f"unavailable: {exc}")
    path = output / f"host-{label}.txt"
    path.write_text("\n".join(lines) + "\n")
    return path


def started_epoch(output, now):
    marker = output / MARKER
    if not marker.exists():
        marker.write_text(f"{now}\n")
    try:
        return float(marker.read_text().strip())
    except ValueError:
        return now


def collect_reports(reports_directories, since, destination):
    """Copy PrintFarmer crash/hang reports modified at or after `since`."""
    copied, skipped, errors = [], [], []
    candidates = []
    for directory in reports_directories:
        if not directory.is_dir():
            continue
        for path in directory.rglob("*"):
            if (path.is_file() and not path.is_symlink()
                    and path.name.startswith(REPORT_PREFIX)
                    and path.suffix in REPORT_SUFFIXES):
                try:
                    stat = path.stat()
                except OSError as exc:
                    errors.append(f"{path}: {exc}")
                    continue
                if stat.st_mtime >= since:
                    candidates.append((stat.st_mtime, path, stat.st_size))
    total = 0
    for _, path, size in sorted(candidates):
        if len(copied) >= MAX_REPORTS or total + size > MAX_REPORT_BYTES:
            skipped.append(str(path))
            continue
        destination.mkdir(parents=True, exist_ok=True)
        target = destination / path.name
        index = 1
        while target.exists():
            target = destination / f"{path.stem}-{index}{path.suffix}"
            index += 1
        try:
            shutil.copy2(path, target)
        except OSError as exc:
            errors.append(f"{path}: {exc}")
            continue
        total += size
        copied.append({"source": str(path), "file": target.name, "bytes": size})
    return copied, skipped, errors


def run(output, label, reports_directories, collect, now=None):
    now = time.time() if now is None else now
    output.mkdir(parents=True, exist_ok=True)
    since = started_epoch(output, now)
    snapshot_host(output, label)
    if not collect:
        return None
    copied, skipped, errors = collect_reports(
        reports_directories, since, output / "DiagnosticReports",
    )
    index = {
        "label": label,
        "since_epoch": since,
        "collected_epoch": now,
        "report_prefix": REPORT_PREFIX,
        "searched": [str(directory) for directory in reports_directories],
        "reports": copied,
        "skipped_over_limit": skipped,
        "errors": errors,
    }
    (output / f"reports-{label}.json").write_text(json.dumps(index, indent=2) + "\n")
    print(f"IOS_DIAGNOSTICS: {label}: retained {len(copied)} PrintFarmer report(s) "
          f"since {since:.0f}; skipped {len(skipped)}; errors {len(errors)}", flush=True)
    return index


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--label", required=True, choices=("before", "after"))
    parser.add_argument("--collect-reports", action="store_true",
                        help="Copy PrintFarmer reports written since the first snapshot")
    parser.add_argument("--reports-directory", type=Path, action="append",
                        help="Defaults to ~/Library/Logs/DiagnosticReports")
    options = parser.parse_args()
    directories = options.reports_directory or [
        Path.home() / "Library/Logs/DiagnosticReports",
    ]
    try:
        run(options.output, options.label, directories, options.collect_reports)
    except Exception as exc:  # Diagnostics must never fail the job they describe.
        print(f"IOS_DIAGNOSTICS: collection incomplete: {type(exc).__name__}: {exc}",
              flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
