using System.Net;
using System.Net.Sockets;

namespace IdmFake.Core;

public enum FailureKind
{
    /// <summary>Lỗi mạng tạm thời: thử lại mãi, giãn dần thời gian chờ.</summary>
    Transient,

    /// <summary>Máy chủ từ chối (403, 404, 410...): thử vài lần rồi báo lỗi, thường do link hết hạn.</summary>
    Rejected,

    /// <summary>Không thể tiếp tục (ổ đầy, không có quyền ghi).</summary>
    Fatal,
}

public sealed class HttpStatusException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public TimeSpan? RetryAfter { get; }

    public HttpStatusException(HttpStatusCode statusCode, TimeSpan? retryAfter = null)
        : base($"Máy chủ trả về {(int)statusCode} {statusCode}")
    {
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }
}

/// <summary>
/// Link chỉ dùng được trong trình duyệt: trang web thay vì tệp, hoặc bước xác minh chống bot
/// (Cloudflare). App không vượt qua bước xác minh; người dùng mở trong trình duyệt để tiện ích bắt link tệp thật.
/// </summary>
public sealed class BrowserRequiredException : Exception
{
    public const string ChallengeMessage =
        "Trang này yêu cầu xác minh trình duyệt (Cloudflare), app không tải trực tiếp được. Mở link trong trình duyệt có cài tiện ích Coanda Get, qua bước xác minh rồi bấm nút tải: tiện ích sẽ chuyển lượt tải sang app.";

    public const string WebPageMessage =
        "Link này là trang web, không phải tệp. Mở trang trong trình duyệt có cài tiện ích Coanda Get rồi bấm nút tải trên trang, hoặc chuột phải vào nút tải và chọn \"Tải bằng Coanda Get\".";

    public BrowserRequiredException(string message) : base(message) { }
}

/// <summary>Máy chủ không trả đúng đoạn byte đã xin (không phải 206 hoặc sai vị trí).</summary>
public sealed class RangeNotHonoredException : Exception
{
    public RangeNotHonoredException(string message) : base(message) { }
}

public static class RetryPolicy
{
    private const int ErrorHandleDiskFull = 39;
    private const int ErrorDiskFull = 112;

    public static FailureKind Classify(Exception ex)
    {
        switch (ex)
        {
            case HttpStatusException h:
                int code = (int)h.StatusCode;
                if (code == 408 || code == 429 || code >= 500) return FailureKind.Transient;
                return FailureKind.Rejected;
            case RangeNotHonoredException:
                return FailureKind.Rejected;
            case BrowserRequiredException:
                return FailureKind.Fatal; // thử lại bao nhiêu lần cũng vậy
            case UnauthorizedAccessException:
                return FailureKind.Fatal;
            case IOException io when IsDiskFull(io):
                return FailureKind.Fatal;
            case HttpRequestException:
            case IOException:
            case SocketException:
            case TimeoutException:
            case OperationCanceledException:
                return FailureKind.Transient;
            default:
                return ex.InnerException != null ? Classify(ex.InnerException) : FailureKind.Transient;
        }
    }

    public static bool IsDiskFull(IOException io)
    {
        int win32 = io.HResult & 0xFFFF;
        return win32 == ErrorDiskFull || win32 == ErrorHandleDiskFull;
    }

    /// <summary>1, 2, 4, 8... nhân với baseDelay, tối đa maxDelay.</summary>
    public static TimeSpan GetDelay(int attempt, TimeSpan baseDelay, TimeSpan maxDelay)
    {
        if (attempt < 1) attempt = 1;
        double factor = Math.Pow(2, Math.Min(attempt - 1, 20));
        var delay = TimeSpan.FromTicks((long)Math.Min(baseDelay.Ticks * factor, maxDelay.Ticks));
        return delay;
    }

    public static string Describe(Exception ex) => ex switch
    {
        HttpStatusException h when (int)h.StatusCode is 401 or 403 or 410 =>
            $"Máy chủ từ chối ({(int)h.StatusCode}). Link có thể đã hết hạn: dùng \"Cập nhật link\" để dán link mới, phần đã tải được giữ nguyên.",
        HttpStatusException h when (int)h.StatusCode == 404 =>
            "Không tìm thấy tệp (404). Kiểm tra lại link hoặc dùng \"Cập nhật link\".",
        HttpStatusException h => h.Message,
        RangeNotHonoredException r => r.Message,
        BrowserRequiredException b => b.Message,
        IOException io when IsDiskFull(io) => "Ổ đĩa đã đầy. Giải phóng dung lượng rồi bấm Tiếp tục.",
        UnauthorizedAccessException => "Không có quyền ghi vào thư mục lưu.",
        OperationCanceledException => "Không nhận được dữ liệu trong thời gian chờ.",
        // Thông báo gốc của hệ điều hành theo ngôn ngữ máy và khó hiểu với người dùng.
        HttpRequestException or SocketException => "Mất kết nối tới máy chủ (mạng gián đoạn hoặc máy chủ tạm ngừng).",
        IOException => "Kết nối bị ngắt giữa chừng.",
        _ => ex.Message,
    };
}
