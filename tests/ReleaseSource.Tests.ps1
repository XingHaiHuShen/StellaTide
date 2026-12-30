#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'ReleaseOrder.Tests.ps1')
$check = Join-Path $PSScriptRoot '..\scripts\test-release-source.ps1'
$sha = 'a' * 40
$version = '1.2.3'
$run = @{ id = 42; run_attempt = 2; head_sha = $sha; head_branch = 'main'; event = 'push'
          status = 'completed'; conclusion = 'success' }
$job = @{ name = 'build-test-package'; head_sha = $sha; status = 'completed'; conclusion = 'success' }

# Keep both inputs local. No GitHub access or changes to the real project file.
function Read-FixtureProject {
    "<Project><PropertyGroup><Version>$version</Version></PropertyGroup></Project>"
}
function Read-FixtureApi($command, $path) {
    $script:LASTEXITCODE = 0
    if ($command -cne 'api') { throw 'Unexpected GitHub command.' }
    switch -Exact ($path) {
        "repos/$env:GITHUB_REPOSITORY/actions/workflows/ci.yml/runs?branch=main&event=push&head_sha=$sha&per_page=1" {
            @{ workflow_runs = @($run) } | ConvertTo-Json
        }
        "repos/$env:GITHUB_REPOSITORY/actions/runs/42/attempts/2/jobs" {
            @{ jobs = @($job) } | ConvertTo-Json
        }
        default { throw 'Unexpected GitHub query.' }
    }
}
Set-Alias -Name Get-Content -Value Read-FixtureProject -Scope Script
Set-Alias -Name gh -Value Read-FixtureApi -Scope Script

function Assert-Rejected($tag, $reason) {
    try { & $check -Tag $tag -Commit $sha }
    catch {
        if ($_.Exception.Message -notlike $reason) { throw }
        return
    }
    throw "Expected rejection of $tag ($reason)."
}

& $check -Tag 'v1.2.3' -Commit $sha
Assert-Rejected 'V1.2.3' '*canonical*'
Assert-Rejected "v1.2.3`u{200B}" '*canonical*'
Assert-Rejected 'v1.2.4' '*canonical*'
foreach ($version in '1.0', '1.0.0.0', '1.01.0', '1.0.0-beta', '1.0.0+dev', '2147483648.0.0') {
    Assert-Rejected "v$version" '*canonical*'
}
$version = '1.2.3'
foreach ($change in @{head_sha = 'b' * 40}, @{head_branch = 'topic'}, @{event = 'pull_request'},
        @{event = 'workflow_dispatch'}, @{status = 'in_progress'}, @{conclusion = 'failure'}) {
    $original = $run
    $run = $run.Clone()
    foreach ($key in $change.Keys) { $run[$key] = $change[$key] }
    Assert-Rejected 'v1.2.3' '*CI push run*'
    $run = $original
}
$job.conclusion = 'skipped'
Assert-Rejected 'v1.2.3' '*build-test-package*'
$job.conclusion = 'success'
$job.head_sha = 'b' * 40
Assert-Rejected 'v1.2.3' '*build-test-package*'
$job = $null
Assert-Rejected 'v1.2.3' '*build-test-package*'
$run = $null
Assert-Rejected 'v1.2.3' '*CI push run*'
Write-Host 'Release source checks passed.'
