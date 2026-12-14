#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Tag,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Commit
)

$ErrorActionPreference = 'Stop'
[xml]$project = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\src\StellaTide\StellaTide.csproj') -Raw
$version = $project.Project.PropertyGroup.Version
$parsed = $null
if (![Version]::TryParse($version, [ref]$parsed) -or $parsed.Build -lt 0 -or $parsed.Revision -ge 0 -or
    !$Tag.Equals("v$parsed", [StringComparison]::Ordinal) -or !$Tag.Equals("v$version", [StringComparison]::Ordinal)) {
    throw 'Expected a canonical vX.Y.Z tag matching the Windows project version.'
}

# A successful PR check, dispatch, or check on another commit cannot authorize the tag.
$api = "repos/$env:GITHUB_REPOSITORY/actions"
$runs = gh api "$api/workflows/ci.yml/runs?branch=main&event=push&head_sha=$Commit&per_page=1"
if ($LASTEXITCODE -ne 0) { throw 'Could not check main CI.' }
$run = ($runs | ConvertFrom-Json).workflow_runs | Select-Object -First 1
if ($run.head_sha -cne $Commit -or $run.head_branch -cne 'main' -or $run.event -cne 'push' -or
    $run.status -cne 'completed' -or $run.conclusion -cne 'success') {
    throw 'Expected a successful CI push run for this exact commit on main.'
}

# A workflow can be green when a required job was skipped.
$jobs = gh api "$api/runs/$($run.id)/attempts/$($run.run_attempt)/jobs"
if ($LASTEXITCODE -ne 0) { throw 'Could not check the CI jobs.' }
$build = @(($jobs | ConvertFrom-Json).jobs | Where-Object name -CEQ 'build-test-package')
if ($build.Count -ne 1 -or $build[0].head_sha -cne $Commit -or
    $build[0].status -cne 'completed' -or $build[0].conclusion -cne 'success') {
    throw 'Expected build-test-package to pass for the tagged commit.'
}
