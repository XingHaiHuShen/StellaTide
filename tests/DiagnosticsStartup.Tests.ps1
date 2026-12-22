# Run against the single executable copied into the clean runner's temporary ZIP directory.
param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'
$homePath = Join-Path $Directory ([Guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $homePath)
$cli = Join-Path $homePath 'codex.cmd'
Set-Content -LiteralPath $cli -Encoding ascii -Value '@echo unexpected>"%~dp0started.txt"'
$info = [Diagnostics.ProcessStartInfo]::new((Join-Path $Directory 'StellaTide.exe'))
$info.UseShellExecute = $false
$info.WindowStyle = 'Hidden'
$info.ArgumentList.Add('--diagnose')
$info.Environment['CODEX_HOME'] = $homePath
$info.Environment['STELLATIDE_CODEX_PATH'] = $cli
$child = [Diagnostics.Process]::Start($info)
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        if ($child.HasExited) { throw "Diagnostic startup failed ($($child.ExitCode))." }
        $child.Refresh()
        if ($child.MainWindowTitle -match 'Diagnostics|诊断') { break }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)
    if ($child.MainWindowTitle -notmatch 'Diagnostics|诊断' -or !$child.CloseMainWindow() -or
        !$child.WaitForExit(15000) -or $child.ExitCode -ne 0) {
        throw 'The diagnostic window failed to open and close normally.'
    }
    if (@(Get-ChildItem -LiteralPath $homePath -Force).Count -ne 1) {
        throw 'Opening diagnostics started the CLI or wrote to its home.'
    }
} finally {
    if (!$child.HasExited) { $child.Kill($true) }
    $child.Dispose()
}
