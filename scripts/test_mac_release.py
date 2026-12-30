"""Offline tests of stable Mac release selection and handoff to the publishing job."""

from datetime import datetime, timedelta, timezone
import hashlib
from io import BytesIO
import json
from pathlib import Path
import plistlib
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
from xml.etree import ElementTree
from zipfile import ZipFile

import mac_release as release


TAG = "mac-v2.0.0"
PACKAGE = "StellaTide-Mac-2.0.0-arm64.zip"
SHA = "a" * 40
CHANGES = "## 更新内容\n\n- 检查更新。\n\n## What’s new\n\n- Check for updates.\n"


def sample_zip(version, bundle_id="com.xinghaihushen.stellatide.mac.preview"):
    buf = BytesIO()
    with ZipFile(buf, "w") as archive:
        archive.writestr("StellaTide-Mac/StellaTide.app/Contents/Info.plist", plistlib.dumps({
            "CFBundleIdentifier": bundle_id,
            "CFBundleVersion": version,
            "CFBundleShortVersionString": version,
        }))
    return buf.getvalue()


class MacReleaseTests(unittest.TestCase):
    def setUp(self):
        self.now = datetime.now(timezone.utc)
        created = self.now - timedelta(hours=1)
        repo = {"full_name": release.REPO, "id": 1}
        success = {"head_sha": SHA, "status": "completed", "conclusion": "success", "run_attempt": 2}
        self.run = dict(success, id=42, repository=repo, head_repository=repo, path=release.WORKFLOW,
                        event="push", head_branch="main")
        self.job = dict(success, run_id=42, name="preview",
                        started_at=(created - timedelta(seconds=30)).isoformat(),
                        completed_at=(created + timedelta(seconds=2)).isoformat())
        self.data = sample_zip("2.0.0")
        self.asset = {
            "id": 7, "name": PACKAGE, "expired": False, "size_in_bytes": len(self.data),
            "created_at": created.isoformat(), "expires_at": (created + timedelta(days=14)).isoformat(),
            "digest": "sha256:" + hashlib.sha256(self.data).hexdigest(),
            "workflow_run": {"id": 42, "head_branch": "main", "head_sha": SHA,
                             "repository_id": 1, "head_repository_id": 1},
        }
        self.responses = {
            f"workflows/mac-preview.yml/runs?branch=main&event=push&head_sha={SHA}&per_page=1":
                {"workflow_runs": [self.run]},
            "runs/42/attempts/2/jobs": {"jobs": [self.job]},
            "runs/42/artifacts": {"total_count": 1, "artifacts": [self.asset]},
        }
        mock = patch.object(release, "fetch", side_effect=self.fetch)
        mock.start()
        self.addCleanup(mock.stop)

    def fetch(self, path):
        return self.data if path == "artifacts/7/zip" else json.dumps(self.responses[path]).encode()

    def test_project_version_matches_bilingual_notes_and_download_guides(self):
        project = release.ROOT / "src/StellaTide.Mac/StellaTide.Mac.csproj"
        versions = ElementTree.parse(project).findall("./PropertyGroup/Version")
        self.assertEqual(len(versions), 1)
        version = versions[0].text or ""
        tag = f"mac-v{version}"
        package = release.check_tag(tag, version)
        self.assertEqual(package, f"StellaTide-Mac-{version}-arm64.zip")
        changes = (release.ROOT / f"docs/releases/{tag}.md").read_text(encoding="utf-8-sig")
        notes = release.release_notes(tag, package, changes)
        releases = f"https://github.com/{release.REPO}/releases"
        self.assertIn(f"({releases}/download/{tag}/{package})", notes.splitlines()[0])
        self.assertIn(changes.rstrip(), notes)

        for folder in (release.ROOT, project.parent):
            for name in ("README.md", "README.zh-CN.md"):
                with self.subTest(guide=(folder / name).relative_to(release.ROOT)):
                    guide = (folder / name).read_text(encoding="utf-8")
                    self.assertIn(f"]({releases}/tag/{tag})", guide)
                    self.assertIn(package, guide)

    def test_only_canonical_stable_mac_tags_match_the_project(self):
        self.assertEqual(release.check_tag(TAG, "2.0.0"), PACKAGE)
        for version in ("2.12.3", "9.0.9", "10.3.0", "21.23.45"):
            with self.subTest(version=version):
                self.assertEqual(release.check_tag(f"mac-v{version}", version),
                                 f"StellaTide-Mac-{version}-arm64.zip")
        for tag in ("v2.0.0", "mac-v0.6.2", "mac-v1.0.0", "mac-v1.99.1", "mac-v2.0", "mac-v2.0.0.0",
                    "mac-v02.0.0", "mac-v2.01.0", "mac-v2.0.00", "mac-v2.0.0-beta", "mac-v2.0.0+build",
                    "mac-v2.0.2147483648", "mac-v2147483648.0.0"):
            with self.subTest(tag=tag), self.assertRaises(ValueError):
                release.check_tag(tag, tag.removeprefix("mac-v"))
        with self.assertRaises(ValueError):
            release.check_tag(TAG, "2.0.1")

    def test_bilingual_notes_explain_the_preview_upgrade_path(self):
        notes = release.release_notes(TAG, PACKAGE, CHANGES)
        self.assertIn("Download StellaTide Mac 2.0.0", notes.splitlines()[0])
        self.assertIn("Codex、Google Antigravity 或两者", notes)
        self.assertIn("Codex, Google Antigravity or both", notes)
        for guide in ("README.zh-CN.md", "README.md"):
            self.assertIn(f"/blob/{TAG}/src/StellaTide.Mac/{guide}", notes)
        self.assertIn("从 0.1.x 升级", notes)
        self.assertIn("upgrade from 0.1.x", notes)
        self.assertRegex(notes, r"0\.2\.0 至 0\.6\.1.*安装 0\.6\.2.*检查更新")
        self.assertRegex(notes, r"0\.2\.0 through 0\.6\.1.*Install 0\.6\.2 first.*Check now")
        self.assertIn("未经 Apple 公证", notes)
        self.assertIn("no Apple notarization", notes)
        for changes in ("", "## 更新内容\n- 一条", CHANGES.replace("’", "'"),
                        CHANGES.replace("- Check", "Check"), CHANGES + "## More\n"):
            with self.subTest(changes=changes), self.assertRaises(ValueError):
                release.release_notes(TAG, PACKAGE, changes)

    def test_only_main_push_can_supply_an_artifact_even_for_the_same_commit(self):
        for event, branch in (("pull_request", "main"), ("workflow_dispatch", "main"),
                              ("push", "codex/mac-preview")):
            with (self.subTest(event=event, branch=branch),
                  patch.dict(self.run, event=event, head_branch=branch),
                  self.assertRaises(ValueError)):
                release.preview_artifact(SHA, PACKAGE, self.now)

    def test_rejects_other_runs_skipped_jobs_and_stale_artifacts(self):
        for obj, overrides in (
            (self.run, {"path": ".github/workflows/ci.yml", "repository": {"full_name": "fork"},
                        "conclusion": "failure", "head_sha": "b" * 40, "head_repository": {"full_name": "fork"}}),
            (self.job, {"name": "other", "status": "queued", "conclusion": "skipped",
                        "head_sha": "b" * 40, "run_attempt": 1, "run_id": 41}),
            (self.responses["runs/42/artifacts"], {"total_count": 2, "artifacts": []}),
            (self.asset, {"expired": True, "expires_at": self.now.isoformat(), "digest": None,
                          "name": "StellaTide-win-x64.zip", "size_in_bytes": 0,
                          "created_at": (self.now - timedelta(hours=3)).isoformat()}),
            (self.asset["workflow_run"], {"id": 43, "repository_id": 2, "head_repository_id": 2,
                                          "head_branch": "codex/mac-preview", "head_sha": "b" * 40}),
        ):
            for key, value in overrides.items():
                with self.subTest(key=key, value=value), patch.dict(obj, {key: value}), self.assertRaises(ValueError):
                    release.preview_artifact(SHA, PACKAGE, self.now)
        self.asset["expires_at"] = (self.now + timedelta(days=30)).isoformat()
        with self.assertRaises(ValueError):
            release.preview_artifact(SHA, PACKAGE, self.now + timedelta(days=14))

    def test_preview_zip_cannot_supply_a_stable_release(self):
        with patch.dict(self.asset, name="StellaTide-Mac-Preview-2.0.0-arm64.zip"), self.assertRaises(ValueError):
            release.preview_artifact(SHA, PACKAGE, self.now)

    def test_only_original_bytes_and_release_notes_reach_the_write_job(self):
        with TemporaryDirectory(ignore_cleanup_errors=True) as temp, patch.object(release, "ROOT", Path(temp)):
            project = Path(temp) / "src/StellaTide.Mac/StellaTide.Mac.csproj"
            project.parent.mkdir(parents=True)
            project.write_text("<Project><PropertyGroup><Version>2.0.0</Version></PropertyGroup></Project>")
            changes = Path(temp) / f"docs/releases/{TAG}.md"
            changes.parent.mkdir(parents=True)
            changes.write_text(CHANGES, encoding="utf-8")
            staged = Path(temp) / "staged"
            for mismatch in ({"size_in_bytes": 1}, {"digest": "sha256:" + "0" * 64}):
                with patch.dict(self.asset, mismatch), self.assertRaises(ValueError):
                    release.prepare(TAG, SHA, staged)
                self.assertFalse(staged.exists())
            for wrong_app in (sample_zip("0.6.2"), sample_zip("2.0.0", "com.example.other")):
                with patch.object(self, "data", wrong_app), patch.dict(self.asset, {
                    "size_in_bytes": len(wrong_app), "digest": "sha256:" + hashlib.sha256(wrong_app).hexdigest()
                }), self.assertRaisesRegex(ValueError, "tagged version"):
                    release.prepare(TAG, SHA, staged)
                self.assertFalse(staged.exists())

            digest = release.prepare(TAG, SHA, staged)
            self.assertEqual("sha256:" + digest, self.asset["digest"])
            self.assertEqual({p.name for p in staged.iterdir()}, {PACKAGE, "release-notes.md"})
            self.assertEqual((staged / PACKAGE).read_bytes(), self.data)
            notes = (staged / "release-notes.md").read_text(encoding="utf-8")
            self.assertIn(f"https://github.com/{release.REPO}/releases/download/{TAG}/{PACKAGE}",
                          notes.splitlines()[0])
            self.assertIn(CHANGES, notes)
            self.assertIn("ad hoc", notes)


if __name__ == "__main__":
    unittest.main()
