using System.Text.Json;
using System.Text.Json.Nodes;
using StellaTide.Application.Updates;
using StellaTide.Infrastructure.Updates;

namespace StellaTide.Core.Tests;

public sealed class GitHubReleaseMetadataTests
{
    private const string Windows = "StellaTide-win-x64.zip";
    private const string Mac = "StellaTide-Mac-2.1.0-arm64.zip";
    private const string Downloads = "https://github.com/XingHaiHuShen/StellaTide/releases/download";
    private static readonly Version Current = new(2, 1, 0);

    [Theory]
    [InlineData("v2.1.0", Windows, Mac)]
    [InlineData("mac-v2.1.0", Mac, Windows)]
    public void RequiresExactlyOneMatchingPackage(string tag, string name, string other)
    {
        var url = $"{Downloads}/{tag}/{name}";
        var assets = new JsonArray();
        var release = new JsonObject { ["body"] = "## 更新内容\n- 更新\n## What’s new\n- Update", ["assets"] = assets };
        UpdateRelease Parse() => GitHubReleaseMetadata.ParsePackage(JsonSerializer.SerializeToElement(release),
            Current, name, url);

        Assert.Throws<InvalidDataException>(Parse);
        assets.Add(Asset(other, $"{Downloads}/{tag}/{other}"));
        Assert.Throws<InvalidDataException>(Parse);
        assets.Add(Asset(name, url));
        var expected = new UpdateRelease(Current, "• Update", UpdatePackageDownloader.MaximumPackageBytes,
            new string('a', 64), new Uri(url)) { ChineseNotes = "• 更新" };
        Assert.Equal(expected, Parse());
        assets.Add(Asset(name, url));
        Assert.Throws<InvalidDataException>(Parse);
    }

    [Theory]
    [InlineData("state", "\"new\"")]
    [InlineData("size", "1.5")]
    [InlineData("size", "268435457")]
    [InlineData("digest", "\"sha256:bad\"")]
    [InlineData("browser_download_url", "\"https://example.invalid/package.zip\"")]
    public void DamagedMetadataFailsForBothPlatforms(string field, string value)
    {
        foreach (var (tag, name) in new[] { ("v2.1.0", Windows), ("mac-v2.1.0", Mac) })
        {
            var url = $"{Downloads}/{tag}/{name}";
            var asset = Asset(name, url);
            asset[field] = JsonNode.Parse(value);
            var release = JsonSerializer.SerializeToElement(new { assets = new[] { asset } });
            Assert.Throws<InvalidDataException>(() => GitHubReleaseMetadata.ParsePackage(release, Current, name, url));
        }
    }

    private static JsonObject Asset(string name, string url) => new()
    {
        ["name"] = name,
        ["state"] = "uploaded",
        ["size"] = UpdatePackageDownloader.MaximumPackageBytes,
        ["digest"] = "sha256:" + new string('A', 64),
        ["browser_download_url"] = url
    };
}
