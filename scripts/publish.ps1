[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$solution = Join-Path $repositoryRoot 'StellaTide.slnx'
$project = Join-Path $repositoryRoot 'src\StellaTide\StellaTide.csproj'
$releaseRoot = [IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts\release'))
$publishDirectory = [IO.Path]::GetFullPath((Join-Path $releaseRoot $Runtime))
$archivePath = Join-Path $releaseRoot "StellaTide-$Runtime.zip"

if (-not $publishDirectory.StartsWith($releaseRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Unsafe publish directory: $publishDirectory"
}

foreach ($path in @($releaseRoot, $publishDirectory, $archivePath)) {
    if ((Test-Path -LiteralPath $path) -and
        ((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Release output must not be a link: $path"
    }
}

[IO.Directory]::CreateDirectory($releaseRoot) | Out-Null

Push-Location $repositoryRoot
try {
    # Keep cold builds and CLI fixtures in other projects from competing with
    # the pipe and socket deadlines. Tests within each project still run in parallel.
    dotnet test $solution -c Release -maxcpucount:1
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }

    dotnet publish $project `
        -c Release `
        -r $Runtime `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:PublishTrimmed=false `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $publishDirectory
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }

    # Reuse the publish directory without deleting it or packaging unrelated files.
    $packageFiles = foreach ($name in 'StellaTide.exe', 'LICENSE', 'README.md') {
        $file = Join-Path $publishDirectory $name
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) {
            throw "Missing package file: $name"
        }
        $file
    }

    Compress-Archive -LiteralPath $packageFiles -DestinationPath $archivePath -Force
    Write-Host "Portable release created: $archivePath"
}
finally {
    Pop-Location
}
