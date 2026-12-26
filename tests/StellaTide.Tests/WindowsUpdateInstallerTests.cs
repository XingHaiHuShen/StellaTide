using System.IO.Compression;
using System.Security.Cryptography;
using StellaTide.Application.Updates;
using StellaTide.Infrastructure.Windows;

namespace StellaTide.Tests;

public sealed class WindowsUpdateInstallerTests : IDisposable
{
    private static readonly Version Current = new(1, 1, 0, 0);
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("StellaTide.Update.Tests.");
    private string Archive => Path.Combine(_folder.FullName, "update.zip");
    private string Installed(string name) => Path.Combine(_folder.FullName, name);

    [Theory]
    [InlineData("StellaTide.exe")]
    [InlineData("README.md")]
    [InlineData("LICENSE")]
    public void ReaderDenyingRenameStopsPreparationBeforeAnyBackup(string name)
    {
        foreach (var file in WindowsUpdateFiles.Names)
        {
            File.WriteAllText(Installed(file), "old " + file);
        }
        var executable = Installed(WindowsUpdateFiles.Executable);
        using (File.Open(Installed(name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            // The file is readable, but a replace would fail with ERROR_SHARING_VIOLATION.
            Assert.Equal("old " + name, File.ReadAllText(Installed(name)));
            var blocked = Assert.Throws<UpdateBlockedException>(() => WindowsUpdateFiles.Create(executable));
            Assert.Equal(UpdateBlocker.FileInUse, blocked.Reason);
            Assert.False(Directory.Exists(Installed("backup")));
        }
        var retry = WindowsUpdateFiles.Create(executable);
        Assert.True(Directory.Exists(retry.Incoming));
    }

    [Fact]
    public void MissingDocumentsDoNotBlockPreparation()
    {
        var executable = Installed(WindowsUpdateFiles.Executable);
        File.WriteAllText(executable, "old");
        var files = WindowsUpdateFiles.Create(executable);
        files.CheckTargetsAvailable();
        Assert.False(File.Exists(Installed("README.md")));
        Assert.False(File.Exists(Installed("LICENSE")));
    }

    [Fact]
    public void ReplaceableDocumentDoesNotNeedToShareReadAccess()
    {
        var files = Prepare(out var hashes);
        using (File.Open(Installed("README.md"), FileMode.Open, FileAccess.Read, FileShare.Delete))
        {
            files.CheckTargetsAvailable();
            Assert.True(files.Apply(hashes, _ => true));
        }
        Assert.Equal("new README.md", File.ReadAllText(Installed("README.md")));
        Assert.Equal("old README.md", File.ReadAllText(Path.Combine(files.Backup, "README.md")));
    }

    [Fact]
    public void WriterSharingAllAccessStillConflictsWithExecutableVerification()
    {
        var executable = Installed(WindowsUpdateFiles.Executable);
        File.WriteAllText(executable, "original");
        using var writer = File.Open(executable, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var blocked = Assert.Throws<UpdateBlockedException>(() => WindowsUpdateFiles.Create(executable));
        Assert.Equal(UpdateBlocker.FileInUse, blocked.Reason);
        Assert.False(Directory.Exists(Installed("backup")));
    }

    [Fact]
    public void ByteRangeLockDuringBackupCanBeRetriedWithoutChangingTheOriginal()
    {
        var executable = Installed(WindowsUpdateFiles.Executable);
        File.WriteAllText(executable, "original");
        using (var reader = File.Open(executable, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            reader.Lock(0, 1);
            var files = WindowsUpdateFiles.Create(executable);
            var blocked = Assert.Throws<UpdateBlockedException>(() => files.CopyHelper());
            Assert.Equal(UpdateBlocker.FileInUse, blocked.Reason);
            files.DiscardPreparedFiles();
            Assert.False(Directory.Exists(files.Backup));
        }
        var retry = WindowsUpdateFiles.Create(executable);
        using var helper = retry.CopyHelper();
        Assert.Equal("original", File.ReadAllText(executable));
    }

    [Fact]
    public void NewLockDuringPreparationIsDetectedBeforeCommitAndDoesNotChangeInstalledFiles()
    {
        var files = Prepare(out var hashes);
        using (File.OpenRead(files.Target))
        {
            files.VerifyPrepared(hashes);
            var blocked = Assert.Throws<UpdateBlockedException>(files.CheckTargetsAvailable);
            Assert.Equal(UpdateBlocker.FileInUse, blocked.Reason);
            files.DiscardPreparedFiles();
        }
        Assert.False(Directory.Exists(files.Backup));
        foreach (var file in WindowsUpdateFiles.Names)
        {
            Assert.Equal("old " + file, File.ReadAllText(Installed(file)));
        }
    }

    [Fact]
    public async Task DevelopmentBuildCannotReplaceItselfOrBecomeAHelper()
    {
        var installer = new WindowsUpdateInstaller();
        Assert.False(installer.IsSupported);
        Assert.Equal(-1, WindowsUpdateInstaller.RunHelper());
        var release = Package();
        await Assert.ThrowsAsync<NotSupportedException>(() => installer.StartAsync(Archive, release, CancellationToken.None));
    }

    [Theory]
    [InlineData("StellaTide.exe")]
    [InlineData("backup/StellaTide.exe")]
    [InlineData("backup/not-a-transaction/StellaTide.exe")]
    [InlineData("elsewhere/14c2656f442b4221a95a453291dd3a4d/StellaTide.exe")]
    [InlineData("backup/14c2656f442b4221a95a453291dd3a4d/another.exe")]
    public void RejectsArbitraryHelperLocations(string path)
    {
        Assert.Throws<IOException>(() => WindowsUpdateFiles.FromHelper(Installed(path)));
    }

    [Fact]
    public void HandoffDerivesOnlyTheOriginalTargetFromTheBackupPath()
    {
        var files = Prepare(out var hashes);
        var helper = WindowsUpdateFiles.FromHelper(files.Helper);
        Assert.Equal(files.PipeName, helper.PipeName);
        Assert.Equal(Installed("StellaTide.exe"), helper.Target);
        helper.VerifyPrepared(hashes);
        File.WriteAllText(files.Target, "another installation");
        Assert.Throws<IOException>(() => helper.VerifyPrepared(hashes));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HelperKeepsDiagnosticsOutUntilStartupOrRollbackFinishes(bool starts)
    {
        var files = Prepare(out var hashes);
        var helper = WindowsUpdateFiles.FromHelper(files.Helper);
        Assert.Throws<IOException>(() => WindowsUpdateGate.JoinUpdate(helper.Target));
        using var parent = WindowsUpdateGate.StartUpdate(files.Target);
        Assert.Null(WindowsUpdateGate.TryStartDiagnostic(files.Target));
        using (WindowsUpdateGate.JoinUpdate(helper.Target))
        {
            parent.Dispose();
            Assert.Null(WindowsUpdateGate.TryStartDiagnostic(files.Target));
            Assert.Equal(starts, helper.Apply(hashes, target =>
            {
                Assert.Null(WindowsUpdateGate.TryStartDiagnostic(target));
                return starts;
            }));
            Assert.Null(WindowsUpdateGate.TryStartDiagnostic(files.Target));
            Assert.Equal(starts ? "new StellaTide.exe" : "old StellaTide.exe", File.ReadAllText(files.Target));
        }
        using var diagnostic = WindowsUpdateGate.TryStartDiagnostic(files.Target);
        Assert.NotNull(diagnostic);
    }

    [Fact]
    public void RejectsMismatchedOrNonNewerDownloadsBeforeExtraction()
    {
        var release = Package();
        foreach (var invalid in new[]
        {
            release with { Size = release.Size + 1 },
            release with { Sha256 = new string('a', 64) },
            release with { Sha256 = "invalid" },
            release with { Version = new Version(1, 0, 0) },
            release with { Version = new Version(1, 1, 0) },
            release with { Version = new Version(1, 2, 0, 1) },
        })
        {
            Assert.Throws<InvalidDataException>(() =>
                WindowsUpdatePackage.Extract(Archive, invalid, Current, _folder.FullName, CancellationToken.None));
        }
        Assert.Throws<OperationCanceledException>(() =>
            WindowsUpdatePackage.Extract(Archive, release, Current, _folder.FullName, new CancellationToken(true)));
        Assert.Single(_folder.GetFiles());
    }

    [Theory]
    [InlineData("../escaped.txt")]
    [InlineData("subfolder/LICENSE")]
    [InlineData("license")]
    [InlineData("README.md")]
    [InlineData("LICENSE", (int)FileAttributes.ReparsePoint)]
    [InlineData("LICENSE", (int)FileAttributes.Directory)]
    [InlineData("LICENSE", unchecked((int)0xA0000000))]
    [InlineData("LICENSE", 0, true)]
    public void RejectsExtraDuplicateNestedOrLinkedEntries(string name, int attributes = 0, bool extra = false)
    {
        var release = Package(name, attributes, extra);
        var incoming = _folder.CreateSubdirectory("incoming");
        Assert.Throws<InvalidDataException>(() =>
            WindowsUpdatePackage.Extract(Archive, release, Current, incoming.FullName, CancellationToken.None));
        Assert.Empty(incoming.GetFileSystemInfos());
        Assert.False(File.Exists(Installed("escaped.txt")));
    }

    [Fact]
    public void AMatchingDigestDoesNotAuthorizeAnInvalidWindowsImage()
    {
        var release = Package();
        var incoming = _folder.CreateSubdirectory("incoming");
        Assert.Throws<InvalidDataException>(() =>
            WindowsUpdatePackage.Extract(Archive, release, Current, incoming.FullName, CancellationToken.None));
        Assert.Equal("invalid image", File.ReadAllText(Path.Combine(incoming.FullName, "StellaTide.exe")));
    }

    [Fact]
    public void SuccessfulReplacementPreservesThePreviousThreeFilesAndOtherUserFiles()
    {
        var files = Prepare(out var hashes);
        var result = files.Apply(hashes, path =>
        {
            Assert.Equal(files.Target, path);
            Assert.Equal("new StellaTide.exe", File.ReadAllText(path));
            return true;
        });
        Assert.True(result);
        foreach (var name in WindowsUpdateFiles.Names)
        {
            Assert.Equal("new " + name, File.ReadAllText(Installed(name)));
            Assert.Equal("old " + name, File.ReadAllText(Path.Combine(files.Backup, name)));
        }
        Assert.False(Directory.Exists(files.Incoming));
        Assert.Equal("unchanged", File.ReadAllText(Installed("settings.json")));
    }

    [Fact]
    public void FailedStartupRestoresExistingFilesAndRemovesNewDocuments()
    {
        var files = Prepare(out var hashes, withReadme: false);
        Assert.False(files.Apply(hashes, _ => false));
        Assert.Equal("old StellaTide.exe", File.ReadAllText(files.Target));
        Assert.Equal("old LICENSE", File.ReadAllText(Installed("LICENSE")));
        Assert.False(File.Exists(Installed("README.md")));
        Assert.Equal("unchanged", File.ReadAllText(Installed("settings.json")));
        Assert.False(Directory.Exists(files.Incoming));
    }

    [Fact]
    public void LockedDocumentDuringRollbackKeepsItsBackupAndDoesNotPreventRestart()
    {
        var files = Prepare(out var hashes);
        FileStream? locked = null;
        try
        {
            Assert.False(files.Apply(hashes, _ =>
            {
                locked = File.OpenRead(Installed("README.md"));
                return false;
            }));
            Assert.Equal("old StellaTide.exe", File.ReadAllText(files.Target));
            Assert.Equal("old LICENSE", File.ReadAllText(Installed("LICENSE")));
            Assert.Equal("old README.md", File.ReadAllText(Path.Combine(files.Backup, "README.md")));
        }
        finally
        {
            locked?.Dispose();
        }
    }

    [Fact]
    public void PartialReplacementRestoresEarlierDocumentsIfAnotherFileIsLocked()
    {
        var files = Prepare(out var hashes);
        using var locked = File.OpenRead(Installed("README.md"));
        Assert.False(files.Apply(hashes, _ => throw new Xunit.Sdk.XunitException("Unexpected startup.")));
        Assert.Equal("old LICENSE", File.ReadAllText(Installed("LICENSE")));
        Assert.Equal("old README.md", File.ReadAllText(Installed("README.md")));
        Assert.Equal("old StellaTide.exe", File.ReadAllText(files.Target));
    }

    [Fact]
    public async Task ShortLivedHookDoesNotPreventReplacement()
    {
        var files = Prepare(out var hashes);
        using var hook = File.OpenRead(files.Target);
        var applying = Task.Run(() => files.Apply(hashes, _ => true));
        await Task.Delay(150);
        hook.Dispose();
        Assert.True(await applying);
        Assert.Equal("new StellaTide.exe", File.ReadAllText(files.Target));
    }

    [Fact]
    public void UnexpectedBackupIsNotOverwritten()
    {
        var files = Prepare(out var hashes);
        var extra = Path.Combine(files.Backup, "LICENSE");
        File.WriteAllText(extra, "unrelated");
        Assert.Throws<IOException>(() => files.VerifyPrepared(hashes));
        Assert.Equal("unrelated", File.ReadAllText(extra));
        Assert.Equal("old LICENSE", File.ReadAllText(Installed("LICENSE")));
    }

    [Theory]
    [InlineData("StellaTide.exe")]
    [InlineData("README.md")]
    [InlineData("LICENSE")]
    public void HandoffRechecksStagedContentsAfterTheRunningApplicationExits(string name)
    {
        var files = Prepare(out var hashes);
        files.VerifyPrepared(hashes);
        File.WriteAllText(Path.Combine(files.Incoming, name), "tampered");
        Assert.False(files.Apply(hashes, _ => throw new Xunit.Sdk.XunitException("Unexpected startup.")));
        Assert.Equal("old " + name, File.ReadAllText(Installed(name)));
        Assert.False(Directory.Exists(files.Incoming));
    }

    [Fact]
    public void AbortedPreparationKeepsUnrelatedContents()
    {
        var files = Prepare(out _);
        var other = Path.Combine(files.Incoming, "unrelated");
        File.WriteAllText(other, "untouched");
        files.DiscardPreparedFiles();
        Assert.Equal("untouched", File.ReadAllText(other));
        Assert.Equal("old StellaTide.exe", File.ReadAllText(files.Target));
        Assert.False(File.Exists(files.Helper));
    }

    private UpdateRelease Package(string first = "LICENSE", int attributes = 0, bool extra = false)
    {
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Create))
        {
            var license = zip.CreateEntry(first);
            license.ExternalAttributes = attributes;
            using (var stream = license.Open())
            {
                stream.Write("license"u8);
            }
            using (var stream = zip.CreateEntry("README.md").Open())
            {
                stream.Write("readme"u8);
            }
            using (var stream = zip.CreateEntry("StellaTide.exe").Open())
            {
                stream.Write("invalid image"u8);
            }
            if (extra)
            {
                zip.CreateEntry("extra");
            }
        }
        using var input = File.OpenRead(Archive);
        return new UpdateRelease(new Version(1, 2, 0), "", input.Length,
            Convert.ToHexStringLower(SHA256.HashData(input)), new Uri("https://example.invalid/update.zip"));
    }

    private WindowsUpdateFiles Prepare(out byte[] hashes, bool withReadme = true)
    {
        foreach (var name in WindowsUpdateFiles.Names)
        {
            if (withReadme || name != "README.md")
            {
                File.WriteAllText(Installed(name), "old " + name);
            }
        }
        File.WriteAllText(Installed("settings.json"), "unchanged");
        var files = WindowsUpdateFiles.Create(Installed("StellaTide.exe"));
        using var helper = files.CopyHelper();
        using var digests = new MemoryStream();
        foreach (var name in WindowsUpdateFiles.Names)
        {
            var path = Path.Combine(files.Incoming, name);
            File.WriteAllText(path, "new " + name);
            digests.Write(SHA256.HashData(File.ReadAllBytes(path)));
        }
        hashes = digests.ToArray();
        return files;
    }

    public void Dispose() => _folder.Delete(recursive: true);
}
