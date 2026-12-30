#Requires -Version 7.0
$ErrorActionPreference = 'Stop'

# The write job has no checkout. Exercise its actual read-only step with a simulated gh.
$workflow = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\.github\workflows\release.yml') -Raw
$publisher = ($workflow -csplit '(?m)^  publish-release:\r?$', 2)[1]
if ($publisher -cnotmatch '(?m)^    concurrency:\s+group: stellatide-windows-publish\s+queue: max\s' -or
    $publisher -cmatch 'cancel-in-progress:\s*true') {
    throw 'Expected one Windows publication queue with multiple waiting jobs.'
}
$steps = $publisher -csplit '(?m)^      - name: '
$order = @($steps | Where-Object { $_ -cmatch '(?m)^        id: release-order\r?$' })
if ($order.Count -ne 1 -or $steps[-2] -cne $order[0] -or $steps[-1] -cnotmatch 'gh release create') {
    throw 'Expected the version check immediately before publishing.'
}
$check = [scriptblock]::Create(($order[0] -csplit '(?m)^        run: \|\r?$', 2)[1])

function Read-FixtureReleases($command, $path) {
    $script:LASTEXITCODE = 0
    if ($command -cne 'api') { throw 'Unexpected GitHub command.' }
    $api = "repos/$env:GITHUB_REPOSITORY/releases"
    if ($path -ceq "$api/latest" -and !$args.Count) {
        if ($failure -ceq 'latest') { $script:LASTEXITCODE = 1 }
        return $current
    }
    if ($path -ceq "$($api)?per_page=100" -and ($args -join ' ') -ceq '--paginate --slurp') {
        if ($failure -ceq 'pages') { $script:LASTEXITCODE = 1 }
        return $listing
    }
    throw 'Unexpected GitHub query.'
}
Set-Alias -Name gh -Value Read-FixtureReleases -Scope Script

$stable = '{"tag_name":"v2.9.9","draft":false,"prerelease":false}'
$newer = $stable.Replace('2.9.9', '2.10.1')
$mac = $stable.Replace('v2.9.9', 'mac-v3.0.0')
$draft = $newer.Replace('"draft":false', '"draft":true')
$preview = $newer.Replace('"prerelease":false', '"prerelease":true')
function Test-ReleaseOrder($tag, $reason, $current = $stable, $listing = "[[$stable]]", $failure = '') {
    $env:GITHUB_REF_NAME = $tag
    try { & $check }
    catch {
        if (!$reason -or $_.Exception.Message -notlike $reason) { throw }
        return
    }
    if ($reason) { throw "Expected rejection of $tag ($reason)." }
}

$originalTag = $env:GITHUB_REF_NAME
try {
    Test-ReleaseOrder 'v2.10.0' -listing "[[$mac,$draft],[$preview,$stable]]"
    Test-ReleaseOrder 'v2.10.2' -listing "[[$newer],[$stable]]"
    Test-ReleaseOrder 'v2.9.9' 'Blocked v2.9.9*Windows v2.9.9*'
    Test-ReleaseOrder 'v2.10.0' 'Blocked v2.10.0*Windows v2.10.1*' $newer "[[$newer,$stable]]"
    Test-ReleaseOrder 'v2.10.0' 'Blocked v2.10.0*Windows v2.10.1*' -listing "[[$stable],[$newer]]"
    Test-ReleaseOrder 'v2.10.1' 'Blocked v2.10.1*Windows v2.10.1*' -listing "[[$newer],[$stable]]"
    Test-ReleaseOrder 'v2.10.0' '*Could not read GitHub Latest*' -failure latest
    Test-ReleaseOrder 'v2.10.0' '*Could not read all GitHub release pages*' -failure pages
    Test-ReleaseOrder 'v2.10.0' '*Invalid GitHub Latest response*' -current '{'
    Test-ReleaseOrder 'v2.10.0' '*Invalid GitHub release list response*' -listing "[[$stable],"
    Test-ReleaseOrder 'v2.10.0' '*Expected a list*' -listing '{}'
    Test-ReleaseOrder 'v2.10.0' '*publication status*' -current ($stable.Replace('"draft":false', '"draft":"false"'))
    foreach ($invalid in $mac, $draft, $preview) {
        Test-ReleaseOrder 'v2.10.0' '*must be a published stable Windows release*' $invalid
    }
    foreach ($invalid in 'v2.09.9', 'v2.3', 'v2.0.0.1', 'V2.0.0', 'v2147483648.0.0', 'v2.1.2-beta') {
        Test-ReleaseOrder $invalid '*canonical*'
        Test-ReleaseOrder 'v2.10.0' '*canonical*' ($stable.Replace('v2.9.9', $invalid))
    }
    Test-ReleaseOrder 'v2.10.0' '*publication status*' -listing "[[$stable],[{}]]"
    Test-ReleaseOrder 'v2.10.0' '*Invalid GitHub release page*' -listing "[[$stable],{}]"
    Test-ReleaseOrder 'v2.10.0' '*missing from the release list*' -listing "[[$mac]]"
}
finally {
    $env:GITHUB_REF_NAME = $originalTag
}
Write-Host 'Windows release order checks passed.'
