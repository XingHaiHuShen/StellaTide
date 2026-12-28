using System.IO;
using System.Runtime.InteropServices;
using StellaTide.Infrastructure.Antigravity;

namespace StellaTide.Tests;

public sealed class WindowsAntigravityTranscriptTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("stellatide-win-transcripts-");
    private static readonly DateOnly Day = new(2026, 12, 9);
    private static readonly DateTime Written = new(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);
    private const string Row = """
        {"step_index":1,"source":"MODEL","status":"DONE","type":"PLANNER_RESPONSE","created_at":"2026-12-09T01:00:00Z","input_tokens":10,"cache_read_tokens":40,"output_tokens":6,"model":"fixture"}
        """;

    [Fact]
    public void RejectsMultipleLinksAndReadsOnlyTheReplacementAtTheSameTimestamps()
    {
        var path = Path.Combine(_root.FullName, ".gemini", "antigravity", "brain", Guid.NewGuid().ToString("D"),
            ".system_generated", "logs", "transcript.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Row + "\n");
        File.SetLastWriteTimeUtc(path, Written);
        var created = File.GetCreationTimeUtc(path);
        var reader = WindowsAntigravityTranscripts.Create(_root.FullName);
        long Total() => Assert.Single(reader.ReadUsage(Day.AddDays(-1), Day.AddDays(1), true, false, default).Daily).Tokens;
        Assert.Equal(56L, Total());

        var prior = Path.Combine(_root.FullName, "old");
        File.Move(path, prior);
        File.WriteAllText(path, Row.Replace(":10,", ":20,", StringComparison.Ordinal) + "\n");
        File.SetCreationTimeUtc(path, created);
        File.SetLastWriteTimeUtc(path, Written);
        Assert.Equal(66L, Total());
        var alias = Path.Combine(_root.FullName, "alias");
        Assert.True(CreateHardLink(alias, path, IntPtr.Zero));
        var unavailable = reader.ReadUsage(Day.AddDays(-1), Day.AddDays(1), true, true, default);
        Assert.Empty(unavailable.Daily);
        Assert.Empty(unavailable.Analysis!.Days);
        File.Delete(alias);
        Assert.Equal(66L, Total());
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.False(handle.IsInvalid);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string name, string target, IntPtr attributes);

    public void Dispose() => _root.Delete(recursive: true);
}
