[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][string]$InstallDirectory,
    [switch]$UpdateHooks
)
$ErrorActionPreference = 'Stop'
$publishRoot = (Resolve-Path -LiteralPath $PublishDirectory).Path
$installRoot = (Resolve-Path -LiteralPath $InstallDirectory).Path
if ((Get-Item -LiteralPath $installRoot).Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw 'The installation directory must not be a directory link.'
}
$installedExecutable = Join-Path $installRoot 'StellaTide.exe'
$packageFiles = @('StellaTide.exe', 'README.md', 'LICENSE')
if ($publishRoot -eq $installRoot -or
    (Test-Path -LiteralPath (Join-Path $installRoot 'CodexUsageWidget.exe')) -or
    (Test-Path -LiteralPath (Join-Path $installRoot 'Usage Widget.exe')) -or
    (-not [IO.File]::Exists($installedExecutable) -and [IO.Directory]::GetFileSystemEntries($installRoot).Length -gt 0)) {
    throw 'Choose a separate empty directory or an existing StellaTide installation.'
}
foreach ($name in $packageFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $publishRoot $name) -PathType Leaf)) {
        throw "Missing package file: $name"
    }
    $target = Join-Path $installRoot $name
    if ((Test-Path -LiteralPath $target) -and
        ((Get-Item -LiteralPath $target).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Installation target must not be a link: $target"
    }
}
$backup = Join-Path $installRoot ('backup\' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path $backup | Out-Null
foreach ($name in $packageFiles) {
    $existing = Join-Path $installRoot $name
    if (Test-Path -LiteralPath $existing -PathType Leaf) { Copy-Item -LiteralPath $existing -Destination $backup }
}
if ($UpdateHooks) {
    $codexRoot = if ($env:CODEX_HOME) { $env:CODEX_HOME } else { Join-Path ([Environment]::GetFolderPath('UserProfile')) '.codex' }
    $hooksFile = Join-Path $codexRoot 'hooks.json'
    if (Test-Path -LiteralPath $hooksFile -PathType Leaf) {
        Copy-Item -LiteralPath $hooksFile -Destination (Join-Path $backup 'hooks.json')
    }
}
Get-Process -Name 'StellaTide' -ErrorAction SilentlyContinue | ForEach-Object {
    if ($_.Path -eq $installedExecutable) {
        Stop-Process -Id $_.Id
        $_.WaitForExit()
    }
}
try {
    foreach ($name in $packageFiles) {
        Copy-Item -LiteralPath (Join-Path $publishRoot $name) -Destination (Join-Path $installRoot $name)
    }
    if ($UpdateHooks) {
        $info = [Diagnostics.ProcessStartInfo]::new($installedExecutable)
        $info.ArgumentList.Add('--install-activity-hooks')
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardInput = $true
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
        $installer = [Diagnostics.Process]::Start($info)
        try {
            $output = $installer.StandardOutput.ReadToEndAsync()
            $errors = $installer.StandardError.ReadToEndAsync()
            $installer.StandardInput.WriteLine('y')
            $installer.StandardInput.Close()
            if (-not $installer.WaitForExit(30000)) { throw 'Hook installation timed out.' }
            # The preview includes other tools' commands. Do not log it.
            $null = $output.GetAwaiter().GetResult()
            $null = $errors.GetAwaiter().GetResult()
            if ($installer.ExitCode -ne 0) { throw 'Hook installation failed. Review the configuration in Settings > Run.' }
        } finally { $installer.Dispose() }
    }
    $app = Start-Process -FilePath $installedExecutable -WorkingDirectory $installRoot -WindowStyle Hidden -PassThru
    [pscustomobject]@{Installed=$installedExecutable;ProcessId=$app.Id;Backup=$backup;HookTrustRequired=[bool]$UpdateHooks}
} catch {
    # Keep the backup for explicit rollback. Do not overwrite a concurrently edited hook file.
    throw "Installation did not finish. Backup: $backup. $($_.Exception.Message)"
}
