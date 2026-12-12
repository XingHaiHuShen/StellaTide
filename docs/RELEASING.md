# Releasing StellaTide

Pushing a `v*` tag to `XingHaiHuShen/StellaTide` starts the GitHub Release
workflow. Use the version in `src/CodexUsageWidget/CodexUsageWidget.csproj`.
Keep upstream tags out of this repository.

## Check the portable package

Run `./scripts/publish.ps1 -Runtime win-x64` from the repository root. This
runs the tests and produces `artifacts/release/StellaTide-win-x64.zip`. The
script also supports `win-arm64` for local builds.

Verify that the archive contains `StellaTide.exe`, `README.md` and the complete
MIT `LICENSE`, including both copyright notices. Test an extracted copy and a
direct ZIP launch. The latter should place the executable and its embedded
license in `%LOCALAPPDATA%\StellaTide\app\<version>`.

For a local installation, point `scripts/install-local.ps1` at the published
folder with `-PublishDirectory` and a separate empty directory or existing
StellaTide installation with `-InstallDirectory`. Hook installation requires
the explicit `-UpdateHooks` switch and separate trust approval in Codex.

## Publish a version

1. Update `<Version>` in `CodexUsageWidget.csproj`.
2. Submit a pull request to `main` in `XingHaiHuShen/StellaTide`. Merge it after the required checks pass.
3. Verify that `build-test-package` passed on the merged commit and check out that commit.
4. Once the release is approved, create and push an annotated tag from that commit.

   ```powershell
   [xml]$project = Get-Content -LiteralPath .\src\CodexUsageWidget\CodexUsageWidget.csproj -Raw
   $tag = 'v' + $project.Project.PropertyGroup.Version
   git tag -a $tag -m "StellaTide $tag"
   if ($LASTEXITCODE -eq 0) { git push origin "refs/tags/$tag" }
   ```

The release workflow validates that the tag and project version match, runs the
test suite and publishes the self-contained Windows x64 package
`StellaTide-win-x64.zip` and its checksum `StellaTide-win-x64.zip.sha256`.

Release tags identify immutable published versions and must not be moved or
reused. If a release needs a correction, publish a new patch version instead.
