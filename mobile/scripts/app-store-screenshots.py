#!/usr/bin/env python3
"""Capture native store PNGs; never resize, crop, upload, or record test baselines."""

import datetime
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile


MOBILE = Path(__file__).resolve().parents[1]
RESOLVER = MOBILE.parent / "scripts/ci/resolve-ios-simulator.sh"
SCREENS = ("01-farm", "02-printer-status", "03-queue", "04-filament", "05-scan",
           "06-printer-control", "07-printer-camera")
DEVICES = {
    "iPhone": ("iPhone 17 Pro Max", "iPhone-17-Pro-Max", (1320, 2868)),
    "iPad": ("iPad Pro 13-inch (M5)", "iPad-Pro-13-inch-M5-12GB", (2064, 2752)),
}


def run(arguments, *, env=None):
    return subprocess.check_output(arguments, cwd=MOBILE, env=env, text=True)


def resolve(family):
    name, device_type, _ = DEVICES[family]
    env = os.environ.copy()
    # Optional dedicated simulator, e.g. "iPhone 17 Pro Max Store"; it must keep the class name prefix.
    override = os.environ.get(f"APP_STORE_{family.upper()}_SIMULATOR")
    preferred = override or name
    if not preferred.startswith(name):
        raise RuntimeError(f"APP_STORE_{family.upper()}_SIMULATOR must start with '{name}'.")
    # Prefix excludes smaller resolver fallbacks; a preference alone does not.
    env.update(IOS_SIMULATOR_DEVICE_FAMILY=family,
               IOS_SIMULATOR_DEVICE_PREFIX=name,
               IOS_SIMULATOR_DEVICE_PREFERENCE=preferred)
    env.pop("GITHUB_ENV", None)
    udid = run(["bash", str(RESOLVER), "--xcode-26-udid"], env=env).strip()
    devices = json.loads(run(["xcrun", "simctl", "list", "devices", "available", "-j"]))
    device = next(
        (d for runtime_devices in devices["devices"].values() for d in runtime_devices
         if d["udid"] == udid), None
    )
    if device is None or device["deviceTypeIdentifier"] != f"com.apple.CoreSimulator.SimDeviceType.{device_type}":
        raise RuntimeError(f"No approved {family} of the required display class; install/create {name}.")
    # A dedicated simulator must be used exactly; never fall back to a shared one.
    if override:
        named = [d["udid"] for runtime_devices in devices["devices"].values()
                 for d in runtime_devices if d["name"] == override]
        if len(named) != 1:
            raise RuntimeError(
                f"APP_STORE_{family.upper()}_SIMULATOR='{override}' matches {len(named)} available "
                "simulators; it must name exactly one.")
    if override and device["name"] != override:
        raise RuntimeError(
            f"APP_STORE_{family.upper()}_SIMULATOR='{override}' resolved to '{device['name']}'; "
            "create that simulator on the approved runtime.")
    return device


def export(bundle, directory):
    attachments = directory / "attachments"
    run(["xcrun", "xcresulttool", "export", "attachments",
         "--path", str(bundle), "--output-path", str(attachments)])
    manifest = json.loads((attachments / "manifest.json").read_text())
    found = {}
    for test in manifest:
        for attachment in test["attachments"]:
            name = attachment["suggestedHumanReadableName"]
            for screen in SCREENS:
                if re.fullmatch(
                    rf"app-store-{re.escape(screen)}(?:_\d+_[0-9A-Fa-f-]{{36}})?(?:\.png)?", name
                ):
                    if screen in found or attachment["isAssociatedWithFailure"]:
                        raise RuntimeError(f"Ambiguous or failed screenshot attachment: {name}")
                    found[screen] = attachments / attachment["exportedFileName"]
    if set(found) != set(SCREENS):
        raise RuntimeError(f"Missing store attachments: {set(SCREENS) - set(found)}")
    images = []
    for screen, source in found.items():
        target = directory / f"{screen}.png"
        shutil.copyfile(source, target)
        images.append(target)
    return images


# Settings > Multitasking & Gestures > Full Screen Apps: windowed modes draw a resize handle.
FULL_SCREEN_APPS = ("SBMedusaMultitaskingEnabled", "SBChamoisWindowingEnabled")


def use_full_screen_apps(udid):
    """Switch an iPad to Full Screen Apps and reboot if needed; the setting is left in place."""
    def enabled(key):
        result = subprocess.run(["xcrun", "simctl", "spawn", udid, "defaults", "read",
                                 "com.apple.springboard", key],
                                cwd=MOBILE, capture_output=True, text=True)
        return result.returncode != 0 or result.stdout.strip() != "0"

    if not any(enabled(key) for key in FULL_SCREEN_APPS):
        return
    for key in FULL_SCREEN_APPS:
        run(["xcrun", "simctl", "spawn", udid, "defaults", "write",
             "com.apple.springboard", key, "-bool", "false"])
    run(["xcrun", "simctl", "shutdown", udid])
    run(["xcrun", "simctl", "boot", udid])
    run(["xcrun", "simctl", "bootstatus", udid, "-b"])


def capture(family, device, directory, derived_data):
    directory.mkdir(parents=True)
    udid = device["udid"]
    inventory = json.loads(run(["xcrun", "simctl", "list", "devices", "available", "-j"]))
    current = next(
        (d for devices in inventory["devices"].values() for d in devices if d["udid"] == udid), None
    )
    if current is None:
        raise RuntimeError(f"Selected simulator became unavailable: {udid}")
    if current["state"] != "Booted":
        run(["xcrun", "simctl", "boot", udid])
    run(["xcrun", "simctl", "bootstatus", udid, "-b"])
    if family == "iPad":
        use_full_screen_apps(udid)
    appearance = run(["xcrun", "simctl", "ui", udid, "appearance"]).strip()
    content_size = run(["xcrun", "simctl", "ui", udid, "content_size"]).strip()
    bundle = directory / "Screenshots.xcresult"
    command = [
        sys.executable, str(MOBILE / "scripts/run-tests.py"), "--",
        "test", "-scheme", "PrintFarmer", "-testPlan", "AppStoreScreenshots",
        "-destination", f"platform=iOS Simulator,id={udid}",
        "-derivedDataPath", str(derived_data),
        "-only-testing:PrintFarmerUITests/AppStoreScreenshotUITests",
        "-parallel-testing-enabled", "NO", "-resultBundlePath", str(bundle),
    ]
    try:
        run(["xcrun", "simctl", "ui", udid, "appearance", "dark"])
        run(["xcrun", "simctl", "ui", udid, "content_size", "large"])
        run(["xcrun", "simctl", "status_bar", udid, "override",
             "--time", "9:41", "--dataNetwork", "wifi", "--wifiMode", "active",
             "--wifiBars", "3", "--cellularMode", "active", "--cellularBars", "4",
             "--batteryState", "discharging", "--batteryLevel", "100"])
        with (directory / "test.log").open("w") as log:
            subprocess.run(command, cwd=MOBILE, stdout=log, stderr=subprocess.STDOUT, check=True)
        return export(bundle, directory)
    finally:
        try:
            run(["xcrun", "simctl", "status_bar", udid, "clear"])
        finally:
            try:
                run(["xcrun", "simctl", "ui", udid, "appearance", appearance])
            finally:
                run(["xcrun", "simctl", "ui", udid, "content_size", content_size])


def main():
    # Resolve both before building; missing display classes are blockers, not resize requests.
    devices = {family: resolve(family) for family in DEVICES}
    root = MOBILE / "build/app-store"
    root.mkdir(parents=True, exist_ok=True)
    output = Path(tempfile.mkdtemp(
        prefix=datetime.datetime.now(datetime.timezone.utc).strftime("%Y%m%dT%H%M%SZ-"), dir=root
    ))
    metadata = {
        "commit": run(["git", "rev-parse", "HEAD"]).strip(),
        "xcode": run(["xcodebuild", "-version"]).strip(),
        "runtimes": json.loads(run(["xcrun", "simctl", "list", "runtimes", "-j"])),
        "devices": devices,
    }
    (output / "environment.json").write_text(json.dumps(metadata, indent=2) + "\n")
    print(f"Retaining PNGs, logs and result bundles in {output}", flush=True)
    for family, device in devices.items():
        directory = output / family
        print(f"Capturing {family}; log: {directory / 'test.log'}", flush=True)
        images = capture(family, device, directory, root / "DerivedData")
        for image in images:
            dimensions = run(["sips", "-g", "pixelWidth", "-g", "pixelHeight", str(image)])
            width = re.search(r"pixelWidth:\s+(\d+)", dimensions)
            height = re.search(r"pixelHeight:\s+(\d+)", dimensions)
            if width is None or height is None:
                raise RuntimeError(f"Could not read native screenshot dimensions: {image}")
            actual = (int(width.group(1)), int(height.group(1)))
            if actual != DEVICES[family][2]:
                raise RuntimeError(
                    f"Wrong native screenshot dimensions: {image}: {actual}, expected {DEVICES[family][2]}"
                )
    print(f"Store screenshots ready for manual review/upload: {output}")


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, RuntimeError, subprocess.CalledProcessError) as error:
        print(f"App Store screenshot capture failed: {error}. Inspect the retained test.log.", file=sys.stderr)
        sys.exit(1)
