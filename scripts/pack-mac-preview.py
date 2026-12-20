"""Assemble and sign the menu bar preview on an Apple silicon Mac."""

import platform
import plistlib
import re
import struct
import subprocess
import sys
from xml.etree import ElementTree

from mac_kit import ROOT, create_kit, file_bytes


PROJECT = ROOT / "src" / "StellaTide.Mac" / "StellaTide.Mac.csproj"
FOLDER = "StellaTide-Mac-Preview"
CONTENTS = "StellaTide.app/Contents"
EXECUTABLE = f"{CONTENTS}/MacOS/StellaTide"


def make_icns(ico):
    # The brand ICO already contains PNGs at these native icon sizes.
    types = {16: b"icp4", 32: b"icp5", 64: b"icp6", 128: b"ic07", 256: b"ic08"}
    if len(ico) < 6:
        raise ValueError("Truncated icon header")
    reserved, kind, count = struct.unpack_from("<3H", ico)
    if (reserved, kind) != (0, 1) or len(ico) < 6 + 16 * count:
        raise ValueError("Expected a Windows icon directory")
    chunks = bytearray()
    for index in range(count):
        w, h, size, offset = struct.unpack_from("<BB6xII", ico, 6 + index * 16)
        side = w or 256
        if side not in types or w != h:
            continue
        png = ico[offset:offset + size]
        header = b"\x89PNG\r\n\x1a\n\0\0\0\rIHDR" + struct.pack(">II", side, side)
        if len(png) != size or not png.startswith(header):
            raise ValueError(f"Invalid {side}px icon PNG")
        chunks += struct.pack(">4sI", types.pop(side), size + 8) + png
    if types:
        raise ValueError(f"Missing icon PNG sizes: {list(types)}")
    return struct.pack(">4sI", b"icns", len(chunks) + 8) + chunks


def project_version():
    version = ElementTree.parse(PROJECT).findtext("./PropertyGroup/Version", "")
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version):
        raise ValueError("Set a three-part preview version in the Mac project")
    return version


def resources():
    version = project_version()
    info = {
        "CFBundleDevelopmentRegion": "en",
        "CFBundleDisplayName": "StellaTide",
        "CFBundleExecutable": "StellaTide",
        "CFBundleIconFile": "StellaTide.icns",
        "CFBundleIdentifier": "com.xinghaihushen.stellatide.mac.preview",
        "CFBundleInfoDictionaryVersion": "6.0",
        "CFBundleLocalizations": ["en", "zh-Hans"],
        "CFBundleName": "StellaTide",
        "CFBundlePackageType": "APPL",
        "CFBundleShortVersionString": version,
        "CFBundleVersion": version,
        "LSMinimumSystemVersion": "15.0",
        "LSUIElement": True,
        "NSHighResolutionCapable": True,
    }
    return {
        f"{CONTENTS}/Info.plist": plistlib.dumps(info),
        f"{CONTENTS}/Resources/StellaTide.icns": make_icns(
            (ROOT / "assets" / "brand" / "StellaTide.ico").read_bytes()),
    }


def assemble(root, files):
    for name, source in {**files, **resources()}.items():
        target = root / name
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(file_bytes(name, source))
        target.chmod(0o755 if name == EXECUTABLE else 0o644)


def verify(root):
    contents = root / CONTENTS
    if not (contents / "_CodeSignature" / "CodeResources").is_file():
        raise ValueError("Missing app resource seal")
    if not (root / EXECUTABLE).stat().st_mode & 0o100:
        raise ValueError("Missing executable permission")
    for name, expected in resources().items():
        if (root / name).read_bytes() != expected:
            raise ValueError(f"Unexpected bundle resource: {name}")
    subprocess.run(["/usr/bin/codesign", "--verify", "--deep", "--strict",
                    "--verbose=2", contents.parent], check=True)


def pack_preview(output, folder, executable, files):
    if executable != EXECUTABLE or executable not in files:
        raise ValueError("Missing preview executable")
    root = output.parent / folder
    assemble(root, files)
    # The SDK signs just the Mach-O. Bind Info.plist and the icon to the
    # signature of the complete app before archiving it for Finder.
    subprocess.run(["/usr/bin/codesign", "--force", "--sign", "-", "--timestamp=none",
                    (root / CONTENTS).parent], check=True)
    verify(root)
    subprocess.run(["/usr/bin/ditto", "-c", "-k", "--keepParent", root, output], check=True)
    extracted = output.parent / "extracted"
    subprocess.run(["/usr/bin/ditto", "-x", "-k", output, extracted], check=True)
    verify(extracted / folder)


if __name__ == "__main__":
    if sys.platform != "darwin" or platform.machine() != "arm64":
        raise SystemExit("The menu bar preview needs Apple silicon macOS for bundle signing. "
                         "Use the Mac preview workflow.")
    create_kit(PROJECT, "mac-preview", FOLDER, EXECUTABLE, packager=pack_preview, version=project_version())
