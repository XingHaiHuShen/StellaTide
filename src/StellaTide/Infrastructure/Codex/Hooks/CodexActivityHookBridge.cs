namespace StellaTide.Infrastructure.Codex.Hooks;

public static class CodexActivityHookBridge
{
    public const int HookTimeoutSeconds = 3;

    // Codex writes UTF-8 bytes. Console.In may inherit a legacy code page
    // that consumes a JSON escape as part of a multibyte character.
    internal const string ReadInput =
        "$h=[IO.StreamReader]::new([Console]::OpenStandardInput(),[Text.Encoding]::UTF8).ReadToEnd()|ConvertFrom-Json;";

    public static string Command => BuildCommand(CodexActivityPipeClient.DefaultPipeName);

    public static string PermissionCommand => BuildPermissionCommand(CodexActivityPipeClient.DefaultPipeName);

    // The approval prompt waits for this hook. Send only live metadata, with no
    // retries, state-file writes, stdout or decision, even if the widget is closed.
    internal static string BuildPermissionCommand(string pipeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        var escapedPipeName = pipeName.Replace("'", "''", StringComparison.Ordinal);
        return "$ErrorActionPreference='Stop';try{" +
               ReadInput +
               "$s=$h.session_id;$t=$h.turn_id;" +
               "if($h.hook_event_name-ceq'PermissionRequest'-and$s-is[string]-and$t-is[string]-and" +
               "$s-match'^[a-zA-Z0-9_-]{1,256}$'-and$t-match'^[a-zA-Z0-9_-]{1,256}$'){" +
               "$m=[ordered]@{Kind=3;SessionId=$s;TurnId=$t;TimestampTicks=[DateTime]::UtcNow.Ticks}|ConvertTo-Json -Compress;" +
               "$b=[Text.Encoding]::UTF8.GetBytes($m);" +
               "$p=[IO.Pipes.NamedPipeClientStream]::new('.'," +
               $"'{escapedPipeName}',[IO.Pipes.PipeDirection]::Out,[IO.Pipes.PipeOptions]::Asynchronous);" +
               "try{$p.Connect(50);$f=[byte[]]([BitConverter]::GetBytes([int]$b.Length)+$b);" +
               "[void]$p.WriteAsync($f,0,$f.Length).Wait(100)}finally{$p.Dispose()}" +
               "}}catch{};exit 0";
    }

    // The exact v1.3.2–2.1.0 script is needed for reviewed upgrades only.
    internal static string BeforeAtomicState => BuildCommand(CodexActivityPipeClient.DefaultPipeName, null,
        "$o=$null;if([IO.File]::Exists($f)){$o=[IO.File]::ReadAllText($f)|ConvertFrom-Json};" +
        "if(($null-eq$o-or$k-ne1-or$o.TurnId-eq$t)-and($null-eq$o-or$o.TimestampTicks-lt$n)){[IO.File]::WriteAllText($f,$m)}");

    // Run under the per-session mutex. IO failures skip persistence and leave
    // pipe delivery intact. Only a successful read can establish corruption.
    // PowerShell normally ignores property case and can unwrap single-element
    // arrays. Match the shape and tick range used by the widget's JSON reader.
    // PowerShell binds $null to an empty path in File.Replace on both hosts.
    private static readonly string SaveState = string.Join(' ', """
        if (($k -ne 2 -and $t.Length -gt 256) -or
            ([IO.File]::GetAttributes($q) -band [IO.FileAttributes]::ReparsePoint)) { throw };
        $o=$null; $exists=[IO.File]::Exists($f);
        if ($exists) {
            $file=[IO.FileInfo]::new($f);
            if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw };
            $reader=[IO.StreamReader]::new([IO.File]::OpenRead($f));
            try { $raw=if ($reader.BaseStream.Length -le 4096) { $reader.ReadToEnd() } }
            finally { $reader.Dispose() };
            try {
                if ($raw.TrimStart()[0] -ne '{') { throw };
                $o=$raw|ConvertFrom-Json;
                $keys=$o.PSObject.Properties.Name;
                foreach ($key in 'Kind','SessionId','TimestampTicks') {
                    if ($keys -cnotcontains $key) { throw }
                }
            } catch { $o=$null };
            if ($o.SessionId -isnot [string] -or $o.SessionId -ne $s -or
                ($o.Kind -isnot [long] -and $o.Kind -isnot [int]) -or $o.Kind -notin 0,1,2 -or
                ($null -ne $o.TurnId -and $o.TurnId -isnot [string]) -or
                ($o.Kind -ne 2 -and ($keys -cnotcontains 'TurnId' -or $o.TurnId.Length -gt 256 -or
                    [string]::IsNullOrWhiteSpace($o.TurnId))) -or
                ($o.TimestampTicks -isnot [long] -and $o.TimestampTicks -isnot [int]) -or
                $o.TimestampTicks -le 0 -or $o.TimestampTicks -gt [DateTime]::MaxValue.Ticks) {
                $o=$null
            };
            if ($null -eq $o -and $file.LastWriteTimeUtc.Ticks -gt $n) { throw }
        };
        if ($null -eq $o -or (($k -ne 1 -or $o.TurnId -ceq $t) -and $o.TimestampTicks -lt $n)) {
            $temp=$f+'.'+[guid]::NewGuid().ToString('N')+'.tmp';
            $writer=[IO.StreamWriter]::new([IO.File]::Open($temp,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write));
            try {
                try { $writer.Write($m) } finally { $writer.Dispose() };
                if ($exists) { [IO.File]::Replace($temp,$f,[NullString]::Value) }
                else { [IO.File]::Move($temp,$f) }
            } finally { [IO.File]::Delete($temp) }
        }
        """.Split('\n', StringSplitOptions.TrimEntries));

    public static string BuildCommand(string pipeName, string? stateDirectory = null) =>
        BuildCommand(pipeName, stateDirectory, SaveState);

    private static string BuildCommand(string pipeName, string? stateDirectory, string saveState)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        var escapedPipeName = pipeName.Replace("'", "''", StringComparison.Ordinal);

        var statePathExpression = stateDirectory is null
            ? "[IO.Path]::Combine([Environment]::GetFolderPath('LocalApplicationData'),'StellaTide','activity-state')"
            : "'" + stateDirectory.Replace("'", "''", StringComparison.Ordinal) + "'";
        var persist = pipeName == CodexActivityPipeClient.DefaultPipeName || stateDirectory is not null
            ? "$q=" + statePathExpression + ";" +
              "try{if($s-match'^[a-zA-Z0-9_-]{1,128}$'){[IO.Directory]::CreateDirectory($q)|Out-Null;" +
              "$f=[IO.Path]::Combine($q,$s+'.json');$x=[Threading.Mutex]::new($false,('Local\\StellaTide.ActivityState.'+$s));" +
              "try{if($x.WaitOne(200)){try{" + saveState + "}finally{$x.ReleaseMutex()}}}finally{$x.Dispose()}}}catch{};"
            : string.Empty;
        return "$ErrorActionPreference='Stop';try{" +
               ReadInput +
               "$k=@{'UserPromptSubmit'=0;'Stop'=1;'Interrupt'=1;'SessionEnd'=2}[[string]$h.hook_event_name];" +
               "$s=[string]$h.session_id;$t=[string]$h.turn_id;" +
               "if($null-ne$k-and-not[string]::IsNullOrWhiteSpace($s)-and" +
               "($k-eq2-or-not[string]::IsNullOrWhiteSpace($t))){" +
               "$u=$null;if($k-ne2){$u=$t};" +
               "$n=[DateTime]::UtcNow.Ticks;" +
               "$m=[ordered]@{Kind=$k;SessionId=$s;TurnId=$u;TimestampTicks=$n}|ConvertTo-Json -Compress;" +
               persist +
               "$b=[Text.Encoding]::UTF8.GetBytes($m);" +
               "$p=[IO.Pipes.NamedPipeClientStream]::new('.'," +
               $"'{escapedPipeName}',[IO.Pipes.PipeDirection]::Out," +
               "[IO.Pipes.PipeOptions]::Asynchronous);" +
               "try{" +
               "for($a=0;$a-lt3;$a++){try{$p.Connect(250);break}catch{if($a-eq2){throw};Start-Sleep -Milliseconds 50}};" +
               "$l=[BitConverter]::GetBytes([int]$b.Length);" +
               "$p.Write($l,0,$l.Length);$p.Write($b,0,$b.Length);$p.Flush()" +
               "}finally{$p.Dispose()}" +
               "}}catch{[Console]::Error.WriteLine('Codex activity delivery failed; local state will be retried by the widget.')" +
               "};[Console]::Out.WriteLine('{\"continue\":true}')";
    }
}
