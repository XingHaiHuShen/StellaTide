# Releasing StellaTide

Set `<Version>` in [StellaTide.csproj](../src/StellaTide/StellaTide.csproj)
to the next stable `X.Y.Z`. The [in-app updater](../src/StellaTide/Infrastructure/Updates/GitHubUpdateSource.cs) accepts tags of the form
`vX.Y.Z` with exactly three decimal integers. It rejects leading zeros,
a fourth component, prerelease suffixes and build metadata.
Keep upstream tags out of `XingHaiHuShen/StellaTide`.

## Check the two packages

From the repository root on Windows, use PowerShell 7 with the .NET SDK
specified in [global.json](../global.json) and Node.js 24 or later.
Run these checks in order.

```powershell
.\tests\ReleaseSource.Tests.ps1
.\scripts\publish.ps1 -Runtime win-x64
.\scripts\package-bridge.ps1
.\scripts\test-release-packages.ps1
```

- `ReleaseSource.Tests.ps1` tests the tag and CI rules offline with simulated
  GitHub responses. The ordinary .NET tests check the built version.
- After both packaging scripts succeed, [the final check](../scripts/test-release-packages.ps1)
  reuses the Release build. It passes simulated release metadata to the
  updater, extracts the actual Windows ZIP with the installer code and checks
  every file in both ZIPs against its source or build output. Windows `tar.exe`
  also reads both archives to catch damaged ZIP headers or checksums.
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

`package-bridge.ps1` runs the Node.js tests, bundles the plugin, checks its syntax
and creates `artifacts/release/StellaTide-Bridge-<version>.zip`. The
[plugin manifest](../integrations/obsidian/stellatide-bridge/manifest.json)
supplies its own `X.Y.Z` version, independent of the widget.

The ZIP contains exactly `stellatide-bridge/main.js`,
`stellatide-bridge/manifest.json` and `stellatide-bridge/LICENSE`. The folder
should be ready to copy into a vault's `.obsidian/plugins/` directory.
For changes to Claudian integration, [test in a vault](MAINTENANCE.md#obsidian-companion).
When [updating Bridge](../integrations/obsidian/README.md#install-and-update),
leave any existing `data.json` in place for rollback. Bridge 0.3.0 ignores the old sync preference.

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
  both ZIPs.
- Only `publish-release` has write access. It downloads the verified artifact
  by ID, checks its digest and confirms the tag still points to the same Git
  object before publishing both ZIPs.

## Verify the published release

1. Confirm that GitHub shows this tag as the latest stable release. **Assets**
   should list exactly two uploaded files, the Windows x64 ZIP and the optional
   Bridge ZIP. GitHub adds the source code links automatically.
2. Download both ZIPs using the direct links at the top of the release notes.
   Check that each link points to the correct package for this release.
3. Run `Get-FileHash -Algorithm SHA256 .\StellaTide-*.zip` in the download folder.
   Compare each hash with the SHA-256 digest GitHub displays beside that ZIP
   under **Assets**, then verify the contents of both archives as described above.

When the updater, packaging or release metadata changes, also test
[in-app updates](USAGE.md#software-update) in the isolated environment.
Use a previous x64 portable build (v1.1.0 or later) on a local drive.
Confirm the offered version, download it and choose **Restart and update**.
Verify that the new version starts in place and the previous version remains
under `backup\`. Bridge is a separate manual update.

Never move or reuse a release tag. Publish corrections as a new patch version.
