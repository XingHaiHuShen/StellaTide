"""Build and verify local Apple silicon kits with Python 3.10+ and .NET 10."""

import hashlib
import json
from pathlib import Path
import struct
import subprocess
from tempfile import TemporaryDirectory
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo


ROOT = Path(__file__).resolve().parents[1]


def check_code_directory(directory, code):
    # .NET 10 uses a single SHA-256 CodeDirectory. Verify the actual signed
    # pages as well as the CS_ADHOC marker, including the last partial page.
    tag, span, _, flags, hashes, _, _, count, limit, width, algorithm, _, shift = (
        struct.unpack_from(">9I4B", directory))
    page = 1 << shift
    if (tag != 0xFADE0C02 or not flags & 2 or (width, algorithm) != (32, 2)
            or limit != len(code) or count != (limit + page - 1) // page
            or not 44 <= hashes <= hashes + count * width <= span <= len(directory)):
        raise ValueError("Invalid SDK ad-hoc code directory")
    for start in range(0, limit, page):
        if hashlib.sha256(code[start:start + page]).digest() != directory[hashes:hashes + width]:
            raise ValueError("Mach-O signature does not match the executable")
        hashes += width


def check_macho(binary):
    # This verifies the SDK's executable, not an Apple Developer ID, a sealed
    # .app bundle, notarization or whether Gatekeeper will allow launch.
    if len(binary) < 32:
        raise ValueError("Truncated Mach-O header")
    magic, cpu, _, kind, count, size = struct.unpack_from("<6I", binary)
    if (magic, cpu, kind) != (0xFEEDFACF, 0x0100000C, 2):
        raise ValueError("Expected an arm64 Mach-O executable")
    pos = 32
    end = pos + size
    for _ in range(count):
        if pos + 8 > end or end > len(binary):
            raise ValueError("Truncated Mach-O load commands")
        command, length = struct.unpack_from("<II", binary, pos)
        if length < 8 or pos + length > end:
            raise ValueError("Invalid Mach-O load command")
        if command == 0x1D and length == 16:  # LC_CODE_SIGNATURE
            start, extent = struct.unpack_from("<II", binary, pos + 8)
            if start < end or start + extent != len(binary) or extent < 12:
                break
            signature = memoryview(binary)[start:]
            magic, total, slots = struct.unpack_from(">III", signature)
            if magic != 0xFADE0CC0 or not 12 + slots * 8 <= total <= extent:
                break
            for index in range(slots):
                slot, offset = struct.unpack_from(">II", signature, 12 + index * 8)
                if slot == 0 and 12 + slots * 8 <= offset <= total - 44:
                    check_code_directory(signature[offset:total], memoryview(binary)[:start])
                    return
            break
        pos += length
    raise ValueError("Missing SDK ad-hoc code signature")


def runtime_pack(obj):
    # Use the exact runtime in the bundle, even with several SDK patches installed.
    assets = json.loads((obj / "project.assets.json").read_bytes())
    deps, = obj.rglob(f"{obj.name}.deps.json")
    libraries = json.loads(deps.read_bytes())["libraries"]
    pack, = (key.removeprefix("runtimepack.").lower() for key in libraries
             if key.startswith("runtimepack.Microsoft.NETCore.App.Runtime.osx-arm64/"))
    for folder in assets["packageFolders"]:
        path = Path(folder) / pack
        if path.is_dir():
            return path
    raise FileNotFoundError(f"Cannot locate the notices for {pack}")


def build(work, project, executable):
    app = project.stem
    tests = ROOT / "tests" / f"{app}.Tests" / f"{app}.Tests.csproj"
    subprocess.run(["dotnet", "test", tests, "-c", "Release",
                    "--artifacts-path", work / "tests"], cwd=ROOT, check=True)
    subprocess.run([
        "dotnet", "publish", project, "-c", "Release", "-r", "osx-arm64",
        "--self-contained", "true", "--artifacts-path", work, "-o", work / "out",
        "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true",
        "-p:EnableCompressionInSingleFile=true", "-p:PublishTrimmed=false", "-p:DebugType=None",
    ], cwd=ROOT, check=True)
    runtime = runtime_pack(work / "obj" / app)
    return {
        executable: work / "out" / app,
        "README.zh-CN.md": project.parent / "README.zh-CN.md",
        "README.md": project.parent / "README.md",
        "LICENSE": ROOT / "LICENSE",
        "DOTNET-LICENSE.txt": runtime / "LICENSE.TXT",
        "THIRD-PARTY-NOTICES.txt": runtime / "THIRD-PARTY-NOTICES.TXT",
    }


def file_bytes(name, source):
    if isinstance(source, Path):
        if source.is_symlink() or not source.is_file():
            raise ValueError(f"Invalid input for {name}")
        source = source.read_bytes()
    if not source:
        raise ValueError(f"Invalid input for {name}")
    return source


def pack(output, folder, executable, files):
    # The standalone diagnostic is a flat executable. Finder apps need an
    # additional signature over the assembled bundle on macOS.
    if "/" in executable:
        raise ValueError("The flat kit cannot sign an app bundle")
    if executable not in files:
        raise ValueError("Missing executable")
    with ZipFile(output, "x") as archive:
        for name, source in files.items():
            info = ZipInfo(f"{folder}/{name}")
            # Finder needs Unix mode bits even when building the ZIP on Windows.
            info.create_system = 3
            info.external_attr = (0o100755 if name == executable else 0o100644) << 16
            archive.writestr(info, file_bytes(name, source), compress_type=ZIP_DEFLATED)
    with ZipFile(output) as archive:
        if archive.namelist() != [f"{folder}/{name}" for name in files]:
            raise ValueError("Invalid ZIP contents")
        for name in files:
            info = archive.getinfo(f"{folder}/{name}")
            mode = 0o100755 if name == executable else 0o100644
            if info.create_system != 3 or info.external_attr >> 16 != mode:
                raise ValueError(f"Invalid ZIP permissions for {name}")
            data = archive.read(info)  # Also verifies the ZIP entry CRC.
            if name == executable:
                check_macho(data)


def create_kit(project, destination, folder, executable, *, packager=pack, version=None):
    name = f"{folder}-{version}" if version else folder
    archive = ROOT / "artifacts" / destination / f"{name}-arm64.zip"
    if archive.resolve() != archive:
        raise ValueError("Kit output must not be a link")
    with TemporaryDirectory(prefix=f"stellatide-{destination}-", ignore_cleanup_errors=True) as work:
        files = build(Path(work), project, executable)
        archive.parent.mkdir(parents=True, exist_ok=True)
        # Stage on the destination drive so only a verified ZIP replaces an earlier kit.
        with TemporaryDirectory(dir=archive.parent, ignore_cleanup_errors=True) as stage:
            output = Path(stage) / archive.name
            packager(output, folder, executable, files)
            output.replace(archive)
    print(archive.relative_to(ROOT))
    print("SHA-256", hashlib.sha256(archive.read_bytes()).hexdigest())
