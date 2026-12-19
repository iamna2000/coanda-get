using System.Net;
using System.Text;
using System.Text.Json;

namespace IdmFake.Core;

public sealed class BridgeDownloadRequest
{
    public string? Url { get; set; }
    public string? Referer { get; set; }
    public string? Cookies { get; set; }
    public string? UserAgent { get; set; }
    public string? FileName { get; set; }
}

/// <summary>
/// Quy tắc chặn trang web lạ gọi vào app. Trang web không gửi được header tùy chỉnh
/// sang máy khác origin nếu không qua preflight CORS (mà ta không bao giờ cho phép),
/// còn tiện ích có quyền host thì gửi được. Kiểm tra thêm Origin để chặn cả trường hợp
/// trình duyệt vẫn gắn Origin của trang web.
/// </summary>
public static class BridgeRequestValidator
{
    public const string ClientHeader = "X-IdmFake-Client";
    public const string ClientHeaderValue = "extension";

    public static HttpStatusCode Validate(string method, string path, string? clientHeader, string? origin)
    {
        if (path != "/ping" && path != "/download") return HttpStatusCode.NotFound;
        if (method == "OPTIONS") return HttpStatusCode.Forbidden; // không trả CORS cho trang web
        if (clientHeader != ClientHeaderValue) return HttpStatusCode.Forbidden;
        if (!string.IsNullOrEmpty(origin) && !IsExtensionOrigin(origin)) return HttpStatusCode.Forbidden;
        if (path == "/ping" && method != "GET") return HttpStatusCode.MethodNotAllowed;
        if (path == "/download" && method != "POST") return HttpStatusCode.MethodNotAllowed;
        return HttpStatusCode.OK;
    }

    public static bool IsExtensionOrigin(string origin) =>
        origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
        origin.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase) ||
        origin.StartsWith("extension://", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Máy chủ HTTP chỉ nghe trên localhost để tiện ích trình duyệt gửi link tải sang.</summary>
public sealed class BrowserBridgeServer : IDisposable
{
    public const int DefaultPort = 47321;
    private const int MaxBodyBytes = 256 * 1024; // cookie của một số trang khá dài

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly HttpListener _listener = new();
    private readonly Func<BridgeDownloadRequest, Task> _onDownload;
    private CancellationTokenSource? _cts;

    public BrowserBridgeServer(int port, Func<BridgeDownloadRequest, Task> onDownload)
    {
        Port = port;
        _onDownload = onDownload;
        // Chỉ "localhost": HttpListener chỉ nhận Host khớp tiền tố, chặn luôn kiểu tấn công đổi DNS.
        _listener.Prefixes.Add($"http://localhost:{port}/");
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    }

    public int Port { get; }

    public void Start()
    {
        _listener.Start();
        _cts = new CancellationTokenSource();
        _ = AcceptLoopAsync(_cts.Token);
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { _listener.Close(); } catch (ObjectDisposedException) { }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested || !_listener.IsListening)
            {
                return;
            }
            catch (HttpListenerException)
            {
                continue;
            }
            _ = HandleAsync(context);
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var req = context.Request;
        var res = context.Response;
        try
        {
            var status = BridgeRequestValidator.Validate(req.HttpMethod, req.Url?.AbsolutePath ?? "",
                req.Headers[BridgeRequestValidator.ClientHeader], req.Headers["Origin"]);
            if (status != HttpStatusCode.OK)
            {
                await WriteJsonAsync(res, status, new { ok = false }).ConfigureAwait(false);
                return;
            }

            if (req.Url!.AbsolutePath == "/ping")
            {
                await WriteJsonAsync(res, HttpStatusCode.OK, new { ok = true, app = "CoandaGet" }).ConfigureAwait(false);
                return;
            }

            if (req.ContentLength64 > MaxBodyBytes)
            {
                await WriteJsonAsync(res, HttpStatusCode.RequestEntityTooLarge, new { ok = false }).ConfigureAwait(false);
                return;
            }
            string body = await ReadBodyAsync(req).ConfigureAwait(false);
            var payload = JsonSerializer.Deserialize<BridgeDownloadRequest>(body, JsonOptions);
            if (payload == null || !Uri.TryCreate(payload.Url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                await WriteJsonAsync(res, HttpStatusCode.BadRequest, new { ok = false, error = "url" }).ConfigureAwait(false);
                return;
            }
            await _onDownload(payload).ConfigureAwait(false);
            await WriteJsonAsync(res, HttpStatusCode.OK, new { ok = true }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or ArgumentException)
        {
            try { await WriteJsonAsync(res, HttpStatusCode.BadRequest, new { ok = false }).ConfigureAwait(false); } catch { }
        }
        catch (HttpListenerException)
        {
        }
    }

    private static async Task<string> ReadBodyAsync(HttpListenerRequest req)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await req.InputStream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            ms.Write(buffer, 0, read);
            if (ms.Length > MaxBodyBytes) throw new InvalidDataException("Body quá lớn.");
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, HttpStatusCode status, object body)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(body);
        res.StatusCode = (int)status;
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        res.Close();
    }
}
