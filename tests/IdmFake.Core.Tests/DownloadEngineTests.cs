using System.Net;
using System.Security.Cryptography;

namespace IdmFake.Core.Tests;

public class DownloadEngineTests
{
    private static readonly HttpClient Http = HttpRequester.CreateClient();

    private static EngineOptions FastOptions(int connections = 4) => new()
    {
        Connections = connections,
        BufferSize = 16 * 1024,
        WriteBlockSize = 64 * 1024,
        MinSplitSize = 64 * 1024,
        IdleTimeout = TimeSpan.FromSeconds(5),
        RetryBaseDelay = TimeSpan.FromMilliseconds(20),
        RetryMaxDelay = TimeSpan.FromMilliseconds(100),
        MaxRejectedAttempts = 3,
        CheckpointInterval = TimeSpan.FromMilliseconds(100),
    };

    private sealed class Harness
    {
        public DownloadState State { get; set; }
        public object Sync { get; } = new();
        public string? LastSavedJson;

        public Harness(string url, string dir)
        {
            State = new DownloadState { Url = url, SaveDirectory = dir };
        }

        public DownloadEngine Create(EngineOptions options, SpeedLimiter? limiter = null) =>
            new(State, Sync, new HttpRequester(Http), limiter ?? new SpeedLimiter(), options,
                json => LastSavedJson = json,
                (dir, name) => FileNameHelper.MakeUnique(name, n => File.Exists(Path.Combine(dir, n))));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Hết thời gian chờ điều kiện.");
            await Task.Delay(20);
        }
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    /// <summary>Mọi yêu cầu sau khi tiếp tục phải bắt đầu ở vùng chưa tải, không xin lại byte đã có.</summary>
    private static void AssertNoRangeRefetchesDownloadedBytes(IEnumerable<string?> ranges, IReadOnlyList<SegmentState> before)
    {
        foreach (var r in ranges)
        {
            Assert.NotNull(r);
            long start = long.Parse(r!["bytes=".Length..].Split('-')[0]);
            var seg = before.Single(s => s.Start <= start && start <= s.End);
            Assert.True(start >= seg.Position, $"yêu cầu {r} xin lại vùng đã tải (đoạn {seg.Start}-{seg.End} đã tới {seg.Position})");
        }
    }

    [Fact]
    public async Task Part_file_is_sparse_so_far_segments_do_not_wait_for_zero_fill()
    {
        var content = TestHttpServer.RandomContent(2_000_000);
        using var server = new TestHttpServer(content) { ChunkDelay = TimeSpan.FromMilliseconds(20), ContentDispositionName = "big.bin" };
        using var dir = new TempDir();
        var h = new Harness(server.Url(), dir.Path);
        using var cts = new CancellationTokenSource();
        var run = h.Create(FastOptions(4)).RunAsync(cts.Token);

        await WaitUntilAsync(() => File.Exists(h.State.PartPath) && h.State.Downloaded > 0);
        bool sparse = SparseFile.IsSparse(h.State.PartPath);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        Assert.True(sparse, "tệp tạm phải là sparse trên NTFS");
    }

    [Fact]
    public async Task Large_write_blocks_keep_data_received_before_pause_and_resume_correctly()
    {
        var content = TestHttpServer.RandomContent(3_000_000);
        using var server = new TestHttpServer(content) { ChunkDelay = TimeSpan.FromMilliseconds(15), ContentDispositionName = "hdd.bin" };
        using var dir = new TempDir();
        var h = new Harness(server.Url(), dir.Path);
        var options = FastOptions(2);
        options.WriteBlockSize = 8 * 1024 * 1024; // lớn hơn cả tệp: chỉ ghi khi đoạn đủ hoặc khi dừng giữa chừng
        using var cts = new CancellationTokenSource();
        var run = h.Create(options).RunAsync(cts.Token);

        await Task.Delay(700);
        Assert.Equal(0, h.State.Downloaded); // chưa đủ khối nên chưa ghi, tiến độ chưa tăng
        long servedBeforePause = server.BytesServed;
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        long kept = h.State.Downloaded;
        Assert.True(kept > servedBeforePause / 2, $"phần đã nhận phải được ghi khi tạm dừng: giữ {kept}, đã nhận {servedBeforePause}");

        var pausedSegments = h.State.Segments.Select(s => s.Clone()).ToList();
        server.ResetCounters();
        server.ChunkDelay = TimeSpan.Zero;
        await h.Create(options).RunAsync(CancellationToken.None);
        Assert.Equal(Hash(content), Hash(File.ReadAllBytes(Path.Combine(dir.Path, "hdd.bin"))));
        AssertNoRangeRefetchesDownloadedBytes(server.RangeHeaders, pausedSegments);
        // Dư một ít là bình thường: khi cắt đôi đoạn gần cuối, máy chủ đã kịp đẩy vào bộ đệm socket
        // phần sau điểm cắt (đo được 127-340 KB trên loopback), không phải tải lại phần đã giữ.
        Assert.True(server.BytesServed < (content.Length - kept) * 1.5, $"đã gửi {server.BytesServed}, còn thiếu {content.Length - kept}");
    }

    [Fact]
    public async Task Checkpoint_does_not_wait_for_flush_so_progress_keeps_saving()
    {
        var content = TestHttpServer.RandomContent(2_000_000);
        using var server = new TestHttpServer(content) { ChunkDelay = TimeSpan.FromMilliseconds(10) };
        using var dir = new TempDir();
        var h = new Harness(server.Url(), dir.Path);
        var saved = new List<long>();
        var options = FastOptions(4);
        options.CheckpointInterval = TimeSpan.FromMilliseconds(50);
        var engine = new DownloadEngine(h.State, h.Sync, new HttpRequester(HttpRequester.CreateClient()), new SpeedLimiter(), options,
            json => { lock (saved) saved.Add(StateStore.Deserialize(json)!.Downloaded); },
            (d, n) => n);

        await engine.RunAsync(CancellationToken.None);

        long[] snapshot; lock (saved) snapshot = saved.ToArray();
        Assert.True(snapshot.Distinct().Count() >= 5, $"tiến độ phải được lưu nhiều lần trong lúc tải, có {snapshot.Distinct().Count()} mốc");
        Assert.True(snapshot.Zip(snapshot.Skip(1)).All(p => p.Second >= p.First), "tiến độ đã lưu không được giảm");
    }

    [Fact]
    public void Existing_preallocated_part_file_can_be_switched_to_sparse()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "old.idmpart");
        using (var fs = new FileStream(path, FileMode.CreateNew)) fs.SetLength(10_000_000);
        Assert.False(SparseFile.IsSparse(path));

        using (var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite))
            Assert.True(SparseFile.TryMarkSparse(handle));

        Assert.True(SparseFile.IsSparse(path));
        Assert.Equal(10_000_000, new FileInfo(path).Length);
    }

    [Fact]
    public async Task Downloads_with_multiple_connections_and_matches_content()
    {
        var content = TestHttpServer.RandomContent(3_000_000);
        using var server = new TestHttpServer(content) { ContentDispositionName = "video.mp4" };
        using var dir = new TempDir();
        var h = new Harness(server.Url(), dir.Path);

        await h.Create(FastOptions(6)).RunAsync(CancellationToken.None);

        Assert.Equal(DownloadStatus.Completed, h.State.Status);
        Assert.Equal("video.mp4", h.State.FileName);
        Assert.Equal(Hash(content), Hash(File.ReadAllBytes(Path.Combine(dir.Path, "video.mp4"))));
        Assert.False(File.Exists(h.State.PartPath));
        Assert.True(server.MaxConcurrent > 1, "phải dùng nhiều kết nối song song");
    }

    [Fact]
    public async Task Retries_after_connection_drops_and_continues_from_last_byte()
    {
        var content = TestHttpServer.RandomContent(1_500_000);
        using var server = new TestHttpServer(content) { DropFirstRequests = 3, DropAfterBytes = 100_000 };
        using var dir = new TempDir();
        var h = new Harness(server.Url(), dir.Path);

        await h.Create(FastOptions(2)).RunAsync(CancellationToken.None);

        Assert.Equal(Hash(content), Hash(File.ReadAllBytes(h.State.FinalPath)));
        // Nếu tải lại từ đầu sau mỗi lần rớt thì byte gửi đi sẽ vượt xa kích thước tệp.
        Assert.True(server.BytesServed < content.Length + 400_000, $"đã gửi {server.BytesServed} byte");
    }

    [Fact]
    public async Task Pause_then_new_engine_from_saved_state_resumes_without_restarting()
    {
        var content = TestHttpServer.RandomContent(2_000_000);
        using var server = new TestHttpServer(content) { ChunkDelay = TimeSpan.FromMilliseconds(15) };
        using var dir = new TempDir();
        var h = new Harness(server.Url(), dir.Path);

        using var cts = new CancellationTokenSource();
        var run = h.Create(FastOptions(4)).RunAsync(cts.Token);
        while (true)
        {
            await Task.Delay(50);
            lock (h.Sync) if (h.State.Downloaded > content.Length / 3) break;
        }
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(File.Exists(h.State.PartPath));

        // Giả lập tắt app: đọc lại trạng thái từ JSON đã lưu, tạo engine mới.
        var restored = StateStore.Deserialize(h.LastSavedJson!)!;
        long savedProgress = restored.Downloaded;
        var savedSegments = restored.Segments.Select(s => s.Clone()).ToList();
        Assert.True(savedProgress > 0);
        server.ResetCounters();
        server.ChunkDelay = TimeSpan.Zero;
        var h2 = new Harness(server.Url(), dir.Path) { State = restored };
        await h2.Create(FastOptions(4)).RunAsync(CancellationToken.None);

        Assert.Equal(Hash(content), Hash(File.ReadAllBytes(restored.FinalPath)));
        AssertNoRangeRefetchesDownloadedBytes(server.RangeHeaders, savedSegments);
        // Cho phép dư một ít: khi cắt đôi đoạn, máy chủ đã kịp đẩy vào bộ đệm socket phần sau điểm cắt.
        Assert.True(server.BytesServed < (content.Length - savedProgress) * 1.5,
            $"đã gửi {server.BytesServed}, còn thiếu {content.Length - savedProgress}");
    }

    [Fact]
    public async Task Server_without_range_support_downloads_with_single_connection()
    {
        var content = TestHttpServer.RandomContent(500_000);
        using var server = new TestHttpServer(content) { SupportRanges = false };
        using var dir = new TempDir();
        var h = new Harness(server.Url("/files/report.pdf"), dir.Path);

        await h.Create(FastOptions(8)).RunAsync(CancellationToken.None);

        Assert.False(h.State.SupportsRanges);
        Assert.Equal("report.pdf", h.State.FileName);
        Assert.Equal(Hash(content), Hash(File.ReadAllBytes(h.State.FinalPath)));
        Assert.Equal(1, server.MaxConcurrentData);
    }

    [Fact]
    public async Task Server_without_range_support_restarts_from_zero_after_drop()
    {
        var content = TestHttpServer.RandomContent(400_000);
        using var server = new TestHttpServer(content) { SupportRanges = false, DropFirstRequests = 1, DropAfterBytes = 150_000 };
        using var dir = new TempDir();
        var h = new Harness(server.Url(), dir.Path);

        await h.Create(FastOptions(4)).RunAsync(CancellationToken.None);

        Assert.Equal(Hash(content), Hash(File.ReadAllBytes(h.State.FinalPath)));
    }

    [Fact]
    public async Task Expired_link_fails_with_refresh_hint_and_keeps_progress_for_new_link()
    {
        var content = TestHttpServer.RandomContent(1_000_000);
        using var server = new TestHttpServer(content) { ChunkDelay = TimeSpan.FromMilliseconds(10) };
        using var dir = new TempDir();
        var h = new Harness(server.Url("/signed?token=old"), dir.Path);

        var run = h.Create(FastOptions(2)).RunAsync(CancellationToken.None);
        while (true)
        {
            await Task.Delay(30);
            lock (h.Sync) if (h.State.Downloaded > 200_000) break;
        }
        server.ForceStatus = HttpStatusCode.Forbidden;
        var ex = await Assert.ThrowsAsync<DownloadFailedException>(() => run);
        Assert.Contains("Cập nhật link", ex.Message);
        long kept = h.State.Downloaded;
        Assert.True(kept > 0);
        var keptSegments = h.State.Segments.Select(s => s.Clone()).ToList();

        server.ForceStatus = null;
        server.ChunkDelay = TimeSpan.Zero;
        server.ResetCounters();
        h.State.Url = server.Url("/signed?token=new");
        await h.Create(FastOptions(2)).RunAsync(CancellationToken.None);

        Assert.Equal(Hash(content), Hash(File.ReadAllBytes(h.State.FinalPath)));
        AssertNoRangeRefetchesDownloadedBytes(server.RangeHeaders, keptSegments);
    }

    [Fact]
    public async Task Resume_fails_when_file_changed_on_server()
    {
        var content = TestHttpServer.RandomContent(1_000_000);
        using var server = new TestHttpServer(content) { ChunkDelay = TimeSpan.FromMilliseconds(10) };
        using var dir = new TempDir();
        var h = new Harness(server.Url(), dir.Path);

        using var cts = new CancellationTokenSource();
        var run = h.Create(FastOptions(2)).RunAsync(cts.Token);
        while (true)
        {
            await Task.Delay(30);
            lock (h.Sync) if (h.State.Downloaded > 100_000) break;
        }
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        server.Content = TestHttpServer.RandomContent(1_200_000, seed: 7);
        server.ETag = "\"v2\"";
        var ex = await Assert.ThrowsAsync<DownloadFailedException>(() => h.Create(FastOptions(2)).RunAsync(CancellationToken.None));
        Assert.Contains("đã thay đổi", ex.Message);
    }

    [Theory]
    [InlineData("Mozilla", "CoandaGet/1.0")]  // máy chủ chống bot chặn UA giả trình duyệt
    [InlineData("CoandaGet", "Mozilla")]       // trang chỉ cho trình duyệt tải
    public async Task Falls_back_to_user_agent_the_server_accepts(string blocked, string expectedPrefix)
    {
        var content = TestHttpServer.RandomContent(300_000);
        using var server = new TestHttpServer(content) { BlockUserAgentContaining = blocked };
        using var dir = new TempDir();
        var h = new Harness(server.Url(), dir.Path);

        await h.Create(FastOptions(4)).RunAsync(CancellationToken.None);

        Assert.StartsWith(expectedPrefix, h.State.UserAgent);
        Assert.Equal(Hash(content), Hash(File.ReadAllBytes(h.State.FinalPath)));
    }

    [Theory]
    [InlineData(true, false, "xác minh trình duyệt")]
    [InlineData(false, true, "là trang web")]
    public async Task Browser_only_links_fail_fast_with_clear_message(bool challenge, bool htmlPage, string expected)
    {
        // Lỗi đã gặp: link trang của một dịch vụ chia sẻ tệp bị Cloudflare trả 403 + Cf-Mitigated: challenge,
        // app báo nhầm "link hết hạn" và thử lại vô ích.
        using var server = new TestHttpServer(new byte[10]) { CloudflareChallenge = challenge, ServeHtmlPage = htmlPage };
        using var dir = new TempDir();
        var h = new Harness(server.Url("/zkiyusbhgaa3"), dir.Path);
        var options = FastOptions(2);
        options.RetryBaseDelay = TimeSpan.FromSeconds(5); // nếu engine thử lại, test sẽ chậm rõ rệt

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<DownloadFailedException>(() => h.Create(options).RunAsync(CancellationToken.None));

        Assert.Contains(expected, ex.Message);
        Assert.Contains("tiện ích", ex.Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"không được thử lại; mất {sw.Elapsed}");
        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public async Task Html_file_sent_as_attachment_is_still_downloaded()
    {
        var content = "<html>bao cao</html>"u8.ToArray();
        using var server = new TestHttpServer(content) { ContentDispositionName = "report.html" };
        using var dir = new TempDir();
        var h = new Harness(server.Url(), dir.Path);

        await h.Create(FastOptions(1)).RunAsync(CancellationToken.None);

        Assert.Equal(content, File.ReadAllBytes(h.State.FinalPath));
    }

    [Fact]
    public async Task Stops_before_creating_file_when_disk_too_small()
    {
        var content = TestHttpServer.RandomContent(500_000);
        using var server = new TestHttpServer(content) { ContentDispositionName = "big.rar" };
        using var dir = new TempDir();
        var h = new Harness(server.Url(), dir.Path);
        var options = FastOptions(2);
        var target = new DriveSpace(@"C:\", 100_000);
        options.DiskSpaceProvider = _ => (target, new[] { target, new DriveSpace(@"E:\", 10_000_000) });

        var ex = await Assert.ThrowsAsync<DownloadFailedException>(() => h.Create(options).RunAsync(CancellationToken.None));

        Assert.Contains("Không đủ chỗ trống", ex.Message);
        Assert.Contains("E:", ex.Message);
        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public async Task Keeps_user_agent_given_by_browser()
    {
        var content = TestHttpServer.RandomContent(100_000);
        using var server = new TestHttpServer(content);
        using var dir = new TempDir();
        var h = new Harness(server.Url(), dir.Path);
        h.State.UserAgent = "BrowserUA/9";

        await h.Create(FastOptions(2)).RunAsync(CancellationToken.None);

        Assert.Equal("BrowserUA/9", h.State.UserAgent);
    }

    [Fact]
    public async Task Does_not_overwrite_existing_file_with_same_name()
    {
        var content = TestHttpServer.RandomContent(100_000);
        using var server = new TestHttpServer(content) { ContentDispositionName = "a.zip" };
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "a.zip"), "cu");
        var h = new Harness(server.Url(), dir.Path);

        await h.Create(FastOptions(2)).RunAsync(CancellationToken.None);

        Assert.Equal("a (1).zip", h.State.FileName);
        Assert.Equal("cu", File.ReadAllText(Path.Combine(dir.Path, "a.zip")));
    }
}
