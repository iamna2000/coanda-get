using System.Text.Json.Serialization;

namespace IdmFake.Core;

public enum DownloadStatus
{
    Queued,
    Connecting,
    Downloading,
    Paused,
    Completed,
    Error,
}

/// <summary>
/// Một đoạn byte [Start, End] của tệp, do một kết nối tải. Position là byte kế tiếp cần ghi.
/// End = -1 khi chưa biết kích thước (máy chủ không báo), lúc đó đọc tới hết luồng.
/// </summary>
public sealed class SegmentState
{
    public long Start { get; set; }
    public long End { get; set; }
    public long Position { get; set; }

    [JsonIgnore]
    public bool IsDone => End >= 0 && Position > End;

    /// <summary>Byte đã nhận về nhưng còn gom trong bộ nhớ, chưa ghi xuống đĩa (không lưu vào tệp tiến độ).</summary>
    [JsonIgnore]
    public long Pending { get; set; }

    [JsonIgnore]
    public long Remaining => End < 0 ? -1 : Math.Max(0, End - Position + 1);

    /// <summary>Phần chưa có ai nhận về: dùng để chọn điểm cắt đôi mà không bỏ phí dữ liệu đang gom.</summary>
    [JsonIgnore]
    public long Unreceived => End < 0 ? -1 : Math.Max(0, End - Position - Pending + 1);

    [JsonIgnore]
    public long Downloaded => Position - Start;

    public SegmentState Clone() => new() { Start = Start, End = End, Position = Position };
}

/// <summary>Toàn bộ trạng thái một lượt tải, được lưu xuống đĩa để tải tiếp sau khi tắt app.</summary>
public sealed class DownloadState
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Url { get; set; } = "";
    public string? Referer { get; set; }
    public string? Cookies { get; set; }
    public string? UserAgent { get; set; }
    public string SaveDirectory { get; set; } = "";

    /// <summary>Rỗng cho tới lần dò máy chủ đầu tiên (khi đó tên tệp mới được chốt).</summary>
    public string FileName { get; set; } = "";

    public long TotalSize { get; set; } = -1;
    public bool SupportsRanges { get; set; }
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public List<SegmentState> Segments { get; set; } = new();
    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;
    public string? Message { get; set; }
    public DateTime AddedAt { get; set; } = DateTime.Now;
    public DateTime? CompletedAt { get; set; }

    [JsonIgnore]
    public long Downloaded => Segments.Sum(s => s.Downloaded);

    [JsonIgnore]
    public string FinalPath => Path.Combine(SaveDirectory, FileName);

    [JsonIgnore]
    public string PartPath => FinalPath + ".idmpart";
}

public sealed class AddDownloadRequest
{
    public string Url { get; set; } = "";
    public string? SaveDirectory { get; set; }
    public string? FileName { get; set; }
    public string? Referer { get; set; }
    public string? Cookies { get; set; }
    public string? UserAgent { get; set; }
    public bool StartNow { get; set; } = true;
}

/// <summary>Ảnh chụp bất biến để giao diện đọc mà không cần khóa.</summary>
public sealed record DownloadSnapshot(
    Guid Id,
    string Url,
    string FileName,
    string SaveDirectory,
    long TotalSize,
    long Downloaded,
    DownloadStatus Status,
    string? Message,
    bool SupportsRanges,
    int ActiveConnections,
    IReadOnlyList<SegmentState> Segments,
    DateTime AddedAt);

public sealed class DownloadFailedException : Exception
{
    public DownloadFailedException(string message, Exception? inner = null) : base(message, inner) { }
}
