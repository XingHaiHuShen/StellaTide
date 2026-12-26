using StellaTide.Infrastructure.Windows;

namespace StellaTide.Tests;

public sealed class WindowsAppRestartTests
{
    [Fact]
    public void NormalRestartUsesTheCurrentExecutableWithoutACommandShellOrArguments()
    {
        var directory = Path.Combine(Path.GetTempPath(), "Widget & Tools");
        var executable = Path.Combine(directory, "StellaTide.exe");
        var start = WindowsAppRestart.StartInfo(executable, usagePreview: false);

        Assert.Equal(executable, start.FileName);
        Assert.Empty(start.WorkingDirectory);
        Assert.False(start.UseShellExecute);
        Assert.Empty(start.ArgumentList);
        Assert.Empty(start.Arguments);
    }

    [Fact]
    public void PreviewAndFrameworkHostRestartInTheSameMode()
    {
        var host = Path.Combine(Path.GetTempPath(), "dotnet.exe");
        var start = WindowsAppRestart.StartInfo(host, usagePreview: true);

        Assert.Equal(host, start.FileName);
        Assert.Empty(start.WorkingDirectory);
        Assert.Equal([Path.Combine(AppContext.BaseDirectory, "StellaTide.dll"), "--preview-usage"], start.ArgumentList);
    }

    [Fact]
    public void MissingOrRelativeExecutableReportsFailure()
    {
        Assert.False(WindowsAppRestart.TryLaunch(null, false));
        Assert.False(WindowsAppRestart.TryLaunch("StellaTide.exe", false));
        var missing = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName(), "StellaTide.exe");
        Assert.False(WindowsAppRestart.TryLaunch(missing, false));
    }
}
