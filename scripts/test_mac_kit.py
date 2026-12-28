"""Exercise the local Mac packaging scripts without launching .NET or Codex."""

import hashlib
from io import BytesIO
from pathlib import Path
import plistlib
import runpy
import struct
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest
from zipfile import ZipFile

from mac_kit import ROOT, check_macho, pack


PREVIEW = runpy.run_path(str(ROOT / "scripts" / "pack-mac-preview.py"))


def signed_fixture():
    # Minimal synthetic Mach-O header, one load command, a full page and
    # a partial page. No executable code or signing credentials involved.
    size = 4096 + 20
    directory = struct.pack(">9I4B4x", 0xFADE0C02, 44 + 64, 0x20001, 2, 44, 0,
                            0, 2, size, 32, 2, 0, 12)
    signature = struct.pack(">5I", 0xFADE0CC0, 20 + len(directory) + 64, 1, 0, 20)
    header = struct.pack("<8I", 0xFEEDFACF, 0x0100000C, 0, 2, 1, 16, 0, 0)
    command = struct.pack("<4I", 0x1D, 16, size, len(signature) + len(directory) + 64)
    data = (header + command).ljust(size, b"x")
    return (data + signature + directory
            + hashlib.sha256(data[:4096]).digest() + hashlib.sha256(data[4096:]).digest())


class MacKitTests(unittest.TestCase):
    def test_rejects_invalid_or_changed_executables(self):
        binary = signed_fixture()
        check_macho(binary)
        for offset in (4, 32, 100, 4097, -1):  # CPU, signature command, both pages, digest
            with self.subTest(offset=offset), self.assertRaises(ValueError):
                invalid = bytearray(binary)
                invalid[offset] ^= 1
                check_macho(invalid)
        for end in (0, 32, 4100, -1):
            with self.subTest(end=end), self.assertRaises(ValueError):
                check_macho(binary[:end])

    def test_sdk_signature_alone_cannot_pass_for_a_signed_app(self):
        executable = PREVIEW["EXECUTABLE"]
        files = {executable: signed_fixture()}
        with self.assertRaisesRegex(ValueError, "flat kit"):
            pack(BytesIO(), PREVIEW["FOLDER"], executable, {**files, **PREVIEW["resources"]()})
        with TemporaryDirectory(ignore_cleanup_errors=True) as work:
            root = Path(work)
            PREVIEW["assemble"](root, files)
            check_macho((root / executable).read_bytes())
            with self.assertRaisesRegex(ValueError, "resource seal"):
                PREVIEW["verify"](root)

    def test_stable_app_keeps_the_preview_identity_and_one_executable(self):
        self.assertEqual(PREVIEW["FOLDER"], "StellaTide-Mac")
        with TemporaryDirectory(ignore_cleanup_errors=True) as work:
            root = Path(work)
            contents = root / PREVIEW["CONTENTS"]
            PREVIEW["assemble"](root, {PREVIEW["EXECUTABLE"]: signed_fixture()})
            info = plistlib.loads((contents / "Info.plist").read_bytes())
            self.assertIs(info["LSUIElement"], True)
            self.assertEqual(info["LSMinimumSystemVersion"], "15.0")
            self.assertEqual(info["CFBundleIdentifier"], "com.xinghaihushen.stellatide.mac.preview")
            self.assertEqual(info["CFBundleVersion"], info["CFBundleShortVersionString"])
            self.assertEqual(info["CFBundleVersion"], PREVIEW["project_version"]())
            expected = contents / "MacOS" / info["CFBundleExecutable"]
            self.assertEqual(list((contents / "MacOS").iterdir()), [expected])
            if sys.platform == "darwin":
                self.assertEqual(expected.stat().st_mode & 0o777, 0o755)
            icon = (contents / "Resources" / info["CFBundleIconFile"]).read_bytes()
            self.assertEqual(struct.unpack_from(">4sI", icon), (b"icns", len(icon)))
            source = (ROOT / "assets" / "brand" / "StellaTide.ico").read_bytes()
            sizes = {b"icp4": 16, b"icp5": 32, b"icp6": 64, b"ic07": 128, b"ic08": 256}
            pos = 8
            for _ in range(5):
                tag, length = struct.unpack_from(">4sI", icon, pos)
                side = sizes.pop(tag)
                png = icon[pos + 8:pos + length]
                self.assertEqual(struct.unpack_from(">II", png, 16), (side, side))
                self.assertIn(png, source)
                pos += length
            self.assertEqual(pos, len(icon))
            with self.assertRaises(ValueError):
                PREVIEW["make_icns"](source[:-1])

    @unittest.skipUnless(sys.platform == "darwin", "Requires Apple codesign and ditto")
    def test_native_bundle_signature_survives_zip_extraction(self):
        with TemporaryDirectory(ignore_cleanup_errors=True) as work:
            root = Path(work)
            binary = root / "test-app"
            subprocess.run(["/usr/bin/clang", "-x", "c", "-", "-o", binary],
                           input=b"int main(void) { return 0; }", check=True)
            subprocess.run(["/usr/bin/codesign", "--force", "--sign", "-", binary], check=True)
            files = {PREVIEW["EXECUTABLE"]: binary}
            # A valid signature on a standalone binary does not seal the enclosing app.
            subprocess.run(["/usr/bin/codesign", "--verify", "--strict", binary], check=True)
            PREVIEW["assemble"](root / "before", files)
            app = root / "before" / "StellaTide.app"
            self.assertNotEqual(subprocess.run(["/usr/bin/codesign", "--verify", "--strict", app],
                                               capture_output=True).returncode, 0)
            PREVIEW["pack_app"](root / "test.zip", PREVIEW["FOLDER"], PREVIEW["EXECUTABLE"], files)
            with ZipFile(root / "test.zip") as archive:
                self.assertIn(f'{PREVIEW["FOLDER"]}/{PREVIEW["CONTENTS"]}/_CodeSignature/CodeResources',
                              archive.namelist())

    def test_diagnostic_kit_keeps_the_flat_executable(self):
        path = BytesIO()
        name = "StellaTide-MacCheck"
        pack(path, name, name, {name: signed_fixture(), "README.md": b"manual"})
        with ZipFile(path) as archive:
            self.assertEqual(archive.namelist(), [f"{name}/{name}", f"{name}/README.md"])
            self.assertEqual(archive.getinfo(f"{name}/{name}").create_system, 3)
            self.assertEqual(archive.getinfo(f"{name}/README.md").external_attr >> 16, 0o100644)


if __name__ == "__main__":
    unittest.main()
