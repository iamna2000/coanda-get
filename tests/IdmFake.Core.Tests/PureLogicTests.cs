using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;

namespace IdmFake.Core.Tests;

public class SegmentPlannerTests
{
    [Fact]
    public void Initial_segments_cover_whole_file_without_gaps()
    {
        var segs = SegmentPlanner.CreateInitial(1_000_003, 8, 1000);
        Assert.Equal(8, segs.Count);
        Assert.Equal(0, segs[0].Start);
        Assert.Equal(1_000_002, segs[^1].End);
        for (int i = 1; i < segs.Count; i++) Assert.Equal(segs[i - 1].End + 1, segs[i].Start);
    }

    [Fact]
    public void Small_file_gets_fewer_segments()
    {
        Assert.Equal(2, SegmentPlanner.CreateInitial(2500, 8, 1000).Count);
        Assert.Single(SegmentPlanner.CreateInitial(500, 8, 1000));
    }

    [Fact]
    public void Unknown_size_gives_single_open_segment()
    {
        var seg = Assert.Single(SegmentPlanner.CreateInitial(-1, 8, 1000));
        Assert.Equal(-1, seg.End);
        Assert.False(seg.IsDone);
    }

    [Fact]
    public void Claim_prefers_unowned_segment_then_splits_largest()
    {
        var segs = SegmentPlanner.CreateInitial(10_000, 2, 1000);
        var active = new HashSet<SegmentState>();
        var a = SegmentPlanner.ClaimNext(segs, active, 1000, true)!;
        active.Add(a);
        var b = SegmentPlanner.ClaimNext(segs, active, 1000, true)!;
        active.Add(b);
        Assert.NotSame(a, b);

        b.Position = b.End + 1; // b xong
        active.Remove(b);
        a.Position = 1000;       // a còn 4000 byte
        var c = SegmentPlanner.ClaimNext(segs, active, 1000, true)!;
        Assert.Equal(3000, c.Start);
        Assert.Equal(2999, a.End);
        Assert.Equal(4999, c.End);
    }

    [Fact]
    public void Does_not_split_when_remaining_too_small_or_split_disabled()
    {
        var segs = SegmentPlanner.CreateInitial(3000, 1, 1000);
        var active = new HashSet<SegmentState> { segs[0] };
        Assert.Null(SegmentPlanner.ClaimNext(segs, active, 2000, true));
        Assert.Null(SegmentPlanner.ClaimNext(segs, active, 100, false));
    }
}

public class FileNameHelperTests
{
    [Fact]
    public void Uses_content_disposition_filename_star_first()
    {
        var cd = ContentDispositionHeaderValue.Parse("attachment; filename=\"a.bin\"; filename*=UTF-8''t%E1%BA%A3i%20v%E1%BB%81.zip");
        Assert.Equal("tải về.zip", FileNameHelper.FromResponse(cd, null));
    }

    [Fact]
    public void Falls_back_to_url_path_then_default()
    {
        Assert.Equal("my file.iso", FileNameHelper.FromResponse(null, new Uri("https://x.com/d/my%20file.iso?sig=1")));
        Assert.Equal("download", FileNameHelper.FromResponse(null, new Uri("https://x.com/")));
    }

    [Theory]
    [InlineData("a:b?c.txt", "a_b_c.txt")]
    [InlineData("../../evil.exe", "evil.exe")]
    [InlineData("CON.txt", "CON_.txt")]
    [InlineData("name. ", "name")]
    [InlineData("", "download")]
    public void Sanitizes_dangerous_names(string input, string expected) =>
        Assert.Equal(expected, FileNameHelper.Sanitize(input));

    [Fact]
    public void MakeUnique_appends_counter()
    {
        var taken = new HashSet<string> { "a.zip", "a (1).zip" };
        Assert.Equal("a (2).zip", FileNameHelper.MakeUnique("a.zip", taken.Contains));
    }
}

public class RetryPolicyTests
{
    [Fact]
    public void Delay_grows_exponentially_up_to_max()
    {
        var b = TimeSpan.FromSeconds(1);
        var max = TimeSpan.FromSeconds(30);
        Assert.Equal(1, RetryPolicy.GetDelay(1, b, max).TotalSeconds);
        Assert.Equal(8, RetryPolicy.GetDelay(4, b, max).TotalSeconds);
        Assert.Equal(30, RetryPolicy.GetDelay(50, b, max).TotalSeconds);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, FailureKind.Transient)]
    [InlineData(HttpStatusCode.TooManyRequests, FailureKind.Transient)]
    [InlineData(HttpStatusCode.Forbidden, FailureKind.Rejected)]
    [InlineData(HttpStatusCode.NotFound, FailureKind.Rejected)]
    public void Classifies_http_status(HttpStatusCode code, FailureKind expected) =>
        Assert.Equal(expected, RetryPolicy.Classify(new HttpStatusException(code)));

    [Fact]
    public void Network_errors_are_transient_and_disk_full_is_fatal()
    {
        Assert.Equal(FailureKind.Transient, RetryPolicy.Classify(new HttpRequestException("dns")));
        Assert.Equal(FailureKind.Transient, RetryPolicy.Classify(new IOException("reset")));
        Assert.Equal(FailureKind.Fatal, RetryPolicy.Classify(new IOException("full", unchecked((int)0x80070070))));
    }
}

public class SpeedTests
{
    [Fact]
    public async Task Limiter_caps_throughput()
    {
        var limiter = new SpeedLimiter(200 * 1024);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 25; i++) await limiter.WaitAsync(16 * 1024, CancellationToken.None); // 400 KB
        // 200 KB đầu dùng ngay (xô đầy), 200 KB sau phải chờ khoảng 1 giây.
        Assert.InRange(sw.Elapsed.TotalSeconds, 0.8, 3.0);
    }

    [Fact]
    public async Task Unlimited_does_not_wait()
    {
        var limiter = new SpeedLimiter(0);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++) await limiter.WaitAsync(1024 * 1024, CancellationToken.None);
        Assert.True(sw.Elapsed.TotalMilliseconds < 200);
    }

    [Fact]
    public void Meter_smooths_samples()
    {
        var m = new SpeedMeter(0.5);
        m.Sample(0, 0);
        Assert.Equal(1000, m.Sample(1000, 1));
        Assert.Equal(2000, m.Sample(4000, 2)); // 1000 + 0.5*(3000-1000)
    }

    [Fact]
    public void Meter_drops_to_zero_after_stall_but_not_on_one_empty_tick()
    {
        var m = new SpeedMeter(0.3);
        m.Sample(0, 0);
        m.Sample(100_000, 1);
        Assert.True(m.Sample(100_000, 1.5) > 0, "một nhịp trống ngắn không được về 0");
        Assert.Equal(0, m.Sample(100_000, 3.5));
    }

    [Fact]
    public void Eta_handles_tiny_speed_without_overflow()
    {
        // Lỗi đã gặp: tốc độ ~1e-300 khi mất mạng làm TimeSpan.FromSeconds ném OverflowException.
        Assert.Equal("", Formatting.Eta(200L * 1024 * 1024, 1e-300));
        Assert.Equal("", Formatting.Eta(200L * 1024 * 1024, 0.5));
        Assert.Equal("", Formatting.Eta(long.MaxValue, 10));
        Assert.Equal("1 phút 40 giây", Formatting.Eta(100_000, 1000));
    }

    [Fact]
    public void Network_errors_are_described_in_vietnamese()
    {
        Assert.StartsWith("Mất kết nối", RetryPolicy.Describe(new HttpRequestException("No connection could be made")));
    }

    [Theory]
    [InlineData(-1, "Không rõ")]
    [InlineData(512, "512 B")]
    [InlineData(1536, "1.50 KB")]
    [InlineData(1073741824L * 5, "5.00 GB")]
    public void Formats_size(long bytes, string expected) => Assert.Equal(expected, Formatting.Size(bytes));

    [Theory]
    [InlineData(1000, 250, DownloadStatus.Downloading, "25.0%")]
    [InlineData(1000, 1000, DownloadStatus.Completed, "100%")]
    [InlineData(-1, 0, DownloadStatus.Completed, "100%")]       // máy chủ không báo kích thước nhưng đã xong
    [InlineData(-1, 0, DownloadStatus.Error, "—")]             // trước đây hiện "0 B", trông như lỗi hiển thị
    [InlineData(-1, 2048, DownloadStatus.Downloading, "2.00 KB")]
    public void Progress_text_is_percent_when_size_known(long total, long done, DownloadStatus status, string expected) =>
        Assert.Equal(expected, Formatting.ProgressText(total, done, status));

    [Theory]
    [InlineData(null, "")]
    [InlineData("Link đã hết hạn (403). Bấm Cập nhật link để dán link mới.", "Link đã hết hạn (403)")]
    [InlineData("Không đủ chỗ trống", "Không đủ chỗ trống")]
    public void Error_summary_keeps_first_sentence(string? message, string expected) =>
        Assert.Equal(expected, Formatting.ErrorSummary(message));
}

public class BridgeValidatorTests
{
    [Theory]
    [InlineData("POST", "/download", "extension", "chrome-extension://abc", HttpStatusCode.OK)]
    [InlineData("POST", "/download", "extension", null, HttpStatusCode.OK)]
    [InlineData("GET", "/ping", "extension", "chrome-extension://abc", HttpStatusCode.OK)]
    [InlineData("POST", "/download", null, "chrome-extension://abc", HttpStatusCode.Forbidden)]
    [InlineData("POST", "/download", "extension", "https://evil.example", HttpStatusCode.Forbidden)]
    [InlineData("OPTIONS", "/download", null, "https://evil.example", HttpStatusCode.Forbidden)]
    [InlineData("GET", "/download", "extension", null, HttpStatusCode.MethodNotAllowed)]
    [InlineData("GET", "/other", "extension", null, HttpStatusCode.NotFound)]
    public void Validates_requests(string method, string path, string? header, string? origin, HttpStatusCode expected) =>
        Assert.Equal(expected, BridgeRequestValidator.Validate(method, path, header, origin));
}

public class DiskSpaceTests
{
    private static readonly long GB = 1024L * 1024 * 1024;

    [Fact]
    public void Enough_space_returns_null()
    {
        Assert.Null(DiskSpace.CheckFits(10 * GB, new DriveSpace(@"C:\", 20 * GB), Array.Empty<DriveSpace>()));
    }

    [Fact]
    public void Not_enough_space_names_numbers_and_drives_that_fit()
    {
        // Số liệu đúng như lần gặp lỗi thật.
        var drives = new[] { new DriveSpace(@"C:\", (long)(35.8 * GB)), new DriveSpace(@"D:\", (long)(252.5 * GB)), new DriveSpace(@"E:\", (long)(813.3 * GB)), new DriveSpace(@"G:\", 48 * GB) };
        string? msg = DiskSpace.CheckFits(209_007_608_202, drives[0], drives);

        Assert.NotNull(msg);
        Assert.Contains("195 GB", msg);
        Assert.Contains("ổ C: chỉ còn 35.8 GB", msg);
        Assert.Contains("E: (còn 813 GB)", msg);
        Assert.Contains("D: (còn 253 GB)", msg);
        Assert.DoesNotContain("G:", msg);
        Assert.True(msg!.IndexOf("E:", StringComparison.Ordinal) < msg.IndexOf("D:", StringComparison.Ordinal), "ổ trống nhiều nhất đứng trước");
    }

    [Fact]
    public void No_drive_fits_suggests_freeing_space()
    {
        var c = new DriveSpace(@"C:\", GB);
        Assert.Contains("Không ổ nào còn đủ chỗ", DiskSpace.CheckFits(5 * GB, c, new[] { c }));
    }
}
public class SegmentSplitWithPendingTests
{
    [Fact]
    public void Split_point_skips_data_still_buffered_in_memory()
    {
        var busy = new SegmentState { Start = 0, End = 99_999_999, Position = 10_000_000, Pending = 4_000_000 };
        var segments = new List<SegmentState> { busy };

        var created = SegmentPlanner.ClaimNext(segments, new HashSet<SegmentState> { busy }, 1_000_000, allowSplit: true);

        Assert.NotNull(created);
        // Phần chưa ai nhận: 14.000.000..99.999.999, cắt ở giữa phần đó.
        Assert.Equal(57_000_000, created!.Start);
        Assert.Equal(created.Start - 1, busy.End);
        Assert.True(busy.End >= busy.Position + busy.Pending - 1, "điểm cắt không được rơi vào dữ liệu đang gom");
    }

    [Fact]
    public void Pending_is_not_saved_to_progress_file()
    {
        var state = new DownloadState { Url = "https://x/y", Segments = { new SegmentState { Start = 0, End = 9, Position = 2, Pending = 5 } } };
        Assert.DoesNotContain("Pending", StateStore.Serialize(state));
    }
}