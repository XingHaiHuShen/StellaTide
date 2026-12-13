#Requires -Version 7.0
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$bridgeRoot = Join-Path $repositoryRoot 'artifacts\obsidian\stellatide-bridge'
$releaseRoot = Join-Path $repositoryRoot 'artifacts\release'
$manifest = Get-Content -Raw -LiteralPath (Join-Path $repositoryRoot 'integrations\obsidian\stellatide-bridge\manifest.json') | ConvertFrom-Json
if ($manifest.id -cne 'stellatide-bridge' -or $manifest.version -notmatch '^\d+\.\d+\.\d+$') {
    throw 'Unexpected StellaTide Bridge plugin ID or version.'
}
$archivePath = Join-Path $releaseRoot "StellaTide-Bridge-$($manifest.version).zip"
$files = @{
    'main.js' = Join-Path $bridgeRoot 'main.js'
    'manifest.json' = Join-Path $bridgeRoot 'manifest.json'
    'LICENSE' = Join-Path $repositoryRoot 'LICENSE'
}
foreach ($path in @((Join-Path $repositoryRoot 'artifacts'), (Split-Path $bridgeRoot), $bridgeRoot, $releaseRoot, $archivePath) + $files.Values) {
    if ((Test-Path -LiteralPath $path) -and
        ((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Package input or output must not be a link: $path"
    }
}

Push-Location $repositoryRoot
try {
    node --test integrations/obsidian/tests/*.test.js
    if ($LASTEXITCODE -ne 0) { throw 'Bridge tests failed.' }
    node integrations/obsidian/build.js
    if ($LASTEXITCODE -ne 0) { throw 'Bridge build failed.' }
    node --check $files['main.js']
    if ($LASTEXITCODE -ne 0) { throw 'Invalid Bridge bundle.' }

    # Whitelist the three distributable files, even when the build folder has been reused.
    $buffer = [IO.MemoryStream]::new()
    try {
        $zip = [IO.Compression.ZipArchive]::new($buffer, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            foreach ($name in 'main.js', 'manifest.json', 'LICENSE') {
                [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                    $zip, $files[$name], "stellatide-bridge/$name") | Out-Null
            }
        }
        finally {
            $zip.Dispose()
        }
        [IO.Directory]::CreateDirectory($releaseRoot) | Out-Null
        [IO.File]::WriteAllBytes($archivePath, $buffer.ToArray())
    }
    finally {
        $buffer.Dispose()
    }
    Write-Host "Bridge package created: $archivePath"
}
finally {
    Pop-Location
}
