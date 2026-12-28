using System.Runtime.Versioning;
using System.Security;
using StellaTide.Infrastructure.Antigravity;

namespace StellaTide.Mac.Tests;

public sealed class MacAntigravityLocatorTests
{
    [Fact]
    public void SignatureCheckRequiresGoogleDeveloperIdAndTheCliIdentifierInOneArgument()
    {
        const string path = "/Applications/Sample App.app/Contents/Resources/agy";
        var start = MacAntigravityLocator.SignatureCheck(path);
        Assert.Equal("/usr/bin/codesign", start.FileName);
        Assert.False(start.UseShellExecute);
        Assert.True(start.RedirectStandardError && start.RedirectStandardOutput);
        Assert.Collection(start.ArgumentList,
            argument => Assert.Equal("--verify", argument),
            argument => Assert.Equal("--strict", argument),
            requirement =>
            {
                Assert.StartsWith("-R=anchor apple generic", requirement, StringComparison.Ordinal);
                Assert.Contains("identifier \"cli\"", requirement, StringComparison.Ordinal);
                Assert.Contains("certificate leaf[subject.OU] = \"EQHXZ8M8AV\"", requirement, StringComparison.Ordinal);
                Assert.Contains("certificate leaf[field.1.2.840.113635.100.6.1.13] exists", requirement, StringComparison.Ordinal);
            },
            argument => Assert.Equal(path, argument));
    }

    private sealed class DarwinFactAttribute : FactAttribute
    {
        public DarwinFactAttribute()
        {
            if (!OperatingSystem.IsMacOS()) Skip = "Requires Darwin file identity, permissions and links.";
        }
    }

    [DarwinFact]
    [SupportedOSPlatform("macos")]
    public void MissingFileLinkOrUnverifiedFileInsideSelectedBundleIsNeverRun()
    {
        var temp = Directory.CreateTempSubdirectory("stellatide-agy-mac-");
        try
        {
            var root = MacBundleVerifierCheck.PhysicalPath(temp.FullName);
            var directory = Directory.CreateDirectory(Path.Combine(root, "Sample.app", "Contents", "Resources"));
            var path = Path.Combine(directory.FullName, "agy");
            Assert.Throws<FileNotFoundException>(() => MacAntigravityLocator.Locate(path, default).Dispose());
            File.WriteAllText(path, "synthetic");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Assert.Throws<SecurityException>(() => MacAntigravityLocator.Locate(path, default).Dispose());
            var link = Path.Combine(root, "alias");
            Directory.CreateSymbolicLink(link, directory.FullName);
            Assert.Throws<SecurityException>(() => MacAntigravityLocator.Locate(Path.Combine(link, "agy"), default).Dispose());
        }
        finally { temp.Delete(recursive: true); }
    }
}
