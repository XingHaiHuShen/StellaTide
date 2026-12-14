# Releasing StellaTide

Pushing a `v*` tag to `XingHaiHuShen/StellaTide` starts the GitHub Release
workflow. Use the version in `src/StellaTide/StellaTide.csproj`.
Keep upstream tags out of this repository.

## Check the two packages

From the repository root, use PowerShell 7 with the .NET SDK specified in
[global.json](../global.json) and Node.js 24 or later.

```powershell
.\scripts\publish.ps1 -Runtime win-x64
.\scripts\package-bridge.ps1
```

### Windows widget

The first script runs the .NET tests and produces
`artifacts/release/StellaTide-win-x64.zip`. It also supports `win-arm64` for
local builds.

Verify that the archive contains `StellaTide.exe`, `README.md` and the complete
MIT `LICENSE`, including both copyright notices. Test an extracted copy and a
direct ZIP launch. The latter should place the executable and its embedded
license in `%LOCALAPPDATA%\StellaTide\app\<version>`.

For a local installation, point `scripts/install-local.ps1` at the published
folder with `-PublishDirectory` and a separate empty directory or existing
StellaTide installation with `-InstallDirectory`. Hook installation requires
the explicit `-UpdateHooks` switch and separate trust approval in Codex.

### Obsidian companion

The second script runs the Node.js tests, bundles the plugin, checks its syntax
and creates `artifacts/release/StellaTide-Bridge-<version>.zip`. Its version
comes from the [plugin manifest](../integrations/obsidian/stellatide-bridge/manifest.json)
and can differ from the widget version.

Verify that the ZIP contains exactly `stellatide-bridge/main.js`,
`stellatide-bridge/manifest.json` and `stellatide-bridge/LICENSE`. The folder
should be ready to copy into a vault's `.obsidian/plugins/` directory.
When [updating Bridge](../integrations/obsidian/README.md#install-and-update),
leave any existing `data.json` in place for rollback. Bridge 0.3.0 ignores the old sync preference.

## Publish a version

1. Update `<Version>` in `StellaTide.csproj`.
2. Submit a pull request to `main` in `XingHaiHuShen/StellaTide`. Merge it after the required checks pass.
3. Verify that `build-test-package` passed on the merged commit and check out that commit.
4. Once the release is approved, create and push an annotated tag from that commit.

   ```powershell
   [xml]$project = Get-Content -LiteralPath .\src\StellaTide\StellaTide.csproj -Raw
   $tag = 'v' + $project.Project.PropertyGroup.Version
   git tag -a $tag -m "StellaTide $tag"
   if ($LASTEXITCODE -eq 0) { git push origin "refs/tags/$tag" }
   ```

The [release workflow](../.github/workflows/release.yml) validates the tag
against the project version and runs both packaging scripts. After publication,
verify the following on GitHub.

1. **Assets** lists exactly two uploaded files, the Windows x64 ZIP and the
   optional Bridge ZIP. GitHub adds the source code links automatically.
2. Download both ZIPs using the direct links at the top of the release notes.
   Check that each link points to the correct package for this release.
3. Run `Get-FileHash -Algorithm SHA256 .\StellaTide-*.zip` in the download folder.
   Compare each hash with the SHA-256 digest GitHub displays beside that ZIP
   under **Assets**, then verify the contents of both archives as described above.

Release tags identify immutable published versions and must not be moved or
reused. If a release needs a correction, publish a new patch version instead.
