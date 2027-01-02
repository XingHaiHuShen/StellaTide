using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StellaTide.Application;
using StellaTide.Infrastructure.Preview;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Tests;

// The mock vaults share the test host's thread pool with the client. Keep other
// test collections from starving their replies during the 500 ms hover deadline.
[CollectionDefinition("Bridge titles", DisableParallelization = true)]
public sealed class BridgeTitleCollectionDefinition;

[Collection("Bridge titles")]
public sealed class BridgeSessionMetadataReaderTests : IDisposable
{
    private const string Claudian = "11111111-1111-4111-8111-111111111111";
    private const string Desktop = "22222222-2222-4222-8222-222222222222";
    private const string Unrequested = "33333333-3333-4333-8333-333333333333";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("StellaTide.Tests.Titles.");
    private readonly Metadata _codex = new();
    private readonly BridgeSessionMetadataReader _reader;

    public BridgeSessionMetadataReaderTests() => _reader = new(_codex, _directory.FullName);

    [Fact]
    public async Task SideChatUsesItsOwnKeyAndNeverReadsCodexOrAnEarlierParentLabel()
    {
        var vault = CreateVault();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var preview = new PreviewSessionActivity();
        await using var runtime = new WindowsSessionActivityPlugin.Runtime(new(preview), preview, _reader);
        var reader = Assert.IsAssignableFrom<ICodexSessionMetadataReader>(runtime.Titles);
        _codex.Items[Claudian] = new("Ordinary title", "Claudian");
        foreach (var title in new string?[] { "Parent tab", "Renamed tab", null })
        {
            await using var pipe = Listen(vault);
            var reply = ReplyAsync(pipe, title, timeout.Token);
            var result = await reader.ReadSideChatsAsync([Claudian, Claudian], timeout.Token);
            await reply;
            Assert.Single(result);
            Assert.Equal(new CodexSessionMetadata(title, "Claudian"), result[Claudian]);
        }
        var offline = await reader.ReadSideChatsAsync([Claudian], timeout.Token);
        Assert.Equal(new CodexSessionMetadata(null, "Claudian"), offline[Claudian]);
        Assert.Equal(0, _codex.Reads);
    }

    [Fact]
    public async Task EachHoverLooksUpOnlyTheRequestedClaudianThreadAndReflectsRenames()
    {
        var vault = CreateVault();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string? lastNonce = null;
        foreach (var title in new[] { "原始名称", "更改后的名称" })
        {
            await using var pipe = Listen(vault);
            var reply = ReplyAsync(pipe, title, timeout.Token);
            var result = await _reader.ReadAsync([Claudian, Desktop], timeout.Token);
            var nonce = await reply;
            Assert.NotEqual(lastNonce, nonce);
            lastNonce = nonce;
            Assert.Equal(new CodexSessionMetadata(title, "Claudian"), result[Claudian]);
            Assert.Equal(_codex.Items[Desktop], result[Desktop]);
            Assert.Equal(_codex.Items[Unrequested], result[Unrequested]);
            Assert.Null(_codex.Items[Claudian].Title);
        }
    }

    [Theory]
    [InlineData("同名", "同名")]
    [InlineData("另一个名称", "Codex name")]
    [InlineData(null, "Codex name")]
    [InlineData("多行\n名称", "Codex name")]
    public async Task DisagreeingOrInvalidVaultAnswersPreserveTheCodexName(string? otherTitle, string expected)
    {
        _codex.Items[Claudian] = new("Codex name", "Claudian");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var first = Listen(CreateVault());
        await using var second = Listen(CreateVault());
        var a = ReplyAsync(first, "同名", timeout.Token);
        var b = ReplyAsync(second, otherTitle, timeout.Token);
        var result = await _reader.ReadAsync([Claudian], timeout.Token);
        await Task.WhenAll(a, b);
        Assert.Equal(new CodexSessionMetadata(expected, "Claudian"), result[Claudian]);
    }

    [Fact]
    public async Task AbsentOrClosedVaultLeavesTheOriginalMetadataAvailable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var absent = await _reader.ReadAsync([Claudian, Desktop], timeout.Token);
        Assert.Equal(_codex.Items[Claudian], absent[Claudian]);
        CreateVault();
        var closed = await _reader.ReadAsync([Claudian, Desktop], timeout.Token);
        Assert.Equal(_codex.Items[Claudian], closed[Claudian]);
        Assert.Equal(_codex.Items[Desktop], closed[Desktop]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AStalledVaultFallsBackUnlessTheCallerCancelledTheHover(bool cancel, bool sideChat)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var caller = new CancellationTokenSource();
        await using var pipe = Listen(CreateVault());
        var request = ReceiveAsync(pipe, timeout.Token);
        var hover = sideChat ? _reader.ReadSideChatsAsync([Claudian], caller.Token)
            : _reader.ReadAsync([Claudian, Desktop], caller.Token);
        await request;
        if (cancel)
        {
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hover.WaitAsync(TimeSpan.FromSeconds(2)));
            return;
        }
        var result = await hover.WaitAsync(timeout.Token);
        Assert.Equal(_codex.Items[Claudian], result[Claudian]);
        if (sideChat) Assert.Single(result);
        else Assert.Equal(_codex.Items[Desktop], result[Desktop]);
    }

    private string CreateVault()
    {
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        File.WriteAllText(Path.Combine(_directory.FullName, id + ".json"),
            """{"version":1,"updatedAt":1,"receipts":[],"waits":[]}""");
        return id;
    }

    private static NamedPipeServerStream Listen(string id) =>
        new("StellaTide.Titles.v1." + id, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static string Key(string nonce, string id) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nonce + "\n" + id)));

    private static async Task<string> ReceiveAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        await pipe.WaitForConnectionAsync(token);
        var prefix = new byte[sizeof(int)];
        await pipe.ReadExactlyAsync(prefix, token);
        var size = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        Assert.InRange(size, 1, 8192);
        var payload = new byte[size];
        await pipe.ReadExactlyAsync(payload, token);
        using var frame = JsonDocument.Parse(payload);
        var root = frame.RootElement;
        var nonce = Assert.IsType<string>(root.GetProperty("nonce").GetString());
        Assert.Equal(32, nonce.Length);
        Assert.True(nonce.All(char.IsAsciiHexDigitLower));
        Assert.Equal(Key(nonce, Claudian), Assert.Single(root.GetProperty("keys").EnumerateArray()).GetString());
        foreach (var id in new[] { Claudian, Desktop, Unrequested })
        {
            Assert.DoesNotContain(id, root.GetRawText(), StringComparison.Ordinal);
        }
        return nonce;
    }

    private static async Task<string> ReplyAsync(NamedPipeServerStream pipe, string? title, CancellationToken token)
    {
        var nonce = await ReceiveAsync(pipe, token);
        string?[][] rows =
        [
            [Key(nonce, Claudian), title],
            [Key(nonce, Desktop), "unrelated"],
            [Key(nonce, Unrequested), "unrelated"]
        ];
        var bytes = JsonSerializer.SerializeToUtf8Bytes(rows);
        var prefix = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, bytes.Length);
        await pipe.WriteAsync(prefix, token);
        await pipe.WriteAsync(bytes, token);
        return nonce;
    }

    private sealed class Metadata : ICodexSessionMetadataReader
    {
        public int Reads { get; private set; }

        public Dictionary<string, CodexSessionMetadata> Items { get; } = new(StringComparer.Ordinal)
        {
            [Claudian] = new(null, "Claudian"),
            [Desktop] = new("Desktop name", "Codex Desktop"),
            [Unrequested] = new("Other name", "Claudian")
        };

        public Task<IReadOnlyDictionary<string, CodexSessionMetadata>> ReadAsync(
            IReadOnlyList<string> sessionIds, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult<IReadOnlyDictionary<string, CodexSessionMetadata>>(Items);
        }
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
