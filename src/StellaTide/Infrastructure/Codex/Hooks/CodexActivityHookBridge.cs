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

    public static string BuildCommand(string pipeName, string? stateDirectory = null)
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
              "try{if($x.WaitOne(200)){try{$o=$null;if([IO.File]::Exists($f)){$o=[IO.File]::ReadAllText($f)|ConvertFrom-Json};" +
              "if(($null-eq$o-or$k-ne1-or$o.TurnId-eq$t)-and($null-eq$o-or$o.TimestampTicks-lt$n)){[IO.File]::WriteAllText($f,$m)}}finally{$x.ReleaseMutex()}}}finally{$x.Dispose()}}}catch{};"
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
