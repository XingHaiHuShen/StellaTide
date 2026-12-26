using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Tests;

// Invoked by the Apple silicon smoke test. No part of the running app is touched.
internal static class BundleSwapCheck
{
    internal static void Run()
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(15)) throw new PlatformNotSupportedException();
        var temp = Directory.CreateTempSubdirectory("stellatide-swap-");
        string root = MacBundleVerifierCheck.PhysicalPath(temp.FullName);
        try
        {
            string Install(string test)
            {
                var current = Path.Combine(root, test, "StellaTide.app");
                Write(current, "old");
                return current;
            }

            RoundTrip(Install("更新 success"), rollback: false);
            RoundTrip(Install("rollback"), rollback: true);
            PartialExtraction(Install("incomplete"));
            ChangedExecutable(Install("changed"));
            ReplacedParent(Install("parent"));
            RejectLinks(Install("links"));
            ReadOnlyParent(Install("readonly"));
            PreserveBackup(Install("interrupted"), replace: false);
            PreserveBackup(Install("replaced"), replace: true);
            Console.WriteLine("Verified atomic app exchange, rollback, identity and backup safeguards.");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void Write(string app, string value)
    {
        foreach (var file in MacBundleVerifier.Files)
        {
            var path = Path.Combine(app, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, value);
        }
    }

    private static string Read(string app) => File.ReadAllText(Path.Combine(app, MacBundleVerifier.Executable));

    private static void RoundTrip(string installed, bool rollback)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        BundleSwap.CheckLocation(installed);
        Assert.Equal(installed, Assert.Single(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(installed)!)));
        using var swap = new BundleSwap(installed);
        var work = Path.GetDirectoryName(swap.StagedApp)!;
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(work));
        Assert.False(Path.Exists(swap.StagedApp));
        Write(swap.StagedApp, "new");
        swap.Swap();
        swap.VerifyForHandoff();
        Assert.True(swap.RecoveryRequired);
        Assert.Equal(("new", "old"), (Read(installed), Read(swap.StagedApp)));
        Assert.Throws<InvalidOperationException>(swap.Swap);
        if (rollback) swap.Rollback();
        else swap.Complete();
        Assert.False(swap.RecoveryRequired);
        Assert.Throws<InvalidOperationException>(swap.Rollback);
        swap.Dispose();
        Assert.Equal(rollback ? "old" : "new", Read(installed));
        Assert.False(Path.Exists(work));
    }

    private static void PartialExtraction(string installed)
    {
        using var swap = new BundleSwap(installed);
        string sibling = Path.Combine(Path.GetDirectoryName(swap.StagedApp)!, "unrelated");
        File.WriteAllText(sibling, "keep");
        Directory.CreateDirectory(Path.Combine(swap.StagedApp, "Contents", "MacOS"));
        Assert.Throws<IOException>(swap.Swap);
        swap.Dispose();
        Assert.False(Path.Exists(swap.StagedApp));
        Assert.Equal("keep", File.ReadAllText(sibling));
        Assert.Equal("old", Read(installed));
    }

    private static void ChangedExecutable(string installed)
    {
        using var swap = new BundleSwap(installed);
        Write(swap.StagedApp, "new");
        string executable = Path.Combine(installed, MacBundleVerifier.Executable);
        File.Move(executable, executable + ".saved");
        File.WriteAllText(executable, "other");
        Assert.Throws<IOException>(swap.Swap);
        Assert.Equal("other", Read(installed));
        Assert.Equal("old", File.ReadAllText(executable + ".saved"));
    }

    private static void ReplacedParent(string installed)
    {
        using var swap = new BundleSwap(installed);
        Write(swap.StagedApp, "new");
        string parent = Path.GetDirectoryName(installed)!;
        Directory.Move(parent, parent + ".moved");
        Write(installed, "other");
        Assert.Throws<IOException>(swap.Swap);
        Assert.Equal("other", Read(installed));
        Assert.Equal("old", Read(Path.Combine(parent + ".moved", "StellaTide.app")));
    }

    private static void RejectLinks(string installed)
    {
        string parent = Path.GetDirectoryName(installed)!;
        Directory.CreateSymbolicLink(parent + ".link", parent);
        Assert.Throws<IOException>(() => BundleSwap.CheckLocation(Path.Combine(parent + ".link", "StellaTide.app")));
        Assert.Throws<IOException>(() => new BundleSwap(Path.Combine(parent + ".link", "StellaTide.app")));
        using var swap = new BundleSwap(installed);
        Directory.CreateSymbolicLink(swap.StagedApp, installed);
        Assert.Throws<IOException>(swap.Swap);
        swap.Dispose();
        Assert.Equal("old", Read(installed));
    }

    private static void ReadOnlyParent(string installed)
    {
        if (!OperatingSystem.IsMacOS() || DarwinFile.CurrentUid == 0) return;
        var parent = Path.GetDirectoryName(installed)!;
        var mode = File.GetUnixFileMode(parent);
        try
        {
            File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Assert.Throws<IOException>(() => BundleSwap.CheckLocation(installed));
        }
        finally { File.SetUnixFileMode(parent, mode); }
        BundleSwap.CheckLocation(installed);
    }

    private static void PreserveBackup(string installed, bool replace)
    {
        using var swap = new BundleSwap(installed);
        Write(swap.StagedApp, "new");
        swap.Swap();
        if (replace)
        {
            Directory.Move(installed, installed + ".moved");
            Write(installed, "other");
            Assert.Throws<IOException>(swap.VerifyForHandoff);
            Assert.Throws<IOException>(swap.Rollback);
            Assert.Throws<IOException>(swap.Complete);
        }
        swap.Dispose();
        Assert.True(swap.RecoveryRequired);
        Assert.Equal("old", Read(swap.StagedApp));
        Assert.Equal(replace ? "other" : "new", Read(installed));
    }
}
