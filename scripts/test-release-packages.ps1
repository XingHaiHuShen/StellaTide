#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))

# Both packaging scripts must have succeeded. Use the same parser and extractor as the app.
dotnet test (Join-Path $root 'StellaTide.slnx') -c Release --no-build `
    --filter 'FullyQualifiedName=StellaTide.Tests.GitHubUpdateSourceTests.AcceptsProjectVersionAndPackagedRelease' `
    --environment "STELLATIDE_VERIFY_RELEASE_ROOT=$root" -- RunConfiguration.TreatNoTestsAsError=true
if ($LASTEXITCODE -ne 0) { throw 'Release package verification failed.' }

# ZipArchive can return the expected bytes even when ZIP header checksums
# disagree. Confirm Windows' archive reader accepts both files without unpacking to disk.
$plugin = Get-Content -Raw -LiteralPath (Join-Path $root 'integrations\obsidian\stellatide-bridge\manifest.json') |
    ConvertFrom-Json
foreach ($name in 'StellaTide-win-x64.zip', "StellaTide-Bridge-$($plugin.version).zip") {
    tar.exe -xOf (Join-Path $root "artifacts\release\$name") > $null
    if ($LASTEXITCODE -ne 0) { throw "Archive integrity check failed for $name." }
}
