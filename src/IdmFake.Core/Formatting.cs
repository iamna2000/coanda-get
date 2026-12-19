using System.Globalization;

namespace IdmFake.Core;

public static class Formatting
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB" };

    public static string Size(long bytes)
    {
        if (bytes < 0) return "Không rõ";
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        string format = unit == 0 ? "0" : value < 10 ? "0.00" : value < 100 ? "0.0" : "0";
        return value.ToString(format, CultureInfo.InvariantCulture) + " " + Units[unit];
    }

    public static string Speed(double bytesPerSecond) => bytesPerSecond <= 0 ? "" : Size((long)bytesPerSecond) + "/s";

    public static string Duration(TimeSpan? span)
    {
        if (span == null) return "";
        var t = span.Value;
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays} ngày {t.Hours} giờ";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours} giờ {t.Minutes} phút";
        if (t.TotalMinutes >= 1) return $"{t.Minutes} phút {t.Seconds} giây";
        return $"{Math.Max(0, t.Seconds)} giây";
    }

    /// <summary>
    /// Thời gian còn lại; rỗng khi tốc độ quá thấp. Tốc độ tiến dần về 0 lúc mất mạng
    /// từng làm phép chia ra số quá lớn cho TimeSpan và làm sập app.
    /// </summary>
    public static string Eta(long remainingBytes, double bytesPerSecond)
    {
        if (remainingBytes <= 0 || bytesPerSecond < 1) return "";
        double seconds = remainingBytes / bytesPerSecond;
        if (seconds > TimeSpan.FromDays(30).TotalSeconds) return "";
        return Duration(TimeSpan.FromSeconds(seconds));
    }

    /// <summary>Ô không có dữ liệu: ghi rõ thay vì để trống, để người dùng không tưởng app hiển thị lỗi.</summary>
    public const string Empty = "—";

    /// <summary>
    /// Chữ cột tiến độ. Biết kích thước thì luôn ghi %; không biết (máy chủ không báo) thì ghi số byte
    /// đã tải, vì đó là thông tin duy nhất có; chưa tải byte nào thì ghi Empty thay cho "0 B".
    /// </summary>
    public static string ProgressText(long totalSize, long downloaded, DownloadStatus status)
    {
        if (status == DownloadStatus.Completed) return "100%";
        if (totalSize > 0)
        {
            double pct = Math.Min(100, downloaded * 100.0 / totalSize);
            return pct.ToString("0.0", CultureInfo.InvariantCulture) + "%";
        }
        return downloaded > 0 ? Size(downloaded) : Empty;
    }

    /// <summary>Dòng lý do hiện ngay dưới tên tệp khi lỗi: chỉ câu đầu, phần còn lại xem ở bảng chi tiết.</summary>
    public static string ErrorSummary(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "";
        string text = message.Trim();
        int end = text.IndexOfAny(new[] { '.', '\n' });
        return end > 0 ? text[..end] : text;
    }

    public static string Status(DownloadStatus status) => status switch
    {
        DownloadStatus.Queued => "Đang chờ",
        DownloadStatus.Connecting => "Đang kết nối",
        DownloadStatus.Downloading => "Đang tải",
        DownloadStatus.Paused => "Tạm dừng",
        DownloadStatus.Completed => "Hoàn tất",
        DownloadStatus.Error => "Lỗi",
        _ => status.ToString(),
    };
}

/// <summary>Tốc độ trung bình trượt; tránh con số nhảy loạn khi mạng chập chờn.</summary>
public sealed class SpeedMeter
{
    private readonly double _smoothing;
    private long _lastBytes = -1;
    private double _lastSeconds;
    private double _lastProgressSeconds;

    public const double StallSeconds = 2;

    public SpeedMeter(double smoothing = 0.3) => _smoothing = smoothing;

    public double BytesPerSecond { get; private set; }

    public double Sample(long totalBytes, double nowSeconds)
    {
        if (_lastBytes < 0 || totalBytes < _lastBytes)
        {
            _lastBytes = totalBytes;
            _lastSeconds = nowSeconds;
            _lastProgressSeconds = nowSeconds;
            BytesPerSecond = 0;
            return 0;
        }
        double elapsed = nowSeconds - _lastSeconds;
        if (elapsed <= 0) return BytesPerSecond;
        double instant = (totalBytes - _lastBytes) / elapsed;
        if (instant > 0) _lastProgressSeconds = nowSeconds;
        // Đứng quá StallSeconds (mất mạng) thì báo 0 hẳn; nếu chỉ giảm dần, tốc độ tiến sát 0
        // mà không bằng 0 và thời gian còn lại thành vô lý. Một nhịp trống ngắn thì vẫn làm mượt.
        if (instant <= 0 && nowSeconds - _lastProgressSeconds >= StallSeconds)
            BytesPerSecond = 0;
        else
            BytesPerSecond = BytesPerSecond <= 0 ? instant : BytesPerSecond + _smoothing * (instant - BytesPerSecond);
        _lastBytes = totalBytes;
        _lastSeconds = nowSeconds;
        return BytesPerSecond;
    }

    public void Reset()
    {
        _lastBytes = -1;
        BytesPerSecond = 0;
    }
}
