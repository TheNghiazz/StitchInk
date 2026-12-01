using StitchInk.V2.App.Services;
using Xunit;

namespace StitchInk.V2.Tests;

public sealed class AutoUpdateServiceTests
{
    [Theory]
    [InlineData("v2.0.1", "2.0.0.0", true)]
    [InlineData("v2.1.0", "2.0.9.0", true)]
    [InlineData("2.0.0", "2.0.0.0", false)]
    [InlineData("v1.9.9", "2.0.0.0", false)]
    [InlineData("v3.0.0-beta.1", "2.9.9.0", true)]
    public void VersionComparison_HandlesTagsAndFourPartVersions(string tag, string currentRaw, bool expectedNewer)
    {
        Assert.True(AutoUpdateService.TryParseTagVersion(tag, out var remote));
        var current = Version.Parse(currentRaw);
        Assert.Equal(expectedNewer, AutoUpdateService.IsNewerVersion(remote, current));
    }

    [Fact]
    public void ParseLatestReleaseJson_ExtractsZipAndSha256Asset()
    {
        const string sampleJson = """
        {
          "tag_name": "v2.1.0",
          "draft": false,
          "prerelease": false,
          "body": "Cải tiến tốc độ viết và cập nhật UI mới.",
          "html_url": "https://github.com/TheNghiazz/StitchInk/releases/tag/v2.1.0",
          "assets": [
            {
              "name": "SHA256SUMS.txt",
              "browser_download_url": "https://github.com/TheNghiazz/StitchInk/releases/download/v2.1.0/SHA256SUMS.txt"
            },
            {
              "name": "StitchInkV2-win-x64.zip",
              "browser_download_url": "https://github.com/TheNghiazz/StitchInk/releases/download/v2.1.0/StitchInkV2-win-x64.zip"
            }
          ]
        }
        """;

        var parsed = AutoUpdateService.ParseLatestReleaseJson(sampleJson);
        Assert.NotNull(parsed);
        Assert.Equal("v2.1.0", parsed!.TagName);
        Assert.Equal(new Version(2, 1, 0), parsed.ParsedVersion);
        Assert.Equal("StitchInkV2-win-x64.zip", parsed.AssetName);
        Assert.EndsWith("StitchInkV2-win-x64.zip", parsed.DownloadUrl);
        Assert.EndsWith("SHA256SUMS.txt", parsed.Sha256AssetUrl);
    }

    [Fact]
    public void ParseLatestReleaseJson_IgnoresDraftsAndPrereleases()
    {
        const string draftJson = """
        {
          "tag_name": "v2.2.0",
          "draft": true,
          "prerelease": false,
          "assets": [
            { "name": "StitchInkV2-win-x64.zip", "browser_download_url": "https://example.com/a.zip" }
          ]
        }
        """;
        Assert.Null(AutoUpdateService.ParseLatestReleaseJson(draftJson));
    }

    [Fact]
    public void VerifySha256SumsText_ValidatesMatchingAndRejectsMismatchedHash()
    {
        string expected = "A1B2C3D4E5F60718293A4B5C6D7E8F90123456789ABCDEF0123456789ABCDEF0";
        string sums = $"{expected.ToLowerInvariant()}  StitchInkV2-win-x64.zip\n";

        Assert.True(AutoUpdateService.VerifySha256SumsText(sums, "StitchInkV2-win-x64.zip", expected));
        Assert.False(AutoUpdateService.VerifySha256SumsText(sums, "StitchInkV2-win-x64.zip", "0000000000000000000000000000000000000000000000000000000000000000"));
        Assert.False(AutoUpdateService.VerifySha256SumsText(sums, "OtherFile.zip", expected));
    }
}
