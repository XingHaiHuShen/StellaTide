# Releasing StellaTide

Windows and Mac share `main` and first ship together as 2.0.0. Each has
its own version, release workflow and stable tag. A merge publishes neither
package. Later versions can ship independently.

| Platform | Tag | One uploaded ZIP | GitHub Latest |
| --- | --- | --- | --- |
| Windows x64 | `vX.Y.Z` | `StellaTide-win-x64.zip` | Yes |
| [Apple silicon Mac](#mac-releases) | `mac-vX.Y.Z` | `StellaTide-Mac-X.Y.Z-arm64.zip` | No |

For a joint release, publish and verify Windows first, then publish Mac
and check that `/releases/latest` still serves the Windows tag. Both releases
must have the prerelease flag cleared.

## Windows version

Set `<Version>` in [StellaTide.csproj](../src/StellaTide/StellaTide.csproj)
to the next stable `X.Y.Z`. The [in-app updater](../src/StellaTide/Infrastructure/Updates/GitHubUpdateSource.cs) accepts tags of the form
`vX.Y.Z` with exactly three decimal integers. It rejects leading zeros,
a fourth component, prerelease suffixes and build metadata.
Keep upstream tags out of `XingHaiHuShen/StellaTide`.

## Write the release notes

Add `docs/releases/vX.Y.Z.md` for the project version. Follow the
[v1.2.3 example](releases/v1.2.3.md). Use exactly these headings, in order.

```markdown
## 更新内容

- 用简体中文说明用户会看到的变化。

## What’s new

- Describe the same change in English.
```

Use the curly apostrophe in `What’s new` (U+2019). Write at least one
single-line plain-text bullet per language. Start each with `- ` and keep
consecutive bullets together. Review both lists for matching meaning.
Preview the full GitHub body with `.\scripts\get-release-notes.ps1`.
The script adds the Windows download, installation instructions and Bridge
links. The updater reads only the two change lists. Earlier releases using
GitHub's generated notes have no localized list.

## Check the Windows package

From the repository root on Windows, use PowerShell 7 with the .NET SDK
specified in [global.json](../global.json).
Run these checks in order.

```powershell
.\tests\ReleaseSource.Tests.ps1
.\tests\ReleaseNotes.Tests.ps1
.\scripts\publish.ps1 -Runtime win-x64
.\scripts\test-release-packages.ps1
```

- `ReleaseSource.Tests.ps1` tests the tag, CI and [publication order](../tests/ReleaseOrder.Tests.ps1)
  rules offline with simulated GitHub responses. The ordinary .NET tests check the built version.
- `ReleaseNotes.Tests.ps1` checks the two sections and download links offline.
- After `publish.ps1` succeeds, [the final check](../scripts/test-release-packages.ps1)
  writes the full release body to `artifacts/release/release-notes.md`.
  It passes that text in simulated release metadata to the built updater
  and checks both languages. It also extracts the Windows ZIP with the
  installer code and checks each file against its source or build output. Windows `tar.exe`
  also reads the archive to catch damaged ZIP headers or checksums.
- [CI](../.github/workflows/ci.yml) also tests startup from the Windows build
  folder and a simulated temporary ZIP location.

Check that the MIT [LICENSE](../LICENSE) retains both copyright notices.

### Windows widget

`publish.ps1` runs the .NET tests and produces
`artifacts/release/StellaTide-win-x64.zip`. It also supports `win-arm64` for
local builds.

The x64 ZIP must be at most 256 MiB and contain exactly `StellaTide.exe`,
`README.md` and `LICENSE` at its root. The [installer](../src/StellaTide/Infrastructure/Windows/WindowsUpdatePackage.cs)
expects an x64 Windows GUI executable with product name `StellaTide` and file
version `X.Y.Z.0`. The executable can be up to 512 MiB uncompressed and each
document up to 2 MiB.

Use an isolated Windows profile or VM for launch and upgrade checks. Even
separate portable copies share the same user's preferences and startup entry.
Test an extracted copy and a direct ZIP launch. The latter should place the
executable and its embedded license in `%LOCALAPPDATA%\StellaTide\app\<version>`.

For a local installation, point `scripts/install-local.ps1` at the published
folder with `-PublishDirectory` and a separate empty directory or existing
StellaTide installation with `-InstallDirectory`. Hook installation requires
the explicit `-UpdateHooks` switch and separate trust approval in Codex.

### Obsidian companion

[StellaTide Bridge](https://github.com/XingHaiHuShen/StellaTide-Bridge) has a [separate release process](https://github.com/XingHaiHuShen/StellaTide-Bridge/blob/main/docs/MAINTENANCE.md#release).
Keep the Windows download at the top of the release notes. Link to the
plugin's own installation guide for Claudian users. Select the Windows ZIP
by its exact name so older local outputs cannot be included by accident.
Preserve both assets on historical releases. For changes to the shared
protocol, [test both components](MAINTENANCE.md#obsidian-companion).

## Publish a version

1. Submit a pull request to `main` in `XingHaiHuShen/StellaTide`. Merge it
   after the required checks pass.
2. Check out the merged commit on `main`. Wait for its **push** run of
   `ci.yml` and the `build-test-package` job to succeed. Pull request runs,
   manual runs and skipped jobs do not qualify.
3. Confirm release approval for that commit and verify that the `vX.Y.Z`
   tag is unused. Create and push the annotated tag.

   ```powershell
   [xml]$project = Get-Content -LiteralPath .\src\StellaTide\StellaTide.csproj -Raw
   $tag = 'v' + $project.Project.PropertyGroup.Version
   git tag -a $tag -m "StellaTide $tag"
   if ($LASTEXITCODE -eq 0) { git push origin "refs/tags/$tag" }
   ```

The [release workflow](../.github/workflows/release.yml) processes newly
created `v*` tags only. Forced updates and deletions are skipped.

- `verify-release` has read access. It checks that the annotated tag points to the
  checked-out commit and that the commit is on `main`. The
  [source check](../scripts/test-release-source.ps1) matches the canonical
  tag to the project version and queries GitHub for the run and job on that
  exact commit. Once these checks pass, `verify-release` rebuilds and checks
  the Windows ZIP and the release body.
- Only `publish-release` has write access. Different tags can pass verification in
  parallel. Windows publication uses a [single queue](https://docs.github.com/en/actions/how-tos/write-workflows/choose-when-workflows-run/control-workflow-concurrency)
  with up to 100 waiting jobs. GitHub cancels additional jobs if the queue is full.
- Once admitted, the publisher retrieves the verified artifact by ID, checks its
  digest and reads GitHub Latest and all release pages. The tag must be numerically
  newer than every published stable Windows version, even if Latest points to an
  older one. Drafts, prereleases and Mac releases do not compete. A missing or
  invalid Windows Latest, an incomplete scan or an equal or higher published version
  stops publication. Check the reported reason before retrying a failed run.
  Keep the original annotated tag in place.
- The publisher rechecks the tag object immediately before creating the release
  with `--latest`. The verified Markdown becomes the GitHub release description.
  The Windows ZIP is the only uploaded asset.

## Verify the published release

1. Confirm that GitHub shows this tag as the latest stable release. **Assets**
   should list one uploaded file, `StellaTide-win-x64.zip`. GitHub adds source
   code links automatically.
2. Download the ZIP using the direct link at the top of the release notes.
   Verify the tag in the URL, compare both language sections with the tagged
   source and check both links to the independent plugin guide.
3. Run `Get-FileHash -Algorithm SHA256 .\StellaTide-win-x64.zip` in the download
   folder. Compare the hash with the SHA-256 digest on GitHub and verify the
   contents of the archive as described above.

When the updater, packaging or release metadata changes, also test
[in-app updates](USAGE.md#software-update) in the isolated environment.
Use a previous x64 portable build (v1.1.0 or later) on a local drive.
Confirm the offered version, download it and choose **Restart and update**.
Verify that the new version starts in place and the previous version remains
under `backup\`. The Windows updater leaves Bridge untouched.

Never move or reuse a release tag. Publish corrections as a new patch version.

## Mac releases

1. In a pull request to `main`, set the version in [StellaTide.Mac.csproj](../src/StellaTide.Mac/StellaTide.Mac.csproj).
   Use three decimal components with no leading zeros and a major version of
   at least 2. Update the Mac download links in both root READMEs and both
   Mac guides. Add `docs/releases/mac-vX.Y.Z.md` with the [same two headings](#write-the-release-notes)
   as the [Mac example](releases/mac-v2.0.0.md). The release script adds
   the download link and installation instructions.
2. Run the [Mac checks](MAINTENANCE.md#apple-silicon-menu-bar-app).
   The [Mac build workflow](../.github/workflows/mac-preview.yml) runs on
   pull requests and pushes to `main`. It builds and tests the standalone
   diagnostic and the menu bar app on Apple silicon. After the checks pass
   and the PR is merged, wait for the `preview` job on the exact **push**
   commit on `main`. The workflow path and job name are unchanged. Only
   that push uploads the tested app ZIP. Record its SHA-256.
3. Confirm release approval for the Mac build. Verify the
   tag is unused and the tested artifact is still available (14 days).
   From the checked-out, tested commit, create and push an annotated tag.

   ```powershell
   [xml]$project = Get-Content -LiteralPath .\src\StellaTide.Mac\StellaTide.Mac.csproj -Raw
   $tag = 'mac-v' + $project.Project.PropertyGroup.Version
   git tag -a $tag -m "StellaTide Mac $tag"
   if ($LASTEXITCODE -eq 0) { git push origin "refs/tags/$tag" }
   ```

4. [Mac release](../.github/workflows/mac-release.yml) checks the tag,
   commit on `main`, successful push run, job attempt, ZIP size, digest and
   app version. A PR run with the same commit cannot supply the package.
   Only the publishing job can write. It rechecks the tag object
   and digest and publishes the original ZIP with `--latest=false`.
5. Confirm the release is stable, has both languages and exactly one uploaded
   `StellaTide-Mac-X.Y.Z-arm64.zip`. Download it via the top link,
   compare its SHA-256 with the tested ZIP and verify that
   [Latest](https://github.com/XingHaiHuShen/StellaTide/releases/latest)
   still resolves to the Windows release. Check **Restart & Update** from
   the previous supported version and verify [launch and recovery](MAINTENANCE.md#apple-silicon-menu-bar-app).

### Upgrades from Mac previews

Keep [0.6.2](https://github.com/XingHaiHuShen/StellaTide/releases/tag/mac-v0.6.2)
available as a prerelease with its original ZIP. Versions 0.2.0 through
0.6.1 discover that build first. After installing it, check again and
confirm the stable update separately. Versions 0.1.x require manual
replacement. Preserve the bundle identifier, preferences and keychain
service. The stable Mac app is ad hoc signed and lacks Developer ID
signing and Apple notarization. Keep quarantine and Gatekeeper enabled.
