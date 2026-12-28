#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$render = Join-Path $PSScriptRoot '..\scripts\get-release-notes.ps1'
$zh = "## 更新内容`n`n- 修复会话点。`n- 支持两种语言。"
$en = "## What’s new`n`n- Fixed session dots.`n- Added two languages."
$valid = "$zh`n`n$en"

# Change the source text and version in memory, leaving tracked files untouched.
function Read-FixtureNotes($LiteralPath) {
    switch -Exact ([IO.Path]::GetFileName($LiteralPath)) {
        'StellaTide.csproj' {
            '<Project><PropertyGroup><Version>2.3.4</Version><RepositoryUrl>https://example.org/app</RepositoryUrl></PropertyGroup></Project>'
        }
        'v2.3.4.md' { $fixture }
        default { throw "Unexpected release input $LiteralPath." }
    }
}
Set-Alias -Name Get-Content -Value Read-FixtureNotes -Scope Script

foreach ($fixture in $valid, ($valid.Replace("`n", "`r`n") + "`r`n")) {
    $body = & $render
    if (!$body.Contains("https://example.org/app/releases/download/v2.3.4/StellaTide-win-x64.zip)**`n`n$valid`n`n## 安装") -or
        !$body.Contains('Codex、Google Antigravity 或两者') -or
        !$body.Contains('Codex, Google Antigravity or both') -or
        !$body.Contains('StellaTide-Bridge/blob/main/README.zh-CN.md#安装与更新') -or
        !$body.Contains('StellaTide-Bridge#install-and-update')) {
        throw 'Expected the tagged download, bilingual changes and source choices, and both Bridge links.'
    }
}

foreach ($fixture in '', $zh, $en, "$zh`n## What’s new`n-  ", "$valid`n$en", "$valid`nMore text",
        "$en`n$zh", "## What's Changed`n* Example", $valid.Replace("’", "'")) {
    try { & $render }
    catch {
        if ($_.Exception.Message -notlike 'Expected Simplified Chinese and English*') { throw }
        continue
    }
    throw "Expected rejection of invalid notes: $fixture"
}
Write-Host 'Release notes checks passed.'
