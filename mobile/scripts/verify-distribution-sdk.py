#!/usr/bin/env python3
"""Fail closed unless distribution uses the iOS 27+ device SDK."""

import argparse
from pathlib import Path
import plistlib
import re
import subprocess
import sys
from xml.parsers.expat import ExpatError


def sdk_version(value):
    if not isinstance(value, str) or not re.fullmatch(r"[0-9]+\.[0-9]+(?:\.[0-9]+)?", value):
        raise ValueError(f"Missing or malformed SDK version: {value!r}")
    version = tuple(int(part) for part in value.split("."))
    if version[0] < 27:
        raise ValueError(f"iOS SDK 27 or later is required; found {value}")
    return version


def command(*args):
    return subprocess.run(args, check=True, capture_output=True, text=True).stdout.strip()


def verify_selected_sdk():
    version = command("xcrun", "--sdk", "iphoneos", "--show-sdk-version")
    sdk_version(version)
    print(f"Selected iPhoneOS SDK: {version}")


def verify_bundle(bundle):
    with (bundle / "Info.plist").open("rb") as stream:
        info = plistlib.load(stream)
    if not isinstance(info, dict):
        raise ValueError(f"{bundle}: Info.plist must be a dictionary")
    sdk_name = info.get("DTSDKName")
    if not isinstance(sdk_name, str) or not sdk_name.startswith("iphoneos"):
        raise ValueError(f"{bundle}: missing or non-device DTSDKName: {sdk_name!r}")
    sdk_version(sdk_name.removeprefix("iphoneos"))
    if info.get("DTPlatformName") != "iphoneos":
        raise ValueError(f"{bundle}: DTPlatformName must be iphoneos")
    executable_name = info.get("CFBundleExecutable")
    if (
        not isinstance(executable_name, str)
        or not executable_name
        or Path(executable_name).name != executable_name
        or executable_name in (".", "..")
    ):
        raise ValueError(f"{bundle}: missing or invalid CFBundleExecutable")
    executable = bundle / executable_name
    if not executable.is_file():
        raise ValueError(f"{bundle}: executable is missing: {executable_name}")

    output = command("xcrun", "vtool", "-show-build", str(executable))
    build_commands = []
    for block in re.split(r"(?m)^\s*Load command [0-9]+\s*$", output):
        if re.search(r"(?m)^\s*cmd LC_BUILD_VERSION\s*$", block):
            platforms = re.findall(r"(?m)^\s*platform (\S+)\s*$", block)
            versions = re.findall(r"(?m)^\s*sdk (\S+)\s*$", block)
            if platforms != ["IOS"] or len(versions) != 1:
                raise ValueError(f"{executable}: malformed or non-iOS binary build metadata")
            sdk_version(versions[0])
            build_commands.append(versions[0])
    if not build_commands:
        raise ValueError(f"{executable}: missing LC_BUILD_VERSION SDK metadata")
    # Every architecture must report a supported device SDK.
    architectures = re.findall(r"(?m)^.*\(architecture [^)]+\):\s*$", output)
    if architectures and len(architectures) != len(build_commands):
        raise ValueError(f"{executable}: missing build metadata for an architecture")
    print(f"{bundle.name}: DTSDKName={sdk_name}; binary SDK={','.join(build_commands)}")


def verify_archive(archive):
    app = archive / "Products" / "Applications" / "PrintFarmer.app"
    required_extension = app / "PlugIns" / "PrintFarmerScanWidgets.appex"
    for bundle in (app, required_extension):
        if not bundle.is_dir():
            raise ValueError(f"Required distribution bundle is missing: {bundle}")
    verify_bundle(app)
    for extension in sorted(app.rglob("*.appex")):
        verify_bundle(extension)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    subparsers = parser.add_subparsers(dest="mode", required=True)
    subparsers.add_parser("selected")
    archive_parser = subparsers.add_parser("archive")
    archive_parser.add_argument("path", type=Path)
    args = parser.parse_args()
    try:
        if args.mode == "selected":
            verify_selected_sdk()
        else:
            verify_archive(args.path)
    except (OSError, ValueError, plistlib.InvalidFileException, ExpatError,
            subprocess.CalledProcessError) as error:
        print(f"Distribution SDK verification failed: {error}", file=sys.stderr)
        if isinstance(error, subprocess.CalledProcessError) and error.stderr:
            print(error.stderr.strip(), file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
