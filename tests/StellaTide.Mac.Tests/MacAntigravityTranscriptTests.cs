using System.Runtime.Versioning;
using StellaTide.Infrastructure.Antigravity;

namespace StellaTide.Mac.Tests;

public sealed class MacAntigravityTranscriptTests
{
    private sealed class DarwinFactAttribute : FactAttribute
    {
        public DarwinFactAttribute()
        {
            if (!OperatingSystem.IsMacOS()) Skip = "Requires native Darwin permissions and file identity.";
        }
    }

    [DarwinFact]
    [SupportedOSPlatform("macos")]
    public void DropsPreviouslyCountedTranscriptsIfTheFileOrAnAncestorBecomesUnsafe()
    {
        var root = Directory.CreateTempSubdirectory("stellatide-mac-transcripts-");
        try
        {
            var home = MacBundleVerifierCheck.PhysicalPath(root.FullName);
            var logs = Path.Combine(home, ".gemini", "antigravity", "brain", Guid.NewGuid().ToString("D"),
                ".system_generated", "logs");
            Directory.CreateDirectory(logs);
            var path = Path.Combine(logs, "transcript.jsonl");
            File.WriteAllText(path, """
                {"step_index":1,"source":"MODEL","status":"DONE","type":"PLANNER_RESPONSE","created_at":"2026-12-09T01:00:00Z","input_tokens":10,"cache_read_tokens":40,"output_tokens":6,"model":"fixture"}
                """ + "\n");
            File.SetLastWriteTimeUtc(path, new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc));
            var reader = MacAntigravityTranscripts.Create(home);
            var day = new DateOnly(2026, 12, 9);
            long? Total() => reader.ReadUsage(day.AddDays(-1), day.AddDays(1), true, false, default)
                .Daily.SingleOrDefault()?.Tokens;
            Assert.Equal(56L, Total());
            var mode = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, mode | UnixFileMode.GroupWrite);
            Assert.Null(Total());
            File.SetUnixFileMode(path, mode);
            Assert.Equal(56L, Total());

            var other = Path.Combine(home, "original");
            File.Move(path, other);
            File.CreateSymbolicLink(path, other);
            Assert.Null(Total());
            File.Delete(path);
            File.Move(other, path);
            Assert.Equal(56L, Total());
            Directory.Move(logs, other);
            Directory.CreateSymbolicLink(logs, other);
            Assert.Null(Total());
        }
        finally { root.Delete(recursive: true); }
    }
}
