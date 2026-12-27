using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using StellaTide.Application;
using StellaTide.Infrastructure.Settings;
using StellaTide.Mac.Infrastructure;
using StellaTide.MacCheck.Tests;

namespace StellaTide.Mac.Tests;

public sealed class MacResetFilesTests : IDisposable
{
    private const string Prefix = "stellatide-reset-";
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory(Prefix);
    private string Home => MacBundleVerifierCheck.PhysicalPath(_home.FullName);
    private string Folder => Path.Combine(Home, "Resets");
    private string Attempts => Path.Combine(Folder, "pending-rate-limit-reset.json");

    private MacResetFiles Open() => Assert.IsType<MacResetFiles>(MacResetFiles.TryOpen(Folder));

    // Called only by the synthetic test executable. Never open a real profile.
    internal static int ProbeLock(string directory)
    {
        var temp = MacBundleVerifierCheck.PhysicalPath(Path.TrimEndingDirectorySeparator(Path.GetTempPath()));
        var parent = Directory.GetParent(directory);
        if (parent?.Parent?.FullName != temp || !parent.Name.StartsWith(Prefix, StringComparison.Ordinal) ||
            directory != Path.Combine(parent.FullName, "Resets") || !Directory.Exists(directory)) return 2;
        using var files = MacResetFiles.TryOpen(directory);
        return files is null ? 3 : 0;
    }

    private async Task<int> ProbeFromAnotherProcess()
    {
        using var child = Process.Start(FakeCli.Launch("--check-reset-lock", Folder))!;
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            return child.ExitCode;
        }
        finally
        {
            if (!child.HasExited) child.Kill();
        }
    }

    [Fact]
    public async Task LeaseSurvivesCompetingThreadsAndProcessesUntilDisposal()
    {
        using var first = Open();
        Assert.Null(MacResetFiles.TryOpen(Folder));
        Assert.Null(await Task.Run(() => MacResetFiles.TryOpen(Folder + Path.DirectorySeparatorChar)));
        Assert.Equal(3, await ProbeFromAnotherProcess());
        await Task.Run(first.Dispose);
        Assert.Throws<ObjectDisposedException>(() => first.ReadAttempts());
        Assert.Throws<ObjectDisposedException>(() => first.WriteAttempts("[]"));
        Assert.Equal(0, await ProbeFromAnotherProcess());
        using var next = Open();
        Assert.Null(next.ReadAttempts());
    }

    [Fact]
    public void AttemptLedgerRoundTripsAndInvalidWritesLeaveThePreviousFileIntact()
    {
        const string json = """[{"CreditId":"合成卡","IdempotencyKey":"synthetic"}]""";
        using (var files = Open())
        {
            Assert.Null(files.ReadAttempts());
            files.WriteAttempts("[]");
            files.WriteAttempts(json);
            Assert.Throws<InvalidDataException>(() => files.WriteAttempts(new string('界', 500_000)));
            Assert.Equal(json, files.ReadAttempts());
            Assert.Equal(Attempts, Assert.Single(Directory.GetFiles(Folder)));
        }
        using var reopened = Open();
        Assert.Equal(json, reopened.ReadAttempts());
        File.WriteAllBytes(Attempts, [0xff]);
        Assert.Throws<InvalidDataException>(() => reopened.ReadAttempts());
    }

    [Fact]
    public void UpgradeProbeRequiresAnExistingUnrevokedGrantAndPreservesEveryFile()
    {
        Assert.False(MacAutoResetPreferences.HasLegacyGrant(Folder));
        Assert.False(Directory.Exists(Folder));
        string first = new('A', 64);
        string other = new('B', 64);
        string revoked = $"[\"{first}\"]";
        string pending;
        string? grants;
        using (var files = Open())
        {
            var preferences = new MacAutoResetPreferences(files);
            Assert.True(preferences.TrySetEnabled(first, true));
            Assert.True(preferences.TrySetEnabled(other, true));
            files.WriteAccounts(revoked: true, revoked);
            grants = files.ReadAccounts(revoked: false);
            var journal = new ResetAttemptJournal(files.ReadAttempts, files.WriteAttempts);
            journal.GetOrCreate("synthetic", new ResetContext(other), out _);
            pending = Assert.IsType<string>(files.ReadAttempts());
            Assert.False(MacAutoResetPreferences.HasLegacyGrant(Folder)); // Lease already held.
        }
        Assert.True(MacAutoResetPreferences.HasLegacyGrant(Folder));
        using (var files = Open())
        {
            Assert.Equal(grants, files.ReadAccounts(revoked: false));
            Assert.Equal(revoked, files.ReadAccounts(revoked: true));
            Assert.Equal(pending, files.ReadAttempts());
            files.WriteAccounts(revoked: false, revoked);
        }
        Assert.False(MacAutoResetPreferences.HasLegacyGrant(Folder));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("[]", null)]
    [InlineData("{", "[]")]
    [InlineData("[\"incomplete\"]", null)]
    [InlineData("[\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"]", "{")]
    public void AbsentEmptyOrInvalidGrantsAreNotMigrationEvidence(string? grants, string? revoked)
    {
        using (var files = Open())
        {
            if (grants != null) files.WriteAccounts(revoked: false, grants);
            if (revoked != null) files.WriteAccounts(revoked: true, revoked);
        }
        Assert.False(MacAutoResetPreferences.HasLegacyGrant(Folder));
    }

    [Fact]
    public void ReopeningTheJournalPreservesTheRequestButDoesNotRearmTheAccount()
    {
        var account = new string('A', 64);
        var context = new ResetContext(account);
        string key;
        using (var files = Open())
        {
            var preferences = new MacAutoResetPreferences(files);
            Assert.True(preferences.TrySetEnabled(account, true));
            Assert.True(preferences.TrySetEnabled(account, false));
            var journal = new ResetAttemptJournal(files.ReadAttempts, files.WriteAttempts);
            key = journal.GetOrCreate("synthetic", context, out var created);
            Assert.True(created);
            // Exit without recording a response or saving consent for a clean restart.
        }
        using var reopened = Open();
        Assert.False(new MacAutoResetPreferences(reopened).IsEnabled(account));
        var restored = new ResetAttemptJournal(reopened.ReadAttempts, reopened.WriteAttempts);
        Assert.Equal("synthetic", restored.GetPending(account)?.CreditId);
        Assert.Equal(key, restored.GetOrCreate("synthetic", context with { RetryPending = true }, out var fresh));
        Assert.False(fresh);
        reopened.WriteAttempts("[]");
        Assert.Throws<InvalidDataException>(() => restored.GetOrCreate("another", context, out _));
    }

    [Fact]
    public void InvalidLocationAndNonFileTargetsFailClosedWithoutReplacingThem()
    {
        Assert.Null(MacResetFiles.TryOpen("relative"));
        using (var files = Open())
        {
            Directory.CreateDirectory(Attempts);
            Assert.Throws<IOException>(() => files.ReadAttempts());
            Assert.Throws<IOException>(() => files.WriteAttempts("[]"));
            Assert.Empty(Directory.GetFiles(Folder));
        }
        Assert.Null(MacResetFiles.TryOpen(Folder));
        Assert.True(Directory.Exists(Attempts));
        Directory.Delete(Attempts);
        using var recovered = Open();
        Assert.Null(recovered.ReadAttempts());
    }

    private sealed class DarwinFactAttribute : FactAttribute
    {
        public DarwinFactAttribute()
        {
            if (!OperatingSystem.IsMacOS()) Skip = "Requires Darwin file types, permissions and links.";
        }
    }

    [DarwinFact]
    [SupportedOSPlatform("macos")]
    public void UpgradeProbeRequiresPrivateSingleLinkGrantFiles()
    {
        using (var files = Open())
            Assert.True(new MacAutoResetPreferences(files).TrySetEnabled(new string('A', 64), true));
        string path = Path.Combine(Folder, "auto-reset-accounts.json");
        var mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, mode | UnixFileMode.GroupRead);
        Assert.False(MacAutoResetPreferences.HasLegacyGrant(Folder));
        File.SetUnixFileMode(path, mode);
        Assert.True(MacAutoResetPreferences.HasLegacyGrant(Folder));
        Assert.Equal(0, Link(path, Path.Combine(Home, "alias")));
        Assert.False(MacAutoResetPreferences.HasLegacyGrant(Folder));
    }

    [DarwinFact]
    [SupportedOSPlatform("macos")]
    public void PrivateModesAreRequiredBeforeOpenAndAtEveryReadAndWrite()
    {
        const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        const UnixFileMode directoryMode = fileMode | UnixFileMode.UserExecute;
        using (var files = Open())
        {
            Assert.Equal(directoryMode, File.GetUnixFileMode(Folder));
            files.WriteAttempts("[]");
            Assert.Equal(fileMode, File.GetUnixFileMode(Attempts));
            File.SetUnixFileMode(Attempts, fileMode | UnixFileMode.GroupRead);
            Assert.Throws<IOException>(() => files.ReadAttempts());
            Assert.Throws<IOException>(() => files.WriteAttempts("unsafe"));
        }
        Assert.Null(MacResetFiles.TryOpen(Folder));
        Assert.Equal("[]", File.ReadAllText(Attempts));
        File.SetUnixFileMode(Attempts, fileMode);
        using (var files = Open())
        {
            File.SetUnixFileMode(Folder, directoryMode | UnixFileMode.OtherExecute);
            Assert.Throws<IOException>(() => files.ReadAttempts());
            Assert.Throws<IOException>(() => files.WriteAttempts("unsafe"));
        }
        Assert.Null(MacResetFiles.TryOpen(Folder));
    }

    [DllImport("libc", EntryPoint = "link", ExactSpelling = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string target);

    [DllImport("libc", EntryPoint = "mkfifo", ExactSpelling = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int MakeFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, ushort mode);

    [DarwinFact]
    [SupportedOSPlatform("macos")]
    public async Task LinksAndPipesCannotRedirectOrBlockPendingRequests()
    {
        using var files = Open();
        var target = Path.Combine(Home, "original");
        files.WriteAttempts("[]");
        File.Move(Attempts, target);
        File.CreateSymbolicLink(Attempts, target);
        Assert.Throws<IOException>(() => files.ReadAttempts());
        Assert.Throws<IOException>(() => files.WriteAttempts("unsafe"));
        File.Delete(Attempts);
        Assert.Equal(0, Link(target, Attempts));
        Assert.Throws<IOException>(() => files.ReadAttempts());
        Assert.Throws<IOException>(() => files.WriteAttempts("unsafe"));
        Assert.Equal("[]", File.ReadAllText(target));
        File.Delete(Attempts);
        Assert.Equal(0, MakeFifo(Attempts, 0x180)); // 0600
        await Task.Run(() =>
        {
            Assert.Throws<IOException>(() => files.ReadAttempts());
            Assert.Throws<IOException>(() => files.WriteAttempts("unsafe"));
        }).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [DarwinFact]
    [SupportedOSPlatform("macos")]
    public void AliasedOrReplacedDirectoryCannotReuseAnOpenLease()
    {
        using var files = Open();
        var alias = Path.Combine(Home, "alias");
        Directory.CreateSymbolicLink(alias, Folder);
        Assert.Null(MacResetFiles.TryOpen(Path.Combine(alias, "other")));
        Assert.False(Directory.Exists(Path.Combine(Folder, "other")));
        Directory.Move(Folder, Path.Combine(Home, "previous"));
        Directory.CreateDirectory(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Throws<IOException>(() => files.ReadAttempts());
        Assert.Throws<IOException>(() => files.WriteAttempts("unsafe"));
        Assert.False(File.Exists(Attempts));
    }

    public void Dispose() => _home.Delete(recursive: true);
}
