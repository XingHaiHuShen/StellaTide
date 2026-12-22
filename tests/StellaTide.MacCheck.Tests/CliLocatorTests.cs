using Xunit;

namespace StellaTide.MacCheck.Tests;

public sealed class CliLocatorTests
{
    private const string Home = "/Users/test";
    private const string Personal = Home + "/.local/bin/codex";
    private const string Npm = Home + "/.npm-global/bin/codex";
    private const string Brew = "/opt/homebrew/bin/codex";
    private const string Local = "/usr/local/bin/codex";

    [Fact]
    public void TerminalOrderWinsAndRetainsKnownSource()
    {
        var found = CliLocator.Find(null, "/missing:/usr/local/bin/:/opt/homebrew/bin", Home,
            entry => entry is Local or Brew or Personal ? entry : null);

        Assert.Equal(new CliLocation(CliSource.Local, Local, true, true), found);
    }

    [Fact]
    public void FinderFallbacksAreBoundedAndOrdered()
    {
        var probes = new List<string>();
        var found = CliLocator.Find(null, null, Home, path =>
        {
            probes.Add(path);
            return path;
        });

        Assert.Equal([Personal, Brew, Local, Npm], probes);
        Assert.Equal(new CliLocation(CliSource.Home, Personal, false, true), found);
    }

    [Theory]
    [InlineData(Brew, "Homebrew")]
    [InlineData(Local, "Local")]
    [InlineData(Npm, "Home")]
    public void FinderFindsAnInstallationOutsidePath(string file, string source)
    {
        var found = CliLocator.Find(null, "/bin:/usr/bin", Home, entry => entry == file ? file : null);

        Assert.Equal(new CliLocation(Enum.Parse<CliSource>(source), file, false, false), found);
    }

    [Fact]
    public void LinkedEntrypointsShareOneIdentityAndPreserveTheFirstLauncher()
    {
        const string first = "/工具 目录/bin/codex";
        var found = CliLocator.Find(null, "/工具 目录/bin:/工具 目录/bin/", Home,
            path => path is first or Brew ? "/pkg/codex.js" : null);

        Assert.Equal(new CliLocation(CliSource.Path, first, true, false), found);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OverrideIsOnPathOnlyForTheSameInstallation(bool same)
    {
        const string selected = "/custom bin/codex";
        var found = CliLocator.Find(selected, "/opt/homebrew/bin", Home, path =>
            path == selected ? selected : path == Brew ? (same ? selected : Brew) : null);

        Assert.Equal(new CliLocation(CliSource.Override, selected, same, !same), found);
    }

    [Theory]
    [InlineData("")]
    [InlineData("codex")]
    [InlineData("./codex")]
    [InlineData("~/bin/codex")]
    [InlineData("/missing")]
    [InlineData("/bin/../codex")]
    [InlineData("/bad\ncodex")]
    [InlineData("/bad\u2028codex")]
    [InlineData("/bad\u202ecodex")]
    [InlineData("/bin/codex; echo text")]
    [InlineData("/bin/$(other)")]
    public void InvalidOverrideNeverSilentlySelectsAnotherInstallation(string configured)
    {
        var found = CliLocator.Find(configured, "/opt/homebrew/bin", Home,
            entry => entry == "/missing" ? null : entry);

        Assert.Equal(new CliLocation(CliSource.Override, null, false, false), found);
    }

    [Fact]
    public void IgnoresCurrentDirectoryRelativeAndEmptyEntries()
    {
        var probes = new List<string>();
        var found = CliLocator.Find(null, ":.:./bin:../bin:bin:/tmp\0bad:~/bin::", "relative", path =>
        {
            probes.Add(path);
            return null;
        });

        Assert.Equal([Brew, Local], probes);
        Assert.Equal(new CliLocation(CliSource.Missing, null, false, false), found);
    }
}
