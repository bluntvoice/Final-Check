using System.Text.Json;
using FinalCheck.Core.Abstractions;

namespace FinalCheck.Core;

public sealed record GitHubRelease(ReleaseVersion Version, UpdateChannel Channel, string Notes, Uri Page)
{
    public const string Repository = "https://github.com/bluntvoice/Final-Check";
    private const string TagPrefix = Repository + "/releases/tag/";

    public static bool IsTrustedLink(Uri link)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (!link.IsAbsoluteUri) return false;
        var raw = link.OriginalString;
        return raw == Repository || (raw.StartsWith(TagPrefix, StringComparison.Ordinal)
            && ReleaseVersion.TryParse(WithoutPrefix(raw[TagPrefix.Length..]), out _));
    }

    public static GitHubRelease? SelectLatest(JsonElement releases, bool includePrerelease)
    {
        if (releases.ValueKind != JsonValueKind.Array) throw new JsonException();
        GitHubRelease? latest = null;
        var invalid = false;
        foreach (var item in releases.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) { invalid = true; continue; }
            if (item.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
            if (draft.ValueKind != JsonValueKind.False ||
                !item.TryGetProperty("prerelease", out var flag) ||
                flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                ReadString(item, "tag_name") is not { } tag ||
                !ReleaseVersion.TryParse(WithoutPrefix(tag), out var version) ||
                ReadString(item, "html_url") != TagPrefix + tag ||
                !Uri.TryCreate(TagPrefix + tag, UriKind.Absolute, out var page))
            {
                invalid = true;
                continue;
            }

            var preview = flag.GetBoolean() || version.IsPrerelease;
            if (preview && !includePrerelease) continue;
            if (latest is null || version.ComparePrecedence(latest.Version) > 0)
                latest = new(version, preview ? UpdateChannel.Prerelease : UpdateChannel.Stable,
                    ReadString(item, "body") ?? "", page);
        }
        if (latest is null && invalid) throw new JsonException();
        return latest;
    }

    private static string WithoutPrefix(string tag) => tag.StartsWith('v') ? tag[1..] : tag;

    private static string? ReadString(JsonElement item, string key) =>
        item.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
}
