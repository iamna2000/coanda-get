using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IdmFake.Core;

public sealed record UpdateAsset(string Name, string DownloadUrl, long Size, string? Sha256);

public sealed record UpdateInfo(Version Version, string Tag, string PageUrl, UpdateAsset Asset);

/// <summary>
/// Tự cập nhật từ GitHub Releases: tìm bản mới, tải và kiểm tra, đặt sẵn cạnh exe,
/// rồi thay exe khi app thoát. Exe đang chạy không xóa được nhưng đổi tên được, nên thay
/// bằng cách đổi tên exe cũ thành .old rồi đưa bản mới vào đúng tên.
/// </summary>
public static partial class Updater
{
    public const string DefaultReleaseApi = "https://api.github.com/repos/iamna2000/coanda-get/releases/latest";

    // Tên tệp đính kèm bản phát hành phải theo mẫu này thì app mới nhận là bản cài.
    [GeneratedRegex(@"^CoandaGet-(\d+\.\d+\.\d+)-win-x64\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex AssetPattern();

    public static string ReleaseApiUrl()
    {
        // Ghi đè để thử trọn quy trình với máy chủ giả trên máy, không phải phát hành thật.
        string? overridden = Environment.GetEnvironmentVariable("COANDAGET_UPDATE_URL");
        return string.IsNullOrWhiteSpace(overridden) ? DefaultReleaseApi : overridden;
    }

    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string t = text.Trim().TrimStart('v', 'V');
        int dash = t.IndexOfAny(new[] { '-', '+' });
        if (dash >= 0) t = t[..dash];
        if (!Version.TryParse(t, out var v)) return null;
        // Chuẩn hóa về 3 phần để 0.2.0 và 0.2.0.0 (FileVersion) so bằng nhau.
        return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
    }

    public static bool IsNewer(Version candidate, Version current) =>
        candidate.CompareTo(new Version(current.Major, current.Minor, Math.Max(0, current.Build))) > 0;

    /// <summary>Đọc JSON của API "latest release"; null khi không có bản cài phù hợp.</summary>
    public static UpdateInfo? ParseRelease(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return null;
        if (root.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True) return null;
        string tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        var version = ParseVersion(tag);
        if (version == null || !root.TryGetProperty("assets", out var assets)) return null;
        string page = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? "" : "";

        foreach (var a in assets.EnumerateArray())
        {
            string name = a.GetProperty("name").GetString() ?? "";
            var m = AssetPattern().Match(name);
            // Tên tệp phải cùng số phiên bản với tag: tránh lấy nhầm tệp cũ còn sót trong bản phát hành.
            if (!m.Success || ParseVersion(m.Groups[1].Value) != version) continue;
            string? digest = a.TryGetProperty("digest", out var dg) ? dg.GetString() : null;
            string? sha = digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..].ToLowerInvariant() : null;
            return new UpdateInfo(version, tag, page,
                new UpdateAsset(name, a.GetProperty("browser_download_url").GetString() ?? "", a.GetProperty("size").GetInt64(), sha));
        }
        return null;
    }

    public static async Task<UpdateInfo?> CheckAsync(HttpClient http, string apiUrl, Version current, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        // GitHub API từ chối yêu cầu không có User-Agent.
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("CoandaGet", current.ToString(3)));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        // 404 = repo chưa có bản phát hành nào: không phải lỗi.
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var info = ParseRelease(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return info != null && IsNewer(info.Version, current) ? info : null;
    }

    public static string StagedPath(string exePath) => exePath + ".new";
    public static string OldPath(string exePath) => exePath + ".old";

    /// <summary>
    /// Tải bản mới vào tệp tạm, kiểm tra kích thước và SHA-256, rồi mới đổi tên thành .new.
    /// Nhờ vậy tệp .new chỉ tồn tại khi đã đúng từng byte; mất điện giữa chừng chỉ để lại tệp tạm.
    /// </summary>
    public static async Task<string> StageAsync(HttpClient http, UpdateAsset asset, string exePath, CancellationToken ct)
    {
        string staged = StagedPath(exePath);
        string temp = staged + ".part";
        try
        {
            using (var response = await http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var target = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None);
                await source.CopyToAsync(target, ct).ConfigureAwait(false);
            }
            VerifyFile(temp, asset);
            File.Move(temp, staged, overwrite: true);
            return staged;
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    public static void VerifyFile(string path, UpdateAsset asset)
    {
        long size = new FileInfo(path).Length;
        if (size != asset.Size)
            throw new InvalidDataException($"Tệp cập nhật sai kích thước: nhận {size} byte, cần {asset.Size} byte.");
        if (asset.Sha256 == null) return;
        using var stream = File.OpenRead(path);
        string actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        if (actual != asset.Sha256)
            throw new InvalidDataException("Tệp cập nhật không khớp mã SHA-256 của bản phát hành.");
    }

    /// <summary>Phiên bản của bản đã đặt sẵn, đọc từ thuộc tính tệp exe.</summary>
    public static Version? StagedVersion(string exePath)
    {
        string staged = StagedPath(exePath);
        if (!File.Exists(staged)) return null;
        try { return ParseVersion(FileVersionInfo.GetVersionInfo(staged).ProductVersion); }
        catch (IOException) { return null; }
    }

    /// <summary>
    /// Thay exe bằng bản đã đặt sẵn. Trả về true nếu đã thay. Lỗi giữa chừng thì trả exe cũ về chỗ,
    /// để app không bao giờ rơi vào cảnh mất exe.
    /// </summary>
    public static bool ApplyStaged(string exePath, Version current)
    {
        string staged = StagedPath(exePath);
        if (!File.Exists(staged)) return false;
        var stagedVersion = StagedVersion(exePath);
        if (stagedVersion == null || !IsNewer(stagedVersion, current))
        {
            // Bản đặt sẵn cũ hơn hoặc bằng bản đang chạy (người dùng đã tự thay exe): bỏ đi.
            TryDelete(staged);
            return false;
        }

        string old = OldPath(exePath);
        TryDelete(old);
        File.Move(exePath, old);
        try
        {
            File.Move(staged, exePath);
        }
        catch
        {
            File.Move(old, exePath);
            throw;
        }
        return true;
    }

    /// <summary>Xóa exe cũ còn lại sau lần thay trước (lúc đó nó đang chạy nên chưa xóa được).</summary>
    public static void CleanupOld(string exePath) => TryDelete(OldPath(exePath));

    /// <summary>
    /// Chỉ tự cập nhật khi chạy từ bản phát hành một tệp. Bản build khi phát triển có CoandaGet.dll
    /// đi kèm; thay riêng exe ở đó sẽ trộn hai phiên bản.
    /// </summary>
    public static bool CanSelfUpdate(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return false;
        if (!string.Equals(Path.GetFileName(exePath), "CoandaGet.exe", StringComparison.OrdinalIgnoreCase)) return false;
        string dir = Path.GetDirectoryName(exePath)!;
        return !File.Exists(Path.Combine(dir, "CoandaGet.dll"));
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
