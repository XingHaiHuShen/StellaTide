namespace StellaTide.Infrastructure.Antigravity;

// Keep the platform's verification lease for one read. Recheck the launch
// path after preparing each command, even when the file itself is locked.
internal sealed class AntigravityExecutable(string path, IDisposable? lease = null, Action? verify = null) : IDisposable
{
    internal string Path { get; } = path;

    internal void Verify() => verify?.Invoke();

    public void Dispose() => lease?.Dispose();
}
