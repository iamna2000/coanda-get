using System.Net;
using System.Net.Http.Headers;

namespace IdmFake.Core;

public sealed record ProbeResult(
    long TotalSize,
    bool SupportsRanges,
    string SuggestedFileName,
    string? ETag,
    string? LastModified);

/// <summary>Gửi yêu cầu kèm cookie/referer, tự theo chuyển hướng và dò thông tin tệp.</summary>
public sealed class HttpRequester
{
    public const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    /// <summary>UA trung tính kiểu công cụ tải (như curl/wget), được máy chủ chống bot chấp nhận.</summary>
    public const string NeutralUserAgent = "CoandaGet/1.0";

    /// <summary>Thứ tự thử khi không có UA từ trình duyệt; xem DownloadEngine.ProbeWithRetryAsync.</summary>
    public static readonly string[] FallbackUserAgents = { DefaultUserAgent, NeutralUserAgent };

    private const int MaxRedirects = 10;
    private readonly HttpClient _http;

    public HttpRequester(HttpClient http) => _http = http;

    public static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            // Tự theo chuyển hướng bằng tay để không gửi cookie của trang gốc sang máy chủ khác.
            AllowAutoRedirect = false,
            // Nén làm sai lệch vị trí byte khi tải theo đoạn.
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            // Thử IPv6/IPv4 song song: mạng có IPv6 hỏng không còn làm treo kết nối (xem HappyEyeballs).
            ConnectCallback = HappyEyeballs.ConnectAsync,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 64,
        };
        // Tệp lớn có thể tải hàng giờ; thời gian chờ được kiểm soát theo từng lần đọc ở engine.
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<HttpResponseMessage> SendAsync(DownloadState state, RangeHeaderValue? range, CancellationToken ct)
    {
        var originalUri = new Uri(state.Url);
        var uri = originalUri;
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", string.IsNullOrWhiteSpace(state.UserAgent) ? DefaultUserAgent : state.UserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "*/*");
            if (!string.IsNullOrWhiteSpace(state.Referer))
                request.Headers.TryAddWithoutValidation("Referer", state.Referer);
            if (!string.IsNullOrWhiteSpace(state.Cookies) && string.Equals(uri.Host, originalUri.Host, StringComparison.OrdinalIgnoreCase))
                request.Headers.TryAddWithoutValidation("Cookie", state.Cookies);
            if (range != null)
                request.Headers.Range = range;

            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int code = (int)response.StatusCode;
            if ((code is 301 or 302 or 303 or 307 or 308) && response.Headers.Location != null)
            {
                var next = response.Headers.Location.IsAbsoluteUri ? response.Headers.Location : new Uri(uri, response.Headers.Location);
                response.Dispose();
                if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps)
                    throw new HttpRequestException("Chuyển hướng tới giao thức không hỗ trợ.");
                uri = next;
                continue;
            }
            return response;
        }
        throw new HttpRequestException("Quá nhiều lần chuyển hướng.");
    }

    public async Task<ProbeResult> ProbeAsync(DownloadState state, CancellationToken ct)
    {
        // GET bytes=0-0 thay cho HEAD: nhiều máy chủ/CDN trả HEAD sai hoặc chặn HEAD.
        using var response = await SendAsync(state, new RangeHeaderValue(0, 0), ct).ConfigureAwait(false);
        EnsureSuccess(response);
        if (LooksLikeWebPage(response))
            throw new BrowserRequiredException(BrowserRequiredException.WebPageMessage);

        bool ranges = response.StatusCode == HttpStatusCode.PartialContent;
        long total;
        if (ranges)
            total = response.Content.Headers.ContentRange?.Length ?? -1;
        else
            total = response.Content.Headers.ContentLength ?? -1;

        // Có 206 mà không rõ tổng kích thước thì không chia đoạn được.
        if (ranges && total < 0) ranges = false;

        string name = FileNameHelper.FromResponse(response.Content.Headers.ContentDisposition, response.RequestMessage?.RequestUri);
        string? etag = response.Headers.ETag?.ToString();
        string? lastModified = response.Content.Headers.LastModified?.ToString("R");
        return new ProbeResult(total, ranges, name, etag, lastModified);
    }

    /// <summary>
    /// Trang HTML không kèm "attachment" gần như chắc chắn là trang chứa nút tải chứ không phải tệp;
    /// tải về sẽ được một tệp .html vô dụng.
    /// </summary>
    public static bool LooksLikeWebPage(HttpResponseMessage response)
    {
        string? media = response.Content.Headers.ContentType?.MediaType;
        bool html = string.Equals(media, "text/html", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(media, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase);
        bool attachment = string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase);
        return html && !attachment;
    }

    /// <summary>Cloudflare đánh dấu trang xác minh bằng header "Cf-Mitigated: challenge".</summary>
    public static bool IsBotChallenge(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Cf-Mitigated", out var values) &&
        values.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase));

    public static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        if (IsBotChallenge(response))
            throw new BrowserRequiredException(BrowserRequiredException.ChallengeMessage);
        TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta;
        throw new HttpStatusException(response.StatusCode, retryAfter);
    }
}
