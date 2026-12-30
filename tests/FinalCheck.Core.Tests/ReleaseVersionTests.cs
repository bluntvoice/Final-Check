using System.Text.Json;
using FinalCheck.Core.Abstractions;

namespace FinalCheck.Core.Tests;

public sealed class ReleaseVersionTests
{
    [Theory]
    [InlineData("0.1.0", "0.1.0-alpha.0")]
    [InlineData("0.1.0", "0.1.0-dev.17.1")]
    [InlineData("0.1.0", "0.1.0-beta.1")]
    [InlineData("0.1.0-dev.17.1", "0.1.0-beta.1")]
    [InlineData("0.1.0-beta.10", "0.1.0-beta.9")]
    [InlineData("1.0.0-a.1", "1.0.0-a")]
    [InlineData("1.0.0-a", "1.0.0-Z")]
    [InlineData("1.0.0-a", "1.0.0-123456789012345678901")]
    [InlineData("1.0.0-100000000000000000000", "1.0.0-99999999999999999999")]
    [InlineData("1.10.0-alpha", "1.9.99")]
    [InlineData("2.0.0-0", "1.99.99")]
    public void PrecedenceMatchesVersionScript(string newer, string older)
    {
        Assert.True(ReleaseVersion.TryParse(newer, out var next));
        Assert.True(ReleaseVersion.TryParse(older, out var previous));
        Assert.True(next.ComparePrecedence(previous) > 0);
        Assert.True(previous.ComparePrecedence(next) < 0);
    }

    [Fact]
    public void IgnoresBuildMetadata()
    {
        Assert.True(ReleaseVersion.TryParse("1.2.3-beta.4+build.01", out var left));
        Assert.True(ReleaseVersion.TryParse("1.2.3-beta.4", out var right));
        Assert.Equal(0, left.ComparePrecedence(right));
    }

    [Theory]
    [InlineData("1.02.0")]
    [InlineData("1.2")]
    [InlineData("1.2.3-00")]
    [InlineData("1.2.3-a..1")]
    [InlineData("1.2.3+")]
    [InlineData("1.2.3\n")]
    [InlineData("1.2.3-中文")]
    public void RejectsMalformedSemVer(string value) => Assert.False(ReleaseVersion.TryParse(value, out _));

    [Theory]
    [InlineData(false, "0.2.10", UpdateChannel.Stable)]
    [InlineData(true, "0.3.0-beta.2", UpdateChannel.Prerelease)]
    public void PicksHighestEligibleReleaseWithoutChangingNotes(bool preview, string expected, UpdateChannel channel)
    {
        const string notes = "第一段\r\n\r\n- 第二段\n  第三行\n";
        static object Entry(string version, bool draft = false, bool prerelease = false) =>
            new { tag_name = "v" + version, draft, prerelease, body = notes, html_url = GitHubRelease.Repository + "/releases/tag/v" + version };
        var releases = JsonSerializer.SerializeToElement(new[]
        {
            Entry("2.0.0", draft: true), Entry("0.2.9"), Entry("0.3.0-beta.2", prerelease: true),
            Entry("0.2.10"), Entry("0.3.0-alpha"), Entry("0.2.11", prerelease: true), Entry("0.1.0")
        });
        var release = GitHubRelease.SelectLatest(releases, preview);
        Assert.NotNull(release);
        Assert.Equal(expected, release.Version.Value);
        Assert.Equal(channel, release.Channel);
        Assert.Equal(notes, release.Notes);
        Assert.True(GitHubRelease.IsTrustedLink(release.Page));
    }

    [Theory]
    [InlineData("http://github.com/bluntvoice/Final-Check/releases/tag/v1.0.0")]
    [InlineData("https://github.com.evil.test/bluntvoice/Final-Check/releases/tag/v1.0.0")]
    [InlineData("https://github.com@evil.test/bluntvoice/Final-Check/releases/tag/v1.0.0")]
    [InlineData("https://github.com/bluntvoice/Final-Check-evil/releases/tag/v1.0.0")]
    [InlineData("https://github.com/bluntvoice/Final-Check/releases/tag/v1.0.0?next=https://evil.test")]
    [InlineData("https://github.com/bluntvoice/Final-Check/releases/tag/v1.0.0/../../evil")]
    [InlineData("file:///C:/example")]
    public void RejectsUntrustedPageInFeedAndShell(string url)
    {
        Assert.False(GitHubRelease.IsTrustedLink(new Uri(url)));
        var json = JsonSerializer.SerializeToElement(new[] { new { draft = false, prerelease = false, html_url = url, tag_name = "v1.0.0" } });
        Assert.Throws<JsonException>(() => GitHubRelease.SelectLatest(json, true));
    }

    [Fact]
    public void NeverMixesTagAndPageFromDifferentReleases()
    {
        var json = JsonSerializer.SerializeToElement(new[]
        {
            new { draft = false, prerelease = false, html_url = GitHubRelease.Repository + "/releases/tag/v2.0.0", tag_name = "v3.0.0" }
        });
        Assert.Throws<JsonException>(() => GitHubRelease.SelectLatest(json, false));
    }
}
