using System.Net;
using System.Security.Cryptography;
using System.Text;
using IdmFake.Core;
using Xunit;

namespace IdmFake.Core.Tests;

public class UpdaterTests
{
    private static string ReleaseJson(string tag, string assetName, long size, string? sha, bool prerelease = false) => $$"""
        {
          "tag_name": "{{tag}}",
          "prerelease": {{(prerelease ? "true" : "false")}},
          "draft": false,
          "html_url": "https://example.test/releases/{{tag}}",
          "assets": [
            { "name": "CoandaGet-extension-0.9.0.zip", "size": 10, "digest": null, "browser_download_url": "https://example.test/ext.zip" },
            { "name": "{{assetName}}", "size": {{size}}, "digest": {{(sha == null ? "null" : $"\"sha256:{sha}\"")}}, "browser_download_url": "https://example.test/app.exe" }
          ]
        }
        """;

    [Theory]
    [InlineData("v0.2.0", 0, 2, 0)]
    [InlineData("0.10.3", 0, 10, 3)]
    [InlineData("v1.2.3-beta", 1, 2, 3)]
    [InlineData("0.2.0+abc123", 0, 2, 0)]
    [InlineData("0.2", 0, 2, 0)]
    public void Parses_versions_from_tags_and_file_versions(string text, int major, int minor, int patch)
    {
        Assert.Equal(new Version(major, minor, patch), Updater.ParseVersion(text));
    }

    [Theory]
    [InlineData("0.2.0", "0.1.0", true)]
    [InlineData("0.10.0", "0.9.0", true)] // so theo số, không theo chuỗi
    [InlineData("0.1.0", "0.1.0", false)]
    [InlineData("0.1.0", "0.2.0", false)]
    public void Newer_only_when_version_is_higher(string candidate, string current, bool expected)
    {
        Assert.Equal(expected, Updater.IsNewer(Updater.ParseVersion(candidate)!, Updater.ParseVersion(current)!));
    }

    [Fact]
    public void Picks_the_exe_asset_matching_the_tag()
    {
        var info = Updater.ParseRelease(ReleaseJson("v0.9.0", "CoandaGet-0.9.0-win-x64.exe", 1234, "ABCDEF"));
        Assert.NotNull(info);
        Assert.Equal(new Version(0, 9, 0), info!.Version);
        Assert.Equal("CoandaGet-0.9.0-win-x64.exe", info.Asset.Name);
        Assert.Equal(1234, info.Asset.Size);
        Assert.Equal("abcdef", info.Asset.Sha256);
    }

    [Theory]
    [InlineData("v0.9.0", "CoandaGet-0.8.0-win-x64.exe", false)] // tệp sót từ bản cũ
    [InlineData("v0.9.0", "CoandaGet-0.9.0-win-arm64.exe", false)]
    [InlineData("v0.9.0", "CoandaGet-0.9.0-win-x64.exe", true)] // bản thử nghiệm
    public void Ignores_releases_without_a_usable_installer(string tag, string asset, bool prerelease)
    {
        Assert.Null(Updater.ParseRelease(ReleaseJson(tag, asset, 1, null, prerelease)));
    }

    [Fact]
    public async Task Check_returns_update_only_when_newer()
    {
        var json = ReleaseJson("v0.2.0", "CoandaGet-0.2.0-win-x64.exe", 5, null);
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) }));

        Assert.NotNull(await Updater.CheckAsync(http, "https://example.test/latest", new Version(0, 1, 0), CancellationToken.None));
        Assert.Null(await Updater.CheckAsync(http, "https://example.test/latest", new Version(0, 2, 0), CancellationToken.None));
    }

    [Fact]
    public async Task Check_treats_missing_release_as_no_update_and_sends_user_agent()
    {
        HttpRequestMessage? seen = null;
        using var http = new HttpClient(new StubHandler(r => { seen = r; return new HttpResponseMessage(HttpStatusCode.NotFound); }));

        Assert.Null(await Updater.CheckAsync(http, "https://example.test/latest", new Version(0, 1, 0), CancellationToken.None));
        Assert.Contains("CoandaGet", seen!.Headers.UserAgent.ToString());
    }

    [Fact]
    public async Task Stage_keeps_file_only_when_size_and_hash_match()
    {
        using var dir = new TempDir();
        string exe = Path.Combine(dir.Path, "CoandaGet.exe");
        byte[] payload = Encoding.UTF8.GetBytes("ban moi");
        string sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) }));

        string staged = await Updater.StageAsync(http, new UpdateAsset("a", "https://example.test/a.exe", payload.Length, sha), exe, CancellationToken.None);
        Assert.Equal(payload, File.ReadAllBytes(staged));

        File.Delete(staged);
        var wrongHash = new UpdateAsset("a", "https://example.test/a.exe", payload.Length, new string('0', 64));
        await Assert.ThrowsAsync<InvalidDataException>(() => Updater.StageAsync(http, wrongHash, exe, CancellationToken.None));
        var wrongSize = new UpdateAsset("a", "https://example.test/a.exe", payload.Length + 1, null);
        await Assert.ThrowsAsync<InvalidDataException>(() => Updater.StageAsync(http, wrongSize, exe, CancellationToken.None));
        // Tệp sai không bao giờ được đặt sẵn, kể cả tệp tạm.
        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public void Apply_swaps_exe_and_keeps_old_copy_for_cleanup()
    {
        using var dir = new TempDir();
        string exe = Path.Combine(dir.Path, "CoandaGet.exe");
        File.WriteAllText(exe, "ban cu");
        // Dùng chính dll test làm "bản mới": nó có thuộc tính phiên bản 1.0.0 để đọc.
        File.Copy(typeof(UpdaterTests).Assembly.Location, Updater.StagedPath(exe));

        Assert.True(Updater.ApplyStaged(exe, new Version(0, 1, 0)));
        Assert.Equal("ban cu", File.ReadAllText(Updater.OldPath(exe)));
        Assert.False(File.Exists(Updater.StagedPath(exe)));
        Assert.Equal(File.ReadAllBytes(typeof(UpdaterTests).Assembly.Location), File.ReadAllBytes(exe));

        Updater.CleanupOld(exe);
        Assert.False(File.Exists(Updater.OldPath(exe)));
    }

    [Fact]
    public void Apply_discards_staged_file_that_is_not_newer()
    {
        using var dir = new TempDir();
        string exe = Path.Combine(dir.Path, "CoandaGet.exe");
        File.WriteAllText(exe, "ban dang chay");
        File.Copy(typeof(UpdaterTests).Assembly.Location, Updater.StagedPath(exe)); // 1.0.0

        Assert.False(Updater.ApplyStaged(exe, new Version(1, 0, 0)));
        Assert.Equal("ban dang chay", File.ReadAllText(exe));
        Assert.False(File.Exists(Updater.StagedPath(exe)));
    }

    [Fact]
    public void Self_update_only_for_single_file_release_exe()
    {
        using var dir = new TempDir();
        string exe = Path.Combine(dir.Path, "CoandaGet.exe");
        Assert.True(Updater.CanSelfUpdate(exe));
        File.WriteAllText(Path.Combine(dir.Path, "CoandaGet.dll"), "");
        Assert.False(Updater.CanSelfUpdate(exe));
        Assert.False(Updater.CanSelfUpdate(Path.Combine(dir.Path, "dotnet.exe")));
        Assert.False(Updater.CanSelfUpdate(null));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }
}
