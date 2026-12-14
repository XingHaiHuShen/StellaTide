using System.Text;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Tests;

public sealed class UpdateTokenStoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("StellaTide.Tests.UpdateToken.");
    private string TokenPath => Path.Combine(_root.FullName, "settings", "update-token.bin");
    private static string NewToken() => Guid.NewGuid().ToString("N");

    [Fact]
    public void SaveAndReopenUsesEncryptedStorageAndAnonymousModeKeepsTheCiphertext()
    {
        var store = new UpdateTokenStore(TokenPath);
        Assert.False(store.HasToken);
        Assert.False(store.UsePersonal);
        Assert.Null(store.ReadToken());
        Assert.False(store.TrySelect(true));
        Assert.True(store.TrySelect(false));
        Assert.False(File.Exists(TokenPath));

        var token = NewToken();
        Assert.True(store.TrySave(token));
        var record = File.ReadAllBytes(TokenPath);
        Assert.DoesNotContain(token, Encoding.ASCII.GetString(record), StringComparison.Ordinal);
        var reopened = new UpdateTokenStore(TokenPath);
        Assert.True(reopened.HasToken);
        Assert.True(reopened.UsePersonal);
        Assert.Equal(token, reopened.ReadToken());

        Assert.True(reopened.TrySelect(false));
        var anonymous = new UpdateTokenStore(TokenPath);
        Assert.True(anonymous.HasToken);
        Assert.False(anonymous.UsePersonal);
        Assert.Null(anonymous.ReadToken());
        Assert.Equal(record[1..], File.ReadAllBytes(TokenPath)[1..]);
        Assert.True(anonymous.TrySelect(true));
        Assert.Equal(token, new UpdateTokenStore(TokenPath).ReadToken());
        Assert.Equal(record, File.ReadAllBytes(TokenPath));

        Assert.True(store.TrySelect(false));
        var replacement = NewToken();
        Assert.True(store.TrySave(replacement));
        Assert.True(new UpdateTokenStore(TokenPath).UsePersonal);
        Assert.Equal(replacement, new UpdateTokenStore(TokenPath).ReadToken());
        Assert.True(store.TryRemove());
        Assert.False(File.Exists(TokenPath));
        Assert.False(new UpdateTokenStore(TokenPath).UsePersonal);
        Assert.True(store.TryRemove());
    }

    [Fact]
    public void CorruptCiphertextCanStillBeDisabledReplacedOrRemoved()
    {
        var store = new UpdateTokenStore(TokenPath);
        Assert.True(store.TrySave(NewToken()));
        var record = File.ReadAllBytes(TokenPath);
        record[^1] ^= 1;
        File.WriteAllBytes(TokenPath, record);
        Assert.True(store.HasToken);
        Assert.True(store.UsePersonal);
        Assert.Null(store.ReadToken());
        Assert.True(store.TrySelect(false));
        Assert.False(store.UsePersonal);
        Assert.Equal(record[1..], File.ReadAllBytes(TokenPath)[1..]);
        Assert.True(store.TrySelect(true));
        Assert.Null(store.ReadToken());
        var replacement = NewToken();
        Assert.True(store.TrySave(replacement));
        Assert.Equal(replacement, store.ReadToken());

        foreach (var invalid in new byte[][] { [], [1], [255, 2], new byte[64 * 1024] })
        {
            File.WriteAllBytes(TokenPath, invalid);
            Assert.True(store.HasToken);
            Assert.Null(store.ReadToken());
            Assert.True(store.TryRemove());
            Assert.False(store.HasToken);
        }
    }

    [Fact]
    public void FailedReplacementOrRemovalLeavesExistingSettingsAndNoTemporaryFiles()
    {
        var store = new UpdateTokenStore(TokenPath);
        var original = NewToken();
        Assert.True(store.TrySave(original));
        var record = File.ReadAllBytes(TokenPath);
        Assert.False(store.TrySave(string.Empty));
        Assert.False(store.TrySave(NewToken() + "\r\n"));
        Assert.False(store.TrySave(new string('a', 4097)));
        using (File.Open(TokenPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True(store.HasToken);
            Assert.True(store.UsePersonal);
            Assert.Null(store.ReadToken());
            Assert.False(store.TrySelect(false));
            Assert.False(store.TrySave(NewToken()));
            Assert.False(store.TryRemove());
        }
        Assert.Equal(original, store.ReadToken());
        Assert.Equal(record, File.ReadAllBytes(TokenPath));
        Assert.Equal(TokenPath, Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(TokenPath)!)));
    }

    [Fact]
    public void NoAccessThroughFileOrDirectoryLinks()
    {
        var original = NewToken();
        Assert.True(new UpdateTokenStore(TokenPath).TrySave(original));
        var link = Path.Combine(_root.FullName, "file-link");
        var directory = Path.Combine(_root.FullName, "directory-link");
        try
        {
            File.CreateSymbolicLink(link, TokenPath);
            Directory.CreateSymbolicLink(directory, Path.GetDirectoryName(TokenPath)!);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || (ex.HResult & 0xffff) == 1314)
        {
            // Windows may require Developer Mode to create symbolic links.
            return;
        }

        foreach (var path in new[] { link, Path.Combine(directory, Path.GetFileName(TokenPath)) })
        {
            var store = new UpdateTokenStore(path);
            Assert.False(store.HasToken);
            Assert.Null(store.ReadToken());
            Assert.False(store.TrySave(NewToken()));
            Assert.False(store.TrySelect(false));
            Assert.False(store.TryRemove());
        }
        Assert.NotNull(new FileInfo(link).LinkTarget);
        Assert.Equal(original, new UpdateTokenStore(TokenPath).ReadToken());
    }

    public void Dispose() => _root.Delete(recursive: true);
}
