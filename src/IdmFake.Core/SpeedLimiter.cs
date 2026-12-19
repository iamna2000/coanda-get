using System.Diagnostics;

namespace IdmFake.Core;

/// <summary>
/// Giới hạn băng thông chung cho mọi kết nối (token bucket, cho phép nợ token).
/// Khi chờ ở đây, kết nối ngừng đọc socket nên TCP tự hãm phía máy chủ.
/// </summary>
public sealed class SpeedLimiter
{
    private readonly object _lock = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _bytesPerSecond;
    private double _tokens;
    private double _lastSeconds;

    public SpeedLimiter(long bytesPerSecond = 0) => BytesPerSecond = bytesPerSecond;

    /// <summary>0 hoặc âm = không giới hạn.</summary>
    public long BytesPerSecond
    {
        get { lock (_lock) return _bytesPerSecond; }
        set
        {
            lock (_lock)
            {
                _bytesPerSecond = Math.Max(0, value);
                _tokens = _bytesPerSecond;
                _lastSeconds = _clock.Elapsed.TotalSeconds;
            }
        }
    }

    public ValueTask WaitAsync(int bytes, CancellationToken ct)
    {
        double delaySeconds;
        lock (_lock)
        {
            if (_bytesPerSecond <= 0) return ValueTask.CompletedTask;
            double now = _clock.Elapsed.TotalSeconds;
            // Dung lượng xô = 1 giây băng thông: đủ êm mà không cho bùng nổ lâu.
            _tokens = Math.Min(_bytesPerSecond, _tokens + (now - _lastSeconds) * _bytesPerSecond);
            _lastSeconds = now;
            _tokens -= bytes;
            if (_tokens >= 0) return ValueTask.CompletedTask;
            delaySeconds = -_tokens / _bytesPerSecond;
        }
        return new ValueTask(Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct));
    }
}
