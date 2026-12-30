using System.Text.Json;
using StellaTide.Application.Updates;

namespace StellaTide.Infrastructure.Updates;

internal static class GitHubReleaseMetadata
{
    internal static string? Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // Each host selects its release and constructs both expected values from its own channel.
    internal static UpdateRelease ParsePackage(JsonElement release, Version version, string expectedName, string expectedUrl)
    {
        if (release.ValueKind != JsonValueKind.Object ||
            !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Invalid GitHub release assets.");

        UpdateRelease? result = null;
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object || Text(asset, "name") != expectedName) continue;
            if (result is not null || Text(asset, "state") != "uploaded" ||
                Text(asset, "browser_download_url") != expectedUrl ||
                !asset.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number ||
                !size.TryGetInt64(out var length) || length is <= 0 or > UpdatePackageDownloader.MaximumPackageBytes ||
                Text(asset, "digest") is not { Length: 71 } digest ||
                !digest.StartsWith("sha256:", StringComparison.Ordinal) || !digest[7..].All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Invalid GitHub package metadata.");

            var notes = GitHubReleaseNotes.Parse(Text(release, "body") ?? string.Empty);
            result = new UpdateRelease(version, notes.English, length, digest[7..].ToLowerInvariant(), new Uri(expectedUrl))
            {
                ChineseNotes = notes.Chinese
            };
        }
        return result ?? throw new InvalidDataException("Missing GitHub release package.");
    }

    // UpdatePackageDownloader checks HTTPS, port, user info and fragment before this predicate.
    internal static bool IsAssetRedirect(Uri uri) =>
        uri.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com" &&
        uri.AbsolutePath.StartsWith("/github-production-release-asset/", StringComparison.Ordinal);
}
