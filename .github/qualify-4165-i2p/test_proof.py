import hashlib
import json
import os
from pathlib import Path
import struct
import tempfile
import types
import unittest
import zlib
import proof


def chunk(kind, body):
    return struct.pack(">I", len(body))+kind+body+struct.pack(">I", zlib.crc32(kind+body))


def png(width, height):
    rows = b"".join(b"\0"+bytes(width*3) for _ in range(height))
    parts = [chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0))]
    return b"\x89PNG\r\n\x1a\n"+b"".join(parts+[chunk(b"IDAT", zlib.compress(rows)), chunk(b"IEND", b"")])


def jpeg(width, height):
    frame = b"\xff\xc0\x00\x11\x08"+struct.pack(">HH", height, width)+b"\x03"+bytes(9)
    return b"\xff\xd8\xff\xe0\x00\x04ab"+frame+b"\xff\xd9"


# Header format copied from hosted iPhone run 17182167897 and iPad run 17189870634 (iOS 27.2).
IDENTITY = "\n".join([
    "4165-before-largest-open XCUIUserInterfaceSizeClass(rawValue: 1) (0.0, 0.0, 393.0, 852.0)",
    "inventory.filter.material.ABS count=1", "ABS  (20.0, 300.0, 300.0, 120.0)",
    "inventory.filter.material.PETG count=1", "PETG  (20.0, 420.0, 300.0, 120.0)",
    "inventory.filter.no-nfc count=1", "No NFC  (20.0, 900.0, 300.0, 120.0)",
    "inventory.filter.more count=1", "More spool filters  (300.0, 200.0, 80.0, 60.0)",
])


class RecordTests(unittest.TestCase):
    def test_largest_iphone_requires_no_nfc_false_then_true(self):
        name = "4165-more-reveal-inventory.filter.no-nfc"
        good = [dict(name=name, text="a (0, 0, 1, 1) in (0, 0, 2, 2): false\na (0, 0, 1, 1) in (0, 0, 2, 2): true")]
        proof.verify_reveals(good, "iPhone", proof.LARGEST)
        for text in ("x: true", "x: false\nx: false", "x: false\nunexpected"):
            with self.subTest(text=text), self.assertRaises(ValueError):
                proof.verify_reveals([dict(name=name, text=text)], "iPhone", proof.LARGEST)
        proof.verify_reveals([dict(name=name, text="x: true")], "iPad", proof.LARGEST)

    def test_harness_identity_requires_open_menu_in_portrait_window(self):
        self.assertEqual(proof.verify_identity(IDENTITY, "4165-before-largest-open", "iPhone")["inventory.filter.no-nfc"], 1)
        for old, new in (("no-nfc count=1", "no-nfc count=0"), ("393.0, 852.0", "852.0, 393.0"),
                         ("largest-open", "default-open")):
            with self.subTest(old=old), self.assertRaises(ValueError):
                proof.verify_identity(IDENTITY.replace(old, new, 1), "4165-before-largest-open", "iPhone")

    def test_harness_identity_accepts_hosted_size_class_for_each_family(self):
        ipad = IDENTITY.replace("rawValue: 1) (0.0, 0.0, 393.0, 852.0)", "rawValue: 2) (0.0, 0.0, 1032.0, 1376.0)")
        self.assertEqual(proof.verify_identity(ipad, "4165-before-largest-open", "iPad")["inventory.filter.more"], 1)
        for family, text in (("iPhone", IDENTITY.replace("rawValue: 1)", "rawValue: 2)")),
                             ("iPad", ipad.replace("rawValue: 2)", "rawValue: 1)")),
                             ("iPhone", IDENTITY.replace("XCUIUserInterfaceSizeClass(rawValue: 1)", "compact")),
                             ("iPhone", IDENTITY.replace("852.0)", "852.0) ", 1)),
                             ("iPad", ipad.replace("1376.0)", "1376.0) ", 1))):
            with self.subTest(family=family, head=text.splitlines()[0]), self.assertRaises(ValueError):
                proof.verify_identity(text, "4165-before-largest-open", family)

    def test_expected_names(self):
        self.assertIn("4165-more-largest-dismissal", proof.expected_for(proof.LARGEST))
        self.assertEqual(set(proof.expected_for(proof.MARKS)),
                         {proof.ISSUE+"No NFC selected", proof.ISSUE+"ABS and No NFC selected"})
        self.assertEqual(proof.expected_for(proof.BEFORE_LARGEST),
                         {"4165-before-largest-open": False, "4165-before-largest-open-identity": True})
        self.assertEqual(proof.expected_for(proof.CHIPS), {})

    def test_every_design_label_has_a_producer(self):
        for (variant, selector, name), label in proof.LABELS.items():
            with self.subTest(name=name, selector=selector):
                self.assertIn(selector, [s for g in proof.groups(variant).values() for s in g])
                self.assertIn(name, set(proof.expected_for(selector)) | {proof.NO_NFC_REVEAL})
        labels = set(proof.LABELS.values())
        self.assertEqual(labels, {"A1", "A2", "A3", "A4", "A5", "A6", "A7", "A8", "A9", "BF1", "BF2", "BF3"})
        self.assertTrue(set(proof.PAIRS) <= labels and set(proof.PAIRS.values()) <= labels)

    def test_labels_are_keyed_by_series_test_and_name(self):
        label = proof.label_for
        self.assertEqual(label("after", proof.LARGEST, proof.NO_NFC_REVEAL, True), "A5")
        self.assertEqual(label("after", proof.LARGEST, "4165-more-largest-last-choice", True), "A5")
        self.assertEqual(label("after", proof.LARGEST, proof.REVEAL+"inventory.filter.material.PETG", True),
                         "A5-support")
        # Negative: the XXXL test's No NFC reveal is never A5.
        self.assertEqual(label("after", proof.EXTRA, proof.NO_NFC_REVEAL, True), "A9")
        for name in ("4165-chips-extra-large", "4165-more-extra-large-open", "4165-more-extra-large-last-choice",
                     "4165-more-extra-large-filtered", "4165-more-extra-large-dismissal",
                     proof.REVEAL+"inventory.filter.material.TPU"):
            with self.subTest(name=name):
                self.assertEqual(label("after", proof.EXTRA, name, True), "A9")
        self.assertEqual(label("after", proof.EXTRA, "4165-more-extra-large-selected", True), "A3")
        for selector, name in ((proof.MATERIAL, "4165-chips-default"), (proof.MATERIAL, "4165-chip-default-selected"),
                               (proof.LARGEST, "4165-chips-largest"), (proof.CHIPS, "4165-anything")):
            with self.subTest(name=name):
                self.assertEqual(label("after", selector, name, True), "other")
        self.assertEqual(label("after", proof.MARKS, "Synthesized Event", False), "xctest")
        self.assertEqual(label("after", proof.MARKS, "kXCTAttachmentLegacyScreenImageData", False), "xctest")
        self.assertEqual(label("before", proof.MARKS, proof.ISSUE+"No NFC selected", True), "BF3")
        self.assertEqual(label("before", proof.MARKS, "UI Snapshot", False), "BF-other")
        self.assertEqual(label("before", proof.BEFORE_LARGEST, "4165-before-largest-open", True), "BF2")

    def test_launch_text_size_per_test(self):
        ax5, xxxl = "UICTContentSizeCategoryAccessibilityXXXL", "UICTContentSizeCategoryXXXL"
        self.assertEqual(proof.LAUNCH, {proof.MATERIAL: None, proof.EXTRA: xxxl, proof.LARGEST: ax5, proof.MARKS: ax5,
                                        proof.CHIPS: xxxl, proof.BEFORE_DEFAULT: None, proof.BEFORE_LARGEST: ax5})
        self.assertTrue(all(s in proof.LAUNCH for v in proof.ORDER for g in proof.groups(v).values() for s in g))

    def test_open_items_mirror_amendment_carry_over_without_dr05(self):
        text = json.dumps(proof.OPEN)
        self.assertNotIn("DR-05", text)
        self.assertTrue(proof.OPEN["nonExhaustive"])
        for key in ("H4165D-01", "DR-4165-15", "D4165V5-01", "D4165V5-02", "D4165V5-05", "DR-4165I-01",
                    "DR-4165I-02", "B4165D-07", "file_length residual (675 lines) NOT accepted", "B4165D-11",
                    "R-a not accepted", "R-b not accepted", "B4165I-08"):
            with self.subTest(key=key):
                self.assertIn(key, text)

    def test_groups_run_each_first_attempt_test_once(self):
        self.assertEqual(proof.groups("after")["strict"], proof.FIRST_ATTEMPT)
        self.assertEqual(len(set(proof.FIRST_ATTEMPT)), 5)
        self.assertEqual(proof.groups("before")["harness"], [proof.BEFORE_DEFAULT, proof.BEFORE_LARGEST, proof.MARKS])

    def test_unfrozen_inputs_fail_closed(self):
        old = proof.DAY, proof.AMENDMENT
        try:
            proof.DAY, proof.AMENDMENT = "", ""
            with self.assertRaises(ValueError):
                proof.utc_day("test")
            with self.assertRaises(ValueError):
                proof.admit({}, "0"*40, "1")
            proof.AMENDMENT = "0"*64
            with self.assertRaisesRegex(ValueError, "not the frozen 232825ca"):
                proof.admit({}, "0"*40, "1")
        finally:
            proof.DAY, proof.AMENDMENT = old


class ImageTests(unittest.TestCase):
    def write(self, data):
        handle = tempfile.NamedTemporaryFile(suffix=".png", delete=False)
        handle.write(data)
        handle.close()
        self.addCleanup(os.unlink, handle.name)
        return Path(handle.name)

    def largest_entries(self):
        names = proof.expected_for(proof.LARGEST)
        entries = []
        for number, (name, text) in enumerate(sorted(names.items())):
            data = b"record" if text else png(12, 26)+bytes([number])
            if name == "4165-more-largest-last-choice":
                data = png(12, 26)+bytes([sorted(names).index("4165-more-largest-open")])
            path = self.write(data)
            entries.append(dict(name=name, title=name+(".txt" if text else ".png"), file=str(path), fileValid=True,
                                direct=True, owner=proof.LARGEST+"()", exportDeviceId="UDID",
                                configurationName="Default", failure=False,
                                sha256=hashlib.sha256(data).hexdigest()))
        return entries

    def verify_largest(self, family):
        entries = self.largest_entries()
        old = proof.SCREENS, proof.png, proof.verify_reveals, proof.verify_dismissal
        proof.SCREENS, proof.png = {family: (12, 26)}, lambda path, family: (12, 26)
        proof.verify_reveals = proof.verify_dismissal = lambda *a: None
        self.addCleanup(os.chdir, os.getcwd())
        with tempfile.TemporaryDirectory() as root:
            os.chdir(root)
            Path("mobile").mkdir()
            Path("mobile/PrintFarmer.xctestplan").write_text(json.dumps({"configurations": [{"name": "Default"}]}))
            reveal = Path(root, "reveal.txt")
            reveal.write_text("x: true")
            entries.append(dict(name=proof.NO_NFC_REVEAL, title=proof.NO_NFC_REVEAL+".txt", file=str(reveal),
                                fileValid=True, direct=True, owner=proof.LARGEST+"()", exportDeviceId="UDID",
                                configurationName="Default", failure=False, sha256="r"))
            try:
                proof.verify_images(Path(root), "UDID", family, proof.LARGEST, entries)
            finally:
                proof.SCREENS, proof.png, proof.verify_reveals, proof.verify_dismissal = old
        return next(e for e in entries if e["name"] == "4165-more-largest-last-choice")

    def test_iphone_largest_last_choice_must_differ_from_open(self):
        with self.assertRaisesRegex(ValueError, "Last choice identical to open menu"):
            self.verify_largest("iPhone")

    def test_ipad_largest_identical_last_choice_and_open_pass_with_diagnostic(self):
        # Hosted iPad run 17189870634: the whole AX5 menu fits, so last-choice and open are byte-identical.
        self.assertTrue(self.verify_largest("iPad")["lastChoiceEqualsOpen"])


    def test_screenshot_dimensions(self):
        old = proof.SCREENS
        proof.SCREENS = {"iPhone": (12, 26)}
        try:
            self.assertEqual(proof.screenshot(self.write(png(12, 26)), "iPhone"), "png")
            self.assertEqual(proof.screenshot(self.write(jpeg(12, 26)), "iPhone"), "jpeg")
            for data in (png(26, 12), jpeg(26, 12), b"\xff\xd8\xff\xe0rest", b"\xff\xd8\xff\xd9"):
                with self.subTest(data=data[:12]), self.assertRaises(ValueError):
                    proof.screenshot(self.write(data), "iPhone")
        finally:
            proof.SCREENS = old


PHONE_JPEG = jpeg(*proof.SCREENS["iPhone"])


class CollectTests(unittest.TestCase):
    """H4165K-02: a negative capture keeps every produced attachment, and one failure never stops the group."""

    def setUp(self):
        root = tempfile.TemporaryDirectory()
        self.addCleanup(root.cleanup)
        self.addCleanup(os.chdir, os.getcwd())
        os.chdir(root.name)
        Path("mobile").mkdir()
        Path("mobile/PrintFarmer.xctestplan").write_text(json.dumps({"configurations": [{"name": "Default"}]}))
        saved = [(proof, "utc_day"), (proof.ownership, "destination"), (proof.subprocess, "run"),
                 (proof.native, "export_bundle"), (proof, "verified_destination")]
        for owner, name in saved:
            self.addCleanup(setattr, owner, name, getattr(owner, name))
        proof.utc_day = proof.ownership.destination = lambda *a: None
        proof.subprocess.run = lambda *a, **k: types.SimpleNamespace(returncode=65)
        proof.verified_destination = lambda *a: {"osVersion": "27.2", "osBuildNumber": "24B8117"}

        def export(mobile, current, bundle):
            if "testFilamentFilterChips" in str(current):
                raise AttributeError("export broke")
            exports = current/"exports"
            exports.mkdir()
            items = []
            # Hosted exports list newest first.
            for title, data, failure, stamp in ((proof.ISSUE+"No NFC selected.jpeg", PHONE_JPEG, False, 20.5),
                                                ("kXCTAttachmentLegacyScreenImageData.jpeg", b"\xff\xd8\xfftwo",
                                                 True, 10.25)):
                (exports/(title.replace(" ", "_"))).write_bytes(data)
                items.append(dict(suggestedHumanReadableName=title, exportedFileName=title.replace(" ", "_"),
                                  deviceId="UDID", configurationName="Default", isAssociatedWithFailure=failure,
                                  timestamp=stamp))
            (exports/"manifest.json").write_text(json.dumps([dict(testIdentifier=proof.MARKS+"()",
                                                                   attachments=items)]))
        proof.native.export_bundle = export

    def test_missing_attachment_fails_but_keeps_produced_metadata_and_group_continues(self):
        out = Path("evidence/after/strict")
        out.mkdir(parents=True)
        metadata = dict(family="iPhone", udid="UDID", tree=proof.HEAD_TREE)
        with self.assertRaisesRegex(ValueError, "negative or incomplete"):
            proof.collect("after", "strict", [proof.MARKS, proof.CHIPS], Path("mobile"), out, metadata, lambda: None)
        first, second = json.loads((out/"methods.json").read_text())
        self.assertEqual(first["status"], "negative-or-incomplete")
        self.assertIn("Missing direct evidence: "+proof.ISSUE+"ABS and No NFC selected", first["reason"])
        self.assertEqual((second["selector"], second["status"]), (proof.CHIPS, "negative-or-incomplete"))
        self.assertTrue(second["reason"].startswith("AttributeError"))
        kept = json.loads((out/("01-"+proof.MARKS.split("/")[1])/"attachments.json").read_text())
        self.assertEqual([(a["label"], a["kind"], a["runtimeBuild"], a["destinationVerified"], a["manifestIndex"],
                           a["timestamp"], a["appTree"], a["launchContentSize"]) for a in kept],
                         [("A8", "jpeg", "24B8117", True, 1, 20.5, proof.APP_TREES["after"],
                           "UICTContentSizeCategoryAccessibilityXXXL"),
                          ("xctest", "other", "24B8117", True, 2, 10.25, proof.APP_TREES["after"],
                           "UICTContentSizeCategoryAccessibilityXXXL")])
        self.assertEqual(kept[0]["sha256"], hashlib.sha256(PHONE_JPEG).hexdigest())
        self.assertFalse((out/"02-testFilamentFilterChipsScrollOnOneLineAtLargeType/attachments.json").exists())


# Every direct title in hosted phone run 50623882494 (ae0a3ba7), with the name the test passed to XCTest and the
# label that run recorded under the ae0a3ba7 normalization.
RUN_50623882494 = [
    ('after', proof.MATERIAL, '4165-chip-default-deselected_0_5FCDA4FB-B106-4704-AF28-FB18020CFBBC.png',
     '4165-chip-default-deselected', 'other'),
    ('after', proof.MATERIAL, '4165-chip-default-selected_0_F127D6D6-FD7E-4049-9782-256490823953.png',
     '4165-chip-default-selected', 'other'),
    ('after', proof.MATERIAL, '4165-more-default-selected_0_E43D8376-ECFA-47DC-8153-95EF5CF781D3.png',
     '4165-more-default-selected', 'A2'),
    ('after', proof.MATERIAL, '4165-more-default-open_0_83DB9E49-D47A-4CDF-ABA7-39EEF1B34DB5.png',
     '4165-more-default-open', 'A1'),
    ('after', proof.MATERIAL, '4165-chips-default_0_5CE76FA4-A3DD-4704-8EE4-41C85F9AEF64.png',
     '4165-chips-default', 'other'),
    ('after', proof.EXTRA, '4165-more-extra-large-selected_0_91B5611A-AE43-4009-AF68-BF9A1706F6BD.png',
     '4165-more-extra-large-selected', 'A3'),
    ('after', proof.EXTRA, '4165-more-reveal-inventory.filter.material_0_7C5FC76E-7046-4A51-91C7-421375310890.PETG',
     '4165-more-reveal-inventory.filter.material.PETG', 'A9'),
    ('after', proof.EXTRA, '4165-more-extra-large-filtered_0_4ED988FE-0A8F-4B02-9A1A-81CF0F5148D4.png',
     '4165-more-extra-large-filtered', 'A9'),
    ('after', proof.EXTRA, '4165-more-reveal-inventory.filter.material_0_FE7E8B7D-8976-4069-BBCC-E51AE8918B07.PETG',
     '4165-more-reveal-inventory.filter.material.PETG', 'A9'),
    ('after', proof.EXTRA, '4165-more-extra-large-dismissal_0_D450C37F-8405-4C42-9365-602DC9C9CD75.txt',
     '4165-more-extra-large-dismissal', 'A9'),
    ('after', proof.EXTRA, '4165-more-extra-large-last-choice_0_263246D2-6534-4375-9665-03A1B0C0E2C9.png',
     '4165-more-extra-large-last-choice', 'A9'),
    ('after', proof.EXTRA, '4165-more-reveal-inventory.filter_0_3D6FF325-FCEA-4D1C-A43F-B634F84BF913.no-nfc',
     '4165-more-reveal-inventory.filter.no-nfc', 'A9'),
    ('after', proof.EXTRA, '4165-more-reveal-inventory.filter.material_0_490FA577-868B-4896-B48E-33B2465274CD.TPU',
     '4165-more-reveal-inventory.filter.material.TPU', 'A9'),
    ('after', proof.EXTRA, '4165-more-reveal-inventory.filter.material_0_2FDAC6BF-D968-420D-888A-B4628D5F81A5.PETG',
     '4165-more-reveal-inventory.filter.material.PETG', 'A9'),
    ('after', proof.EXTRA, '4165-more-reveal-inventory.filter.material_0_CB789A92-3C7A-42B0-A50D-EF2B7F3F7560.ASA',
     '4165-more-reveal-inventory.filter.material.ASA', 'A9'),
    ('after', proof.EXTRA, '4165-more-reveal-inventory.filter.material_0_B1FFA512-C304-4FEF-AB36-1E3061185923.ABS',
     '4165-more-reveal-inventory.filter.material.ABS', 'A9'),
    ('after', proof.EXTRA, '4165-more-extra-large-open_0_619EE713-3B22-4988-A966-115CAFE98E07.png',
     '4165-more-extra-large-open', 'A9'),
    ('after', proof.EXTRA, '4165-chips-extra-large_0_8F72DDB5-FE80-4CE8-BAF9-0C6963985571.png',
     '4165-chips-extra-large', 'A9'),
    ('after', proof.LARGEST, '4165-more-largest-selected_0_2F3E1168-3298-42B2-823C-D87DFDC4A7C6.png',
     '4165-more-largest-selected', 'A6'),
    ('after', proof.LARGEST, '4165-more-reveal-inventory.filter.material_0_0D775EEC-91FD-4746-86F4-F4F94B78CE2A.PETG',
     '4165-more-reveal-inventory.filter.material.PETG', 'A5-support'),
    ('after', proof.LARGEST, '4165-more-largest-filtered_0_8E2085EA-18D1-43E9-A744-61FA18E5EEA2.png',
     '4165-more-largest-filtered', 'A7'),
    ('after', proof.LARGEST, '4165-more-reveal-inventory.filter.material_0_B1483C66-DE62-4D5F-AFE5-EED52C18FDB4.PETG',
     '4165-more-reveal-inventory.filter.material.PETG', 'A5-support'),
    ('after', proof.LARGEST, '4165-more-largest-dismissal_0_9849FB33-7D36-4AFB-817F-B50798E3BA5E.txt',
     '4165-more-largest-dismissal', 'A7'),
    ('after', proof.LARGEST, '4165-more-largest-last-choice_0_729D44EA-1095-4A5D-8188-3192194A18BF.png',
     '4165-more-largest-last-choice', 'A5'),
    ('after', proof.LARGEST, '4165-more-reveal-inventory.filter_0_7943489A-6A41-4B8D-B061-783BBA989C87.no-nfc',
     '4165-more-reveal-inventory.filter.no-nfc', 'A5-support'),
    ('after', proof.LARGEST, '4165-more-reveal-inventory.filter.material_0_9A2BE31A-3276-46F4-BB8B-5992F74C9F5D.TPU',
     '4165-more-reveal-inventory.filter.material.TPU', 'A5-support'),
    ('after', proof.LARGEST, '4165-more-reveal-inventory.filter.material_0_C45A0374-1C73-4233-BFBE-7813BAA8FD0D.PETG',
     '4165-more-reveal-inventory.filter.material.PETG', 'A5-support'),
    ('after', proof.LARGEST, '4165-more-reveal-inventory.filter.material_0_976B106D-D3F7-40BE-9B54-D5F6DE4F0DCB.ASA',
     '4165-more-reveal-inventory.filter.material.ASA', 'A5-support'),
    ('after', proof.LARGEST, '4165-more-reveal-inventory.filter.material_0_A7D757C8-741C-46EA-8D69-F3D79D28EB33.ABS',
     '4165-more-reveal-inventory.filter.material.ABS', 'A5-support'),
    ('after', proof.LARGEST, '4165-more-largest-open_0_44C64EA5-FBAF-4BF3-A8CB-F009373E70C7.png',
     '4165-more-largest-open', 'A4'),
    ('after', proof.LARGEST, '4165-chips-largest_0_736E8C93-13B4-4C32-BC91-88C65C5B2654.png',
     '4165-chips-largest', 'other'),
    ('after', proof.MARKS, 'Issue 4199 More menu AX5 ABS and No NFC selected_0_771426BE-7003-4C57-8584-BB079CA9E097.png',
     'Issue 4199 More menu AX5 ABS and No NFC selected', 'A8'),
    ('after', proof.MARKS, 'Issue 4199 More menu AX5 No NFC selected_0_81AFEE9B-EA9D-4681-A585-CA1F4633F1CE.png',
     'Issue 4199 More menu AX5 No NFC selected', 'A8'),
    ('before', proof.BEFORE_DEFAULT, '4165-before-default-open_0_FFD32C89-4068-4959-8EBD-2EB41B05E2ED.png',
     '4165-before-default-open', 'BF1'),
    ('before', proof.BEFORE_DEFAULT, '4165-before-default-open-identity_0_8B3C54B6-596E-4D6B-9D63-A9F57689769C.txt',
     '4165-before-default-open-identity', 'BF1'),
    ('before', proof.BEFORE_LARGEST, '4165-before-largest-open_0_1E590F37-B09E-44D5-BD27-4F150C05C19E.png',
     '4165-before-largest-open', 'BF2'),
    ('before', proof.BEFORE_LARGEST, '4165-before-largest-open-identity_0_CFD8933A-DC14-40A9-A5D0-BDF15F217397.txt',
     '4165-before-largest-open-identity', 'BF2'),
    ('before', proof.MARKS, 'Issue 4199 More menu AX5 ABS and No NFC selected_0_D6D68F29-EC48-4601-AC49-32BE0FB7A1FF.png',
     'Issue 4199 More menu AX5 ABS and No NFC selected', 'BF3'),
    ('before', proof.MARKS, 'Issue 4199 More menu AX5 No NFC selected_0_626489D2-2C8D-4A07-97CD-51303E723411.png',
     'Issue 4199 More menu AX5 No NFC selected', 'BF3'),
]


# Receipt 17F473C5-C6F7-4F86-A92D-48D284E4C2D0.txt (sha256 71be13ea...) from that run's After selector 03.
NO_NFC_RECEIPT = ("inventory.filter.no-nfc (16.0, 669.0, 361.0, 126.0) in (16.0, 134.0, 361.0, 520.0): false\n"
                  "inventory.filter.no-nfc (16.0, 518.0, 361.0, 126.0) in (16.0, 134.0, 361.0, 520.0): true")


class NameTests(unittest.TestCase):
    """RUN4165-01: XCTest's uniquifier precedes the last "." of a dotted attachment name."""

    def test_every_hosted_title_normalizes_to_the_attachment_name(self):
        self.assertEqual(len(RUN_50623882494), 39)
        for _, _, title, name, _ in RUN_50623882494:
            with self.subTest(title=title):
                self.assertEqual(proof.attachment_name(title), name)
        uid = "7943489A-6A41-4B8D-B061-783BBA989C87"
        for title, name in (("a_0_"+uid, "a"), ("a_12_"+uid+".mp4", "a"), ("a.png", "a"), ("a.b", "a.b"), ("a", "a")):
            with self.subTest(title=title):
                self.assertEqual(proof.attachment_name(title), name)

    def test_recomputed_labels_match_the_run_except_the_largest_no_nfc_reveal(self):
        for variant, selector, title, _, recorded in RUN_50623882494:
            name = proof.attachment_name(title)
            expected = "A5" if (selector, name) == (proof.LARGEST, proof.NO_NFC_REVEAL) else recorded
            with self.subTest(title=title):
                self.assertEqual(proof.label_for(variant, selector, name, True), expected)
        labels = [proof.label_for(v, s, proof.attachment_name(t), True) for v, s, t, _, _ in RUN_50623882494
                  if proof.attachment_name(t).startswith(proof.REVEAL)]
        self.assertEqual(sorted(labels), ["A5"]+["A5-support"]*6+["A9"]*7)

    def selector_03(self, root, receipt):
        exports = Path(root, "exports")
        exports.mkdir()
        items = []
        for number, (_, selector, title, _, _) in enumerate(RUN_50623882494):
            if selector != proof.LARGEST:
                continue
            raw = "17F473C5-C6F7-4F86-A92D-48D284E4C2D0.txt" if "no-nfc" in title else "%d.bin" % number
            data = receipt if "no-nfc" in title else ("x: false\nx: true" if ".png" not in title else "png")
            Path(exports, raw).write_text(data)
            items.append(dict(suggestedHumanReadableName=title, exportedFileName=raw))
        Path(exports, "manifest.json").write_text(json.dumps([dict(testIdentifier=proof.LARGEST+"()",
                                                                   attachments=items)]))
        self.addCleanup(os.chdir, os.getcwd())
        os.chdir(root)
        entries = proof.inventory(Path(root), "UDID", "iPhone", proof.LARGEST, "after", "T")
        reveals = [dict(e, text=Path(e["file"]).read_text()) for e in entries if e["name"].startswith(proof.REVEAL)]
        return entries, reveals

    def test_inventory_names_and_labels_the_hosted_no_nfc_reveal_and_it_passes(self):
        with tempfile.TemporaryDirectory() as root:
            entries, reveals = self.selector_03(root, NO_NFC_RECEIPT)
            nfc, = [e for e in entries if e["name"] == proof.NO_NFC_REVEAL]
            self.assertEqual((nfc["label"], nfc["sha256"]), ("A5", hashlib.sha256(NO_NFC_RECEIPT.encode()).hexdigest()))
            self.assertEqual(len(entries), 13)
            proof.verify_reveals(reveals, "iPhone", proof.LARGEST)

    def test_inventory_still_rejects_a_no_nfc_reveal_without_not_drawn(self):
        with tempfile.TemporaryDirectory() as root:
            _, reveals = self.selector_03(root, NO_NFC_RECEIPT.splitlines()[1])
            with self.assertRaisesRegex(ValueError, "No NFC reveal did not record not-drawn then drawn"):
                proof.verify_reveals(reveals, "iPhone", proof.LARGEST)

    def test_unnormalized_direct_name_fails_closed(self):
        title = "4165-more-reveal-inventory.filter_0_7943489A-6A41-4B8D-B061-783BBA989C87.no-nfc.txt"
        self.addCleanup(os.chdir, os.getcwd())
        with tempfile.TemporaryDirectory() as root:
            os.chdir(root)
            Path("mobile").mkdir()
            Path("mobile/PrintFarmer.xctestplan").write_text(json.dumps({"configurations": [{"name": "Default"}]}))
            Path("r.txt").write_text(NO_NFC_RECEIPT)
            entry = dict(name=proof.attachment_name(title), title=title, file="r.txt", fileValid=True, direct=True,
                         owner=proof.LARGEST+"()", exportDeviceId="UDID", configurationName="Default", failure=False)
            with self.assertRaisesRegex(ValueError, "Unnormalized attachment name "+title):
                proof.verify_images(Path(root), "UDID", "iPhone", proof.LARGEST, [entry])


@unittest.skipUnless(os.environ.get("I2P_LOCAL_TREES") == "1", "needs local candidate objects")
class TreeTests(unittest.TestCase):
    def test_every_variant_rebuilds_its_pinned_tree(self):
        # The workflow runs proof.py from the repository root; git apply ignores paths outside the cwd.
        self.addCleanup(os.chdir, os.getcwd())
        os.chdir(proof.git("rev-parse", "--show-toplevel"))
        with tempfile.TemporaryDirectory() as root:
            env = dict(os.environ, GIT_INDEX_FILE=root+"/index")
            for variant in proof.ORDER:
                with self.subTest(variant=variant):
                    self.assertEqual(proof.build_tree(variant, env), proof.VARIANTS[variant][1])
        proof.pair_check()


if __name__ == "__main__":
    unittest.main()
