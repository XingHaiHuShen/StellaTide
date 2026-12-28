"""Prepare a stable Mac release from the exact ZIP tested on a push to main."""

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
FOLDER = "StellaTide-Mac"


def check_tag(tag, version):
    parts = version.split(".")
    if (tag != f"mac-v{version}" or len(parts) != 3
            or any(not re.fullmatch(r"0|[1-9][0-9]*", part) or int(part) > 2**31 - 1 for part in parts)
            or int(parts[0]) < 2):
        raise ValueError("Expected a canonical mac-vX.Y.Z tag matching the Mac project version (2.0.0 or later)")
    return f"{FOLDER}-{version}-arm64.zip"


def release_notes(tag, package, changes):
    bullets = r"\n+(?:- \S[^\n]*\n)+"
    changes = changes.replace("\r\n", "\n").rstrip("\n")
    if not re.fullmatch(r"## 更新内容" + bullets + r"\n*## What’s new" + bullets, changes + "\n"):
        raise ValueError(f"Expected Chinese and English change lists in docs/releases/{tag}.md")
    url = f"https://github.com/{REPO}/releases/download/{tag}/{package}"
    return f"""**[下载星汐 Mac 版 · Download StellaTide Mac {tag[5:]} (Apple silicon ZIP)]({url})**

{changes}

## 安装与更新 · Install or update

适用于运行 macOS 15 或更高版本的 Apple 芯片 Mac。首次启动可选择 Codex、Google Antigravity 或两者，也可稍后设置。只需登录所选来源的 CLI。[使用指南](https://github.com/{REPO}/blob/{tag}/src/StellaTide.Mac/README.zh-CN.md)

- **首次安装或从 0.1.x 升级**，请下载上方的 ZIP，核对 SHA-256，退出星汐并解压。用访达把 StellaTide.app 拖到自己可写的文件夹，升级时替换原应用，保留原名并打开。
- **从 0.2.0 至 0.6.1 升级**，请先在「设置 → 软件更新」中安装 0.6.2。重启后回到同一页面，再点「检查更新」即可找到正式版。
- **已安装 0.6.2 或正式版**，请在「设置 → 软件更新」中下载新版，再点「重启并更新」。

星汐使用本地 ad hoc 签名，未经 Apple 公证。macOS 可能阻止打开。遇到校验失败、损坏或恶意软件警告时，请停止安装并保留系统安全设置。

Requires an Apple silicon Mac running macOS 15 or later. On first launch, choose Codex, Google Antigravity or both, or set up later. Sign in only to the CLI for each source you use. [User guide](https://github.com/{REPO}/blob/{tag}/src/StellaTide.Mac/README.md)

- **First install or upgrade from 0.1.x.** Download the ZIP above, verify its SHA-256, quit StellaTide and extract the ZIP. Use Finder to move StellaTide.app into a writable folder, replacing the previous app if present. Keep its name and open it.
- **Upgrading from 0.2.0 through 0.6.1.** Install 0.6.2 first in Settings → Software update. After restart, return to the same page and select Check now again to find the stable release.
- **Already on 0.6.2 or a stable release.** Download the update in Settings → Software update and click Restart & Update.

StellaTide is ad hoc signed locally and has no Apple notarization. macOS may block it. Stop if verification fails or macOS reports damage or malware. Keep system security settings enabled.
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
        raise ValueError("Expected a successful Mac build on a push to main for this commit in this repository")

    run_id, attempt = run["id"], run["run_attempt"]
    jobs = json.loads(fetch(f"runs/{run_id}/attempts/{attempt}/jobs"))["jobs"]
    preview = [job for job in jobs if job["name"] == "preview"]
    if (len(preview) != 1 or not passed(preview[0]) or preview[0]["head_sha"] != commit
            or preview[0]["run_id"] != run_id or preview[0]["run_attempt"] != attempt):
        raise ValueError("The preview job must pass on the same commit and attempt")

    result = json.loads(fetch(f"runs/{run_id}/artifacts"))
    if result["total_count"] != 1 or len(result["artifacts"]) != 1:
        raise ValueError("Expected exactly one Mac build artifact")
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
        raise ValueError("The downloaded ZIP differs from the tested artifact")
    with ZipFile(BytesIO(data)) as archive:
        info = plistlib.loads(archive.read(f"{FOLDER}/StellaTide.app/Contents/Info.plist"))
        if (info["CFBundleIdentifier"] != "com.xinghaihushen.stellatide.mac.preview"
                or info["CFBundleVersion"] != version or info["CFBundleShortVersionString"] != version):
            raise ValueError("The Mac app does not match the tagged version or bundle identity")
    destination.mkdir()
    (destination / package).write_bytes(data)
    (destination / "release-notes.md").write_text(notes, encoding="utf-8", newline="\n")
    return digest


if __name__ == "__main__":
    print(prepare(sys.argv[1], sys.argv[2], Path(sys.argv[3])))
