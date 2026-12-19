using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace IdmFake.Core.Tests;

/// <summary>Máy chủ thử nghiệm trên localhost: hỗ trợ Range, có thể làm rớt kết nối, chậm, từ chối.</summary>
public sealed class TestHttpServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private int _requestCount;

    public TestHttpServer(byte[] content)
    {
        Content = content;
        Port = GetFreePort();
        _listener.Prefixes.Add($"http://localhost:{Port}/");
        _listener.Start();
        _ = Task.Run(LoopAsync);
    }

    public byte[] Content { get; set; }
    public int Port { get; }
    public string Url(string path = "/file.bin") => $"http://localhost:{Port}{path}";

    public bool SupportRanges { get; set; } = true;
    public string? ETag { get; set; } = "\"v1\"";
    public string? ContentDispositionName { get; set; }

    /// <summary>Số yêu cầu tải dữ liệu đầu tiên sẽ bị cắt ngang sau DropAfterBytes byte.</summary>
    public int DropFirstRequests { get; set; }
    public int DropAfterBytes { get; set; } = 100_000;

    /// <summary>Trả mã lỗi này cho mọi yêu cầu (vd. 403 khi link hết hạn).</summary>
    public HttpStatusCode? ForceStatus { get; set; }

    /// <summary>Đóng kết nối ngay nếu User-Agent chứa chuỗi này (mô phỏng máy chủ chống bot).</summary>
    public string? BlockUserAgentContaining { get; set; }

    /// <summary>Trả 403 kèm header Cf-Mitigated như trang xác minh của Cloudflare.</summary>
    public bool CloudflareChallenge { get; set; }

    /// <summary>Trả trang HTML (không có attachment) thay vì tệp.</summary>
    public bool ServeHtmlPage { get; set; }

    public int ChunkSize { get; set; } = 16 * 1024;
    public TimeSpan ChunkDelay { get; set; } = TimeSpan.Zero;

    public ConcurrentQueue<string?> RangeHeaders { get; } = new();
    public long BytesServed => Interlocked.Read(ref _bytesServed);
    private long _bytesServed;
    private int _dataRequests;
    private int _concurrent;
    public int MaxConcurrent { get; private set; }
    /// <summary>
    /// Như MaxConcurrent nhưng bỏ yêu cầu dò (bytes=0-0): máy chủ không hỗ trợ Range trả cả tệp cho yêu cầu dò,
    /// client đóng ngay nhưng bộ xử lý ở đây còn ghi dở một lúc, nên bị đếm trùng với kết nối tải thật.
    /// </summary>
    public int MaxConcurrentData { get; private set; }
    private int _concurrentData;
    public int RequestCount => _requestCount;

    private int _generation;

    /// <summary>
    /// Bắt đầu đếm lại. Yêu cầu cũ không được tính nữa: sau khi client hủy, HttpListener
    /// vẫn nhận ghi vào bộ đệm thêm một lúc nên bộ đếm cũ sẽ bị cộng dư (đã đo ~800 KB).
    /// </summary>
    public void ResetCounters()
    {
        Interlocked.Increment(ref _generation);
        Interlocked.Exchange(ref _bytesServed, 0);
        RangeHeaders.Clear();
    }

    private static int GetFreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { return; }
            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        Interlocked.Increment(ref _requestCount);
        int now = Interlocked.Increment(ref _concurrent);
        lock (this) MaxConcurrent = Math.Max(MaxConcurrent, now);
        var res = ctx.Response;
        int generation = Volatile.Read(ref _generation);
        bool countedData = false;
        try
        {
            if (ForceStatus is { } forced)
            {
                res.StatusCode = (int)forced;
                res.Close();
                return;
            }

            if (CloudflareChallenge)
            {
                res.StatusCode = 403;
                res.Headers["Cf-Mitigated"] = "challenge";
                res.ContentType = "text/html";
                res.Close();
                return;
            }
            if (ServeHtmlPage)
            {
                var page = "<html><body><a href=\"/file\">Download</a></body></html>"u8.ToArray();
                res.ContentType = "text/html; charset=utf-8";
                res.ContentLength64 = page.Length;
                await res.OutputStream.WriteAsync(page);
                res.Close();
                return;
            }

            string ua = ctx.Request.UserAgent ?? "";
            if (BlockUserAgentContaining != null && ua.Contains(BlockUserAgentContaining, StringComparison.Ordinal))
            {
                res.Abort();
                return;
            }

            var content = Content;
            string? rangeHeader = ctx.Request.Headers["Range"];
            long start = 0, end = content.Length - 1;
            bool partial = false;
            if (SupportRanges && rangeHeader != null && rangeHeader.StartsWith("bytes="))
            {
                var parts = rangeHeader[6..].Split('-');
                start = long.Parse(parts[0]);
                if (parts[1].Length > 0) end = Math.Min(long.Parse(parts[1]), content.Length - 1);
                partial = true;
            }
            bool isProbe = rangeHeader == "bytes=0-0";
            if (!isProbe)
            {
                RangeHeaders.Enqueue(rangeHeader);
                countedData = true;
                int data = Interlocked.Increment(ref _concurrentData);
                lock (this) MaxConcurrentData = Math.Max(MaxConcurrentData, data);
            }

            if (ETag != null) res.Headers["ETag"] = ETag;
            if (ContentDispositionName != null) res.Headers["Content-Disposition"] = $"attachment; filename=\"{ContentDispositionName}\"";
            if (partial)
            {
                res.StatusCode = 206;
                res.Headers["Content-Range"] = $"bytes {start}-{end}/{content.Length}";
            }
            else
            {
                res.StatusCode = 200;
            }
            long length = end - start + 1;
            res.ContentLength64 = length;

            bool drop = !isProbe && Interlocked.Increment(ref _dataRequests) <= DropFirstRequests;
            long sent = 0;
            while (sent < length)
            {
                int n = (int)Math.Min(ChunkSize, length - sent);
                // ForceStatus bật giữa chừng = link hết hạn: cắt luôn cả kết nối đang truyền.
                if ((drop && sent + n > DropAfterBytes) || ForceStatus != null)
                {
                    res.Abort();
                    return;
                }
                await res.OutputStream.WriteAsync(content.AsMemory((int)(start + sent), n));
                sent += n;
                if (!isProbe && generation == Volatile.Read(ref _generation)) Interlocked.Add(ref _bytesServed, n);
                if (ChunkDelay > TimeSpan.Zero) await Task.Delay(ChunkDelay);
            }
            res.Close();
        }
        catch
        {
            try { res.Abort(); } catch { }
        }
        finally
        {
            Interlocked.Decrement(ref _concurrent);
            if (countedData) Interlocked.Decrement(ref _concurrentData);
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Close(); } catch { }
    }

    public static byte[] RandomContent(int size, int seed = 42)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }
}

public sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "idmfake-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch { }
    }
}
