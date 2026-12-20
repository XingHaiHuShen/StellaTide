namespace StellaTide.Infrastructure.Updates;

internal static class GitHubReleaseNotes
{
    internal static (string English, string Chinese) Parse(string body)
    {
        var lines = body.ReplaceLineEndings("\n").Split('\n');
        return (ReleaseNotes(lines, "## What’s new"), ReleaseNotes(lines, "## 更新内容"));
    }

    private static string ReleaseNotes(string[] lines, string heading)
    {
        // Notes are optional. Never substitute the full release body or GitHub's generated PR list.
        var start = Array.IndexOf(lines, heading);
        if (start < 0 || Array.LastIndexOf(lines, heading) != start)
        {
            return string.Empty;
        }

        var notes = new List<string>();
        foreach (var line in lines.Skip(start + 1))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                break;
            }
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!line.StartsWith("- ", StringComparison.Ordinal) || line.Length == 2 || char.IsWhiteSpace(line[2]))
            {
                return string.Empty;
            }
            notes.Add("• " + line[2..].TrimEnd());
        }
        return string.Join(Environment.NewLine, notes);
    }
}
