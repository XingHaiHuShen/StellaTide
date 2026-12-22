"""Prepare a Mac prerelease from the exact ZIP tested on a push to main."""

from datetime import datetime, timedelta, timezone
import hashlib
from io import BytesIO
import json
from pathlib import Path
import plistlib
import re
import subprocess
import sys
from xml.etree import ElementTree
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parents[1]
REPO = "XingHaiHuShen/StellaTide"
BRANCH = "main"
WORKFLOW = ".github/workflows/mac-preview.yml"


def check_tag(tag, version):
    if (tag != f"mac-v{version}" or not re.fullmatch(r"0(?:\.(?:0|[1-9][0-9]*)){2}", version)
            or any(int(n) > 2**31 - 1 for n in version.split("."))):
        raise ValueError("Expected a canonical mac-v0.Y.Z tag matching the Mac project version")
    return f"StellaTide-Mac-Preview-{version}-arm64.zip"


def release_notes(tag, package, changes):
    bullets = r"\n+(?:- \S[^\n]*\n)+"
    changes = changes.replace("\r\n", "\n").rstrip("\n")
    if not re.fullmatch(r"## 更新内容" + bullets + r"\n*## What’s new" + bullets, changes + "\n"):
        raise ValueError(f"Expected Chinese and English change lists in docs/releases/{tag}.md")
    url = f"https://github.com/{REPO}/releases/download/{tag}/{package}"
    return f"""**[下载星汐 Mac 试用版 · Download StellaTide Mac Preview {tag[5:]} (Apple silicon ZIP)]({url})**

{changes}

## 安装与更新 · Install or update

适用于 Apple 芯片 Mac，需 macOS 15 或更高版本。首次安装或从 0.1.x 升级时，核对 ZIP 的 SHA-256，退出星汐，解压后用访达把 StellaTide.app 拖到自己可写的文件夹，保留原名并打开。自 0.2.0 起，可在「设置 → 软件更新」里下载新版，再点「重启并更新」。

Requires an Apple silicon Mac running macOS 15 or later. For a first install or an upgrade from 0.1.x, verify the ZIP's SHA-256, quit StellaTide and extract the ZIP. Use Finder to move StellaTide.app into a writable folder, keep its name and open it. Starting with 0.2.0, download new versions in Settings → Software update and click Restart & Update.

此试用版使用 ad hoc 签名，未经 Apple 公证。macOS 可能阻止打开。遇到校验失败、损坏或恶意软件警告时，请停止安装并保留系统安全设置。

This preview is ad hoc signed and has no Apple notarization. macOS may block it. Stop if verification fails or macOS reports damage or malware. Keep system security settings enabled.
"""


def fetch(endpoint):
    return subprocess.check_output(["gh", "api", f"repos/{REPO}/actions/{endpoint}"], timeout=120)


def passed(item):
    return item["status"] == "completed" and item["conclusion"] == "success"


def timestamp(value):
    return datetime.fromisoformat(value.replace("Z", "+00:00"))


def preview_artifact(commit, package, now):
    if not re.fullmatch("[0-9a-f]{40}", commit):
        raise ValueError("Expected the full tagged commit SHA")
    # A PR can have the same commit as a later push. Only the main push can supply the ZIP.
    runs = json.loads(fetch(f"workflows/{Path(WORKFLOW).name}/runs?branch={BRANCH}&event=push"
                            f"&head_sha={commit}&per_page=1"))
    run = next(iter(runs["workflow_runs"]), None)
    if (not run or run["path"] != WORKFLOW or not passed(run) or run["event"] != "push" or run["head_sha"] != commit
            or run["head_branch"] != BRANCH or run["repository"]["full_name"] != REPO
            or run["head_repository"]["full_name"] != REPO):
        raise ValueError("Expected a successful Mac preview push on main for this commit in this repository")

    run_id, attempt = run["id"], run["run_attempt"]
    jobs = json.loads(fetch(f"runs/{run_id}/attempts/{attempt}/jobs"))["jobs"]
    preview = [job for job in jobs if job["name"] == "preview"]
    if (len(preview) != 1 or not passed(preview[0]) or preview[0]["head_sha"] != commit
            or preview[0]["run_id"] != run_id or preview[0]["run_attempt"] != attempt):
        raise ValueError("The preview job must pass on the same commit and attempt")

    result = json.loads(fetch(f"runs/{run_id}/artifacts"))
    if result["total_count"] != 1 or len(result["artifacts"]) != 1:
        raise ValueError("Expected exactly one Mac preview artifact")
    artifact = result["artifacts"][0]
    source = artifact["workflow_run"]
    created = timestamp(artifact["created_at"])
    # Artifacts are listed by run, not by attempt. Exclude leftovers from a rerun.
    if (source["id"] != run_id or source["head_sha"] != commit or source["head_branch"] != BRANCH
            or source["repository_id"] != run["repository"]["id"]
            or source["head_repository_id"] != run["repository"]["id"]
            or not timestamp(preview[0]["started_at"]) <= created <= timestamp(preview[0]["completed_at"])
            or not now - timedelta(days=14) < created <= now or artifact["expired"] is not False
            or timestamp(artifact["expires_at"]) <= now or artifact["name"] != package
            or not 0 < artifact["size_in_bytes"] <= 256 * 1024 * 1024
            or not re.fullmatch("sha256:[0-9a-f]{64}", artifact.get("digest") or "")):
        raise ValueError("Expected the unexpired, digested ZIP from this preview job")
    return artifact


def prepare(tag, commit, destination):
    project = ROOT / "src/StellaTide.Mac/StellaTide.Mac.csproj"
    version = ElementTree.parse(project).findtext("./PropertyGroup/Version", "")
    package = check_tag(tag, version)
    changes = (ROOT / "docs/releases" / f"{tag}.md").read_text(encoding="utf-8-sig")
    notes = release_notes(tag, package, changes)
    artifact = preview_artifact(commit, package, datetime.now(timezone.utc))
    # mac-preview.yml uploads one file with archive: false. This is the original
    # signed ZIP, not an outer archive to extract and recompress.
    data = fetch(f"artifacts/{artifact['id']}/zip")
    digest = hashlib.sha256(data).hexdigest()
    if len(data) != artifact["size_in_bytes"] or f"sha256:{digest}" != artifact["digest"]:
        raise ValueError("The preview download differs from the tested artifact")
    with ZipFile(BytesIO(data)) as archive:
        info = plistlib.loads(archive.read("StellaTide-Mac-Preview/StellaTide.app/Contents/Info.plist"))
        if (info["CFBundleIdentifier"] != "com.xinghaihushen.stellatide.mac.preview"
                or info["CFBundleVersion"] != version or info["CFBundleShortVersionString"] != version):
            raise ValueError("The preview app does not match the tagged version")
    destination.mkdir()
    (destination / package).write_bytes(data)
    (destination / "release-notes.md").write_text(notes, encoding="utf-8", newline="\n")
    return digest


if __name__ == "__main__":
    print(prepare(sys.argv[1], sys.argv[2], Path(sys.argv[3])))
