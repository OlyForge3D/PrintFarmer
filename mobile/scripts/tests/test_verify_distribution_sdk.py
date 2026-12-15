import importlib.util
from pathlib import Path
import plistlib
import subprocess
import tempfile
import unittest
from unittest.mock import patch


SCRIPT = Path(__file__).resolve().parents[1] / "verify-distribution-sdk.py"
SPEC = importlib.util.spec_from_file_location("verify_distribution_sdk", SCRIPT)
sdk = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(sdk)


def binary_metadata(version="27.2", platform="IOS"):
    return (
        "Load command 10\n"
        "      cmd LC_BUILD_VERSION\n"
        f" platform {platform}\n"
        "    minos 17.0\n"
        f"      sdk {version}\n"
    )


class DistributionSdkTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.archive = Path(self.temporary.name) / "PrintFarmer.xcarchive"
        self.app = self.archive / "Products/Applications/PrintFarmer.app"
        self.extension = self.app / "PlugIns/PrintFarmerScanWidgets.appex"
        for bundle in (self.app, self.extension):
            self.write_bundle(bundle)
        self.vtool = patch.object(sdk, "command", return_value=binary_metadata())
        self.command = self.vtool.start()
        self.addCleanup(self.vtool.stop)

    def write_bundle(self, bundle, **overrides):
        bundle.mkdir(parents=True, exist_ok=True)
        info = {
            "DTSDKName": "iphoneos27.2",
            "DTPlatformName": "iphoneos",
            "CFBundleExecutable": bundle.stem,
        }
        info.update(overrides)
        with (bundle / "Info.plist").open("wb") as stream:
            plistlib.dump(info, stream, fmt=plistlib.FMT_BINARY)
        (bundle / bundle.stem).write_bytes(b"fixture executable")

    def test_device_sdk_minimum_and_malformed_selected_values(self):
        for version in ("27.0", "27.2", "28.0.1"):
            with self.subTest(version=version):
                self.command.return_value = version
                sdk.verify_selected_sdk()
                self.command.assert_called_with("xcrun", "--sdk", "iphoneos", "--show-sdk-version")
        for version in ("26.5", "", "27", "27.2beta", "27.2\n26.5"):
            with self.subTest(version=version):
                self.command.return_value = version
                with self.assertRaises(ValueError):
                    sdk.verify_selected_sdk()

    def test_archive_checks_actual_app_and_extension_executables(self):
        sdk.verify_archive(self.archive)
        self.assertEqual(self.command.call_count, 2)
        for bundle in (self.app, self.extension):
            self.command.assert_any_call("xcrun", "vtool", "-show-build", str(bundle / bundle.stem))

    def test_missing_app_or_required_extension_fails(self):
        with self.assertRaisesRegex(ValueError, "bundle is missing"):
            sdk.verify_archive(self.archive / "absent")
        self.extension.rename(self.extension.with_suffix(".missing"))
        with self.assertRaisesRegex(ValueError, "bundle is missing"):
            sdk.verify_archive(self.archive)

    def test_missing_malformed_or_unsupported_plist_metadata_in_either_bundle(self):
        for bundle in (self.app, self.extension):
            for name in (None, "", "iphoneos26.5", "iphonesimulator27.2", "iphoneos27", "iphoneos27.2beta"):
                with self.subTest(bundle=bundle.name, name=name):
                    self.write_bundle(bundle, DTSDKName=name if name is not None else 27)
                    with self.assertRaises(ValueError):
                        sdk.verify_archive(self.archive)
            self.write_bundle(bundle, DTPlatformName="iphonesimulator")
            with self.assertRaises(ValueError):
                sdk.verify_archive(self.archive)
            (bundle / "Info.plist").write_bytes(b"malformed plist")
            with self.assertRaises(plistlib.InvalidFileException):
                sdk.verify_archive(self.archive)
            (bundle / "Info.plist").unlink()
            with self.assertRaises(FileNotFoundError):
                sdk.verify_archive(self.archive)
            self.write_bundle(bundle)

    def test_missing_or_invalid_executable_fails(self):
        for bundle in (self.app, self.extension):
            (bundle / bundle.stem).unlink()
            with self.assertRaisesRegex(ValueError, "executable is missing"):
                sdk.verify_archive(self.archive)
            for name in ("", "../outside", "/outside", ".", ".."):
                self.write_bundle(bundle, CFBundleExecutable=name)
                with self.assertRaisesRegex(ValueError, "invalid CFBundleExecutable"):
                    sdk.verify_archive(self.archive)
            self.write_bundle(bundle)

    def test_old_simulator_missing_and_malformed_binary_sdk_fail(self):
        for metadata in (
            binary_metadata("26.5"), binary_metadata(platform="IOSSIMULATOR"),
            binary_metadata("27"), binary_metadata("27.2beta"), "",
            binary_metadata().replace("sdk 27.2", ""),
        ):
            for bad_bundle in (self.app, self.extension):
                with self.subTest(metadata=metadata, bundle=bad_bundle.name):
                    self.command.side_effect = lambda *args: (
                        metadata if args[-1] == str(bad_bundle / bad_bundle.stem) else binary_metadata()
                    )
                    with self.assertRaises(ValueError):
                        sdk.verify_archive(self.archive)

    def test_every_architecture_and_additional_extension_are_checked(self):
        self.command.return_value = (
            "executable (architecture arm64):\n" + binary_metadata()
            + "executable (architecture arm64e):\n" + binary_metadata("26.5")
        )
        with self.assertRaises(ValueError):
            sdk.verify_archive(self.archive)
        self.command.return_value = "executable (architecture arm64):\n" + binary_metadata() + (
            "executable (architecture arm64e):\n"
        )
        with self.assertRaises(ValueError):
            sdk.verify_archive(self.archive)
        self.command.return_value = binary_metadata()
        self.write_bundle(self.app / "PlugIns/Another.appex", DTSDKName="iphoneos26.5")
        with self.assertRaises(ValueError):
            sdk.verify_archive(self.archive)

    def test_one_architecture_cannot_supply_another_architectures_metadata(self):
        self.command.return_value = (
            "executable (architecture arm64):\n" + binary_metadata() + binary_metadata()
            + "executable (architecture arm64e):\n"
        )
        with self.assertRaisesRegex(ValueError, "each architecture"):
            sdk.verify_archive(self.archive)
        self.command.return_value = (
            "executable (architecture arm64):\n" + binary_metadata()
            + "executable (architecture arm64e):\n" + binary_metadata()
        )
        sdk.verify_archive(self.archive)

    def test_tool_failure_and_cli_failure_are_not_success(self):
        self.command.side_effect = subprocess.CalledProcessError(1, ["xcrun"], stderr="SDK missing")
        with self.assertRaises(subprocess.CalledProcessError):
            sdk.verify_selected_sdk()
        result = subprocess.run(
            ["python3", str(SCRIPT), "archive", str(self.archive / "missing")],
            capture_output=True, text=True, check=False,
        )
        self.assertEqual(result.returncode, 1)
        self.assertIn("Required distribution bundle is missing", result.stderr)


if __name__ == "__main__":
    unittest.main()
