#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))

# Check the same release body that the publication job sends to GitHub.
$notes = Join-Path $root 'artifacts\release\release-notes.md'
if ((Test-Path -LiteralPath $notes) -and ((Get-Item -LiteralPath $notes).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Release notes output must not be a link.'
}
$body = & (Join-Path $PSScriptRoot 'get-release-notes.ps1')
Set-Content -LiteralPath $notes -Value $body -Encoding utf8NoBOM -NoNewline

# Run after publish.ps1. The package contract belongs to the Windows test project.
# TreatNoTestsAsError would also fail every Mac project for having no Windows test.
dotnet test (Join-Path $root 'tests\StellaTide.Tests\StellaTide.Tests.csproj') -c Release --no-build `
    --filter 'FullyQualifiedName=StellaTide.Tests.GitHubUpdateSourceTests.AcceptsProjectVersionAndPackagedRelease' `
    --environment "STELLATIDE_VERIFY_RELEASE_ROOT=$root" -- RunConfiguration.TreatNoTestsAsError=true
if ($LASTEXITCODE -ne 0) { throw 'Release package verification failed.' }

# ZipArchive can return the expected bytes even when ZIP header checksums
# disagree. Confirm the Windows archive reader accepts the ZIP without extracting it to disk.
$archive = Join-Path $root 'artifacts\release\StellaTide-win-x64.zip'
tar.exe -xOf $archive > $null
if ($LASTEXITCODE -ne 0) { throw 'Archive integrity check failed for StellaTide-win-x64.zip.' }
