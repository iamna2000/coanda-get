using System.Buffers;
using System.Net.Http.Headers;
using Microsoft.Win32.SafeHandles;

namespace IdmFake.Core;

public sealed class EngineOptions
{
    public int Connections { get; set; } = 8;
    public int BufferSize { get; set; } = 64 * 1024;

    /// <summary>
    /// Mỗi kết nối gom dữ liệu tới cỡ này rồi mới ghi thẳng xuống đĩa (write-through).
    /// Lý do: trên HDD (đã đo ổ TOSHIBA HDWD320) 8 đoạn ghi rải 64 KB qua bộ đệm chỉ đạt ~20-34 MB/s, bộ đệm
    /// tồn 1,8 GB chưa ghi, và FlushToDisk trước mỗi lần lưu tiến độ không bao giờ xong vì dữ liệu mới
    /// liên tục đổ vào (tiến độ đứng 3 phút trong khi vẫn đang tải). Khối lớn giảm số lần ổ phải tìm vị trí.
    /// </summary>
    public int WriteBlockSize { get; set; } = 4 * 1024 * 1024;

    /// <summary>Không cắt đoạn nhỏ hơn mức này; phải lớn hơn BufferSize (xem SegmentPlanner.ClaimNext).</summary>
    public long MinSplitSize { get; set; } = 512 * 1024;

    /// <summary>Không nhận được byte nào trong khoảng này thì coi kết nối đã chết và mở lại.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Số lần liên tiếp máy chủ từ chối (403/404...) trước khi dừng và báo lỗi.</summary>
    public int MaxRejectedAttempts { get; set; } = 4;

    public TimeSpan CheckpointInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Đọc chỗ trống của ổ chứa thư mục lưu; thay được trong test.</summary>
    public Func<string, (DriveSpace Target, IReadOnlyList<DriveSpace> All)?> DiskSpaceProvider { get; set; } = DownloadEngine.DefaultDiskSpaceProvider;
}

/// <summary>
/// Tải một tệp bằng nhiều kết nối. Ghi thẳng xuống đĩa (write-through) vào tệp .idmpart theo vị trí byte;
/// vị trí của đoạn chỉ tăng sau khi lệnh ghi xong, nên sau mất điện/tắt app
/// tiến độ đã lưu không bao giờ vượt quá dữ liệu thực có trên đĩa.
/// </summary>
public sealed class DownloadEngine
{
    private readonly DownloadState _state;
    private readonly object _sync;
    private readonly HttpRequester _requester;
    private readonly SpeedLimiter _limiter;
    private readonly EngineOptions _options;
    private readonly Action<string> _saveState;
    private readonly Func<string, string, string> _reserveFileName;
    private readonly HashSet<SegmentState> _active = new();
    private SafeFileHandle? _file;
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _waitingWorkers;

    /// <summary>Thông báo cần giữ trên giao diện suốt lượt tải (vd. máy chủ không hỗ trợ tải tiếp).</summary>
    private string? _notice;

    /// <param name="sync">Khóa dùng chung với DownloadManager để bảo vệ _state.</param>
    /// <param name="saveState">Nhận JSON trạng thái (đã chụp trong khóa) để ghi xuống đĩa.</param>
    /// <param name="reserveFileName">(thư mục, tên đề xuất) -> tên không trùng tệp hay lượt tải khác.</param>
    public DownloadEngine(
        DownloadState state,
        object sync,
        HttpRequester requester,
        SpeedLimiter limiter,
        EngineOptions options,
        Action<string> saveState,
        Func<string, string, string> reserveFileName)
    {
        _state = state;
        _sync = sync;
        _requester = requester;
        _limiter = limiter;
        _options = options;
        _saveState = saveState;
        _reserveFileName = reserveFileName;
        if (options.MinSplitSize <= options.BufferSize)
            throw new ArgumentException("MinSplitSize phải lớn hơn BufferSize.");
        if (options.WriteBlockSize < options.BufferSize)
            throw new ArgumentException("WriteBlockSize không được nhỏ hơn BufferSize.");
    }

    public int ActiveConnections
    {
        get { lock (_sync) return _active.Count; }
    }

    /// <summary>Gọi khi mạng có lại để các kết nối đang chờ thử lại ngay.</summary>
    public void WakeRetries()
    {
        TaskCompletionSource old;
        lock (_sync)
        {
            old = _wake;
            _wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        old.TrySetResult();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        SetStatus(DownloadStatus.Connecting, "Đang kết nối...");
        var probe = await ProbeWithRetryAsync(ct).ConfigureAwait(false);
        PrepareSegments(probe);

        Directory.CreateDirectory(_state.SaveDirectory);
        EnsureEnoughDiskSpace();
        _file = File.OpenHandle(_state.PartPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous | FileOptions.WriteThrough);
        try
        {
            // Nhiều kết nối ghi ở xa đầu tệp: không sparse thì NTFS lấp số 0 trước, các đoạn sau đứng im (xem SparseFile).
            if (_state.SupportsRanges) SparseFile.TryMarkSparse(_file);
            if (_state.TotalSize > 0 && RandomAccess.GetLength(_file) != _state.TotalSize)
                RandomAccess.SetLength(_file, _state.TotalSize); // chỗ trống đã kiểm ở EnsureEnoughDiskSpace; tệp sparse không giữ chỗ trước

            SetStatus(DownloadStatus.Downloading, _notice);
            Checkpoint();

            using var workersCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var checkpointCts = new CancellationTokenSource();
            var checkpointLoop = CheckpointLoopAsync(checkpointCts.Token);

            int workerCount = _state.SupportsRanges ? Math.Max(1, _options.Connections) : 1;
            var workers = Enumerable.Range(0, workerCount).Select(_ => WorkerAsync(workersCts)).ToArray();
            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch
            {
                workersCts.Cancel();
                try { await Task.WhenAll(workers).ConfigureAwait(false); } catch { /* lỗi đầu tiên sẽ được ném lại bên dưới */ }
                var fatal = workers.Select(w => w.Exception?.InnerException).FirstOrDefault(e => e is DownloadFailedException);
                if (fatal != null && !ct.IsCancellationRequested) throw fatal;
                throw;
            }
            finally
            {
                checkpointCts.Cancel();
                await checkpointLoop.ConfigureAwait(false);
                Checkpoint();
            }

            bool done;
            lock (_sync) done = SegmentPlanner.AllDone(_state.Segments);
            if (!done)
                throw new DownloadFailedException("Các kết nối đã dừng nhưng tệp chưa tải đủ.");

            lock (_sync)
            {
                if (_state.TotalSize < 0) _state.TotalSize = _state.Downloaded;
            }
            RandomAccess.SetLength(_file, _state.TotalSize);
            RandomAccess.FlushToDisk(_file);
        }
        finally
        {
            _file.Dispose();
            _file = null;
        }

        FinishFile();
    }

    private void FinishFile()
    {
        string finalName;
        lock (_sync) finalName = _state.FileName;
        if (File.Exists(_state.FinalPath))
        {
            // Có tệp cùng tên xuất hiện trong lúc tải: không ghi đè, đổi sang tên mới.
            finalName = FileNameHelper.MakeUnique(finalName, n => File.Exists(Path.Combine(_state.SaveDirectory, n)));
            string oldPart = _state.PartPath;
            lock (_sync) _state.FileName = finalName;
            File.Move(oldPart, _state.FinalPath);
        }
        else
        {
            File.Move(_state.PartPath, _state.FinalPath);
        }
        lock (_sync)
        {
            _state.Status = DownloadStatus.Completed;
            _state.Message = null;
            _state.CompletedAt = DateTime.Now;
        }
        Checkpoint();
    }

    private async Task<ProbeResult> ProbeWithRetryAsync(CancellationToken ct)
    {
        int attempt = 0, rejected = 0;
        // Link thêm tay không có User-Agent thật của trình duyệt. Đã gặp: máy chủ Hetzner đóng kết nối
        // khi UA giả Chrome (chống bot), trang chia sẻ tệp lại chặn UA không phải trình duyệt.
        // Nên thử lần lượt, UA nào qua được thì lưu vào state để mọi kết nối sau dùng chung.
        bool autoAgent;
        lock (_sync) autoAgent = string.IsNullOrWhiteSpace(_state.UserAgent);
        int agentIndex = 0;
        if (autoAgent) SetUserAgent(HttpRequester.FallbackUserAgents[0]);
        while (true)
        {
            try
            {
                return await _requester.ProbeAsync(_state, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (autoAgent)
                {
                    agentIndex = (agentIndex + 1) % HttpRequester.FallbackUserAgents.Length;
                    SetUserAgent(HttpRequester.FallbackUserAgents[agentIndex]);
                }
                var kind = RetryPolicy.Classify(ex);
                if (kind == FailureKind.Fatal) throw new DownloadFailedException(RetryPolicy.Describe(ex), ex);
                if (kind == FailureKind.Rejected && ++rejected >= _options.MaxRejectedAttempts)
                    throw new DownloadFailedException(RetryPolicy.Describe(ex), ex);
                await WaitBeforeRetryAsync(++attempt, ex, ct).ConfigureAwait(false);
            }
        }
    }

    private void EnsureEnoughDiskSpace()
    {
        long total;
        lock (_sync) total = _state.TotalSize;
        if (total <= 0) return;
        // Tệp tạm đã cấp trước dung lượng ở lần chạy trước thì phần đó không cần thêm chỗ.
        long already = File.Exists(_state.PartPath) ? new FileInfo(_state.PartPath).Length : 0;
        var space = _options.DiskSpaceProvider(_state.SaveDirectory);
        if (space == null) return; // không đọc được ổ (vd. đường dẫn mạng): để hệ điều hành báo khi ghi
        string? problem = DiskSpace.CheckFits(total - already, space.Value.Target, space.Value.All);
        if (problem != null) throw new DownloadFailedException(problem);
    }

    private static (DriveSpace Target, IReadOnlyList<DriveSpace> All)? ReadDiskSpace(string directory)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrEmpty(root)) return null;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return null;
            return (new DriveSpace(drive.Name, drive.AvailableFreeSpace), DiskSpace.ReadyDrives());
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static Func<string, (DriveSpace Target, IReadOnlyList<DriveSpace> All)?> DefaultDiskSpaceProvider => ReadDiskSpace;

    private void SetUserAgent(string agent)
    {
        lock (_sync) _state.UserAgent = agent;
    }

    private void PrepareSegments(ProbeResult probe)
    {
        // Đặt tên ngoài khóa _sync: reserveFileName lấy khóa của DownloadManager,
        // mà DownloadManager lấy khóa của nó trước _sync, nên lồng ngược lại sẽ gây kẹt.
        bool needName;
        lock (_sync) needName = string.IsNullOrEmpty(_state.FileName);
        string? reservedName = needName ? _reserveFileName(_state.SaveDirectory, probe.SuggestedFileName) : null;

        lock (_sync)
        {
            bool resuming = _state.Segments.Count > 0 && _state.Downloaded > 0;
            if (resuming)
            {
                bool sizeChanged = _state.TotalSize > 0 && probe.TotalSize > 0 && probe.TotalSize != _state.TotalSize;
                bool etagChanged = _state.ETag != null && probe.ETag != null && _state.ETag != probe.ETag;
                if (sizeChanged || etagChanged)
                    throw new DownloadFailedException("Tệp trên máy chủ đã thay đổi so với lúc bắt đầu tải. Xóa mục này và tải lại từ đầu.");

                if (!probe.SupportsRanges)
                {
                    // Máy chủ không cho tải theo đoạn: bắt buộc tải lại từ byte 0.
                    _state.Segments = SegmentPlanner.CreateInitial(probe.TotalSize, 1, _options.MinSplitSize);
                    _notice = "Máy chủ không hỗ trợ tải tiếp, phải tải lại từ đầu.";
                }
            }

            if (reservedName != null)
                _state.FileName = reservedName;

            _state.SupportsRanges = probe.SupportsRanges;
            _state.TotalSize = probe.TotalSize;
            _state.ETag = probe.ETag ?? _state.ETag;
            _state.LastModified = probe.LastModified ?? _state.LastModified;

            if (_state.Segments.Count == 0 || (!resuming && !SegmentsMatchSize()))
            {
                int connections = probe.SupportsRanges ? _options.Connections : 1;
                _state.Segments = SegmentPlanner.CreateInitial(probe.TotalSize, connections, _options.MinSplitSize);
            }
        }
    }

    private bool SegmentsMatchSize()
    {
        if (_state.TotalSize < 0) return _state.Segments.Count == 1 && _state.Segments[0].End < 0;
        return _state.Segments.Count > 0 && _state.Segments[^1].End == _state.TotalSize - 1;
    }

    private async Task WorkerAsync(CancellationTokenSource workersCts)
    {
        var ct = workersCts.Token;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            SegmentState? segment;
            lock (_sync)
            {
                segment = SegmentPlanner.ClaimNext(_state.Segments, _active, _options.MinSplitSize, _state.SupportsRanges);
                if (segment == null) return;
                _active.Add(segment);
            }
            try
            {
                await DownloadSegmentAsync(segment, ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_sync) _active.Remove(segment);
            }
        }
    }

    private async Task DownloadSegmentAsync(SegmentState segment, CancellationToken ct)
    {
        int attempt = 0, rejected = 0;
        while (true)
        {
            lock (_sync)
            {
                if (segment.IsDone) return;
            }

            long before;
            lock (_sync) before = segment.Position;
            try
            {
                await FetchOnceAsync(segment, ct).ConfigureAwait(false);
                lock (_sync)
                {
                    if (segment.IsDone) return;
                }
                throw new IOException("Máy chủ đóng kết nối trước khi gửi đủ dữ liệu.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var kind = RetryPolicy.Classify(ex);
                if (kind == FailureKind.Fatal) throw new DownloadFailedException(RetryPolicy.Describe(ex), ex);

                bool progressed;
                lock (_sync) progressed = segment.Position > before;
                if (progressed) { attempt = 0; rejected = 0; }

                if (kind == FailureKind.Rejected && ++rejected >= _options.MaxRejectedAttempts)
                    throw new DownloadFailedException(RetryPolicy.Describe(ex), ex);

                if (!_state.SupportsRanges)
                {
                    lock (_sync) segment.Position = segment.Start;
                }
                await WaitBeforeRetryAsync(++attempt, ex, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task FetchOnceAsync(SegmentState segment, CancellationToken ct)
    {
        long position, end;
        lock (_sync)
        {
            position = segment.Position;
            end = segment.End;
        }

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(_options.IdleTimeout);

        RangeHeaderValue? range = _state.SupportsRanges ? new RangeHeaderValue(position, end < 0 ? null : end) : null;
        using var response = await _requester.SendAsync(_state, range, idle.Token).ConfigureAwait(false);
        HttpRequester.EnsureSuccess(response);

        if (_state.SupportsRanges)
        {
            if (response.StatusCode != System.Net.HttpStatusCode.PartialContent)
                throw new RangeNotHonoredException("Máy chủ không còn trả về đúng đoạn được yêu cầu (có thể link đã đổi).");
            var from = response.Content.Headers.ContentRange?.From;
            if (from != position)
                throw new RangeNotHonoredException($"Máy chủ trả đoạn bắt đầu tại {from}, cần {position}.");
        }

        SetDownloadingIfReconnected();

        await using var stream = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        int blockSize = _options.WriteBlockSize;
        byte[] block = ArrayPool<byte>.Shared.Rent(blockSize);
        int filled = 0;
        try
        {
            while (true)
            {
                idle.CancelAfter(_options.IdleTimeout);
                int read = await stream.ReadAsync(block.AsMemory(filled, Math.Min(_options.BufferSize, blockSize - filled)), idle.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    await WriteBlockAsync(segment, block, filled, ct).ConfigureAwait(false);
                    filled = 0;
                    lock (_sync)
                    {
                        if (segment.End < 0) segment.End = segment.Position - 1; // hết luồng = hết tệp khi không rõ kích thước
                    }
                    return;
                }

                // Thời gian chờ giới hạn tốc độ và ghi đĩa không được tính là kết nối "chết".
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                await _limiter.WaitAsync(read, ct).ConfigureAwait(false);
                filled += read;

                bool reachedEnd;
                lock (_sync)
                {
                    segment.Pending = filled;
                    reachedEnd = segment.End >= 0 && filled >= segment.End - segment.Position + 1;
                }
                if (filled < blockSize && !reachedEnd) continue;

                bool more = await WriteBlockAsync(segment, block, filled, ct).ConfigureAwait(false);
                filled = 0;
                if (!more) return;
            }
        }
        catch (Exception) when (filled > 0)
        {
            // Rớt mạng / tạm dừng giữa khối: ghi nốt phần đã nhận để lần sau không phải tải lại tới 4 MB mỗi đoạn.
            try { await WriteBlockAsync(segment, block, filled, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) when (_file == null || _file.IsClosed) { }
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(block);
        }
    }

    /// <returns>false khi đoạn đã đủ (hoặc vừa bị cắt ngắn cho kết nối khác) và kết nối nên dừng.</returns>
    private async Task<bool> WriteBlockAsync(SegmentState segment, byte[] block, int count, CancellationToken ct)
    {
        if (count == 0) { lock (_sync) segment.Pending = 0; return true; }
        long writeAt;
        int allowed;
        lock (_sync)
        {
            writeAt = segment.Position;
            // End có thể đã bị thu nhỏ trong lúc gom khối vì đoạn này vừa được cắt đôi cho kết nối khác:
            // chỉ ghi phần còn thuộc đoạn này, phần thừa do kết nối kia tự tải.
            allowed = segment.End < 0 ? count : (int)Math.Min(count, segment.End - segment.Position + 1);
        }
        if (allowed <= 0) { lock (_sync) segment.Pending = 0; return false; }

        try
        {
            await RandomAccess.WriteAsync(_file!, block.AsMemory(0, allowed), writeAt, ct).ConfigureAwait(false);
        }
        catch
        {
            lock (_sync) segment.Pending = 0; // khối không ghi được sẽ tải lại: cho phép cắt lại vùng này
            throw;
        }

        lock (_sync)
        {
            segment.Position += allowed;
            segment.Pending = 0;
            if (segment.IsDone) return false;
        }
        return allowed == count;
    }
    private async Task WaitBeforeRetryAsync(int attempt, Exception ex, CancellationToken ct)
    {
        var delay = RetryPolicy.GetDelay(attempt, _options.RetryBaseDelay, _options.RetryMaxDelay);
        if (ex is HttpStatusException { RetryAfter: { } ra } && ra > delay && ra < TimeSpan.FromMinutes(10))
            delay = ra;

        Task wake;
        lock (_sync)
        {
            wake = _wake.Task;
            _waitingWorkers++;
            _state.Message = $"{RetryPolicy.Describe(ex)} Thử lại sau {Math.Ceiling(delay.TotalSeconds)} giây...";
        }
        try
        {
            await Task.WhenAny(Task.Delay(delay, ct), wake).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        finally
        {
            lock (_sync) _waitingWorkers--;
        }
    }

    private void SetDownloadingIfReconnected()
    {
        lock (_sync)
        {
            if (_waitingWorkers == 0 && _state.Status == DownloadStatus.Downloading)
                _state.Message = _notice;
        }
    }

    private void SetStatus(DownloadStatus status, string? message)
    {
        lock (_sync)
        {
            _state.Status = status;
            _state.Message = message;
        }
    }

    private async Task CheckpointLoopAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(_options.CheckpointInterval, ct).ConfigureAwait(false);
                Checkpoint();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Tệp mở write-through và vị trí chỉ tăng sau khi lệnh ghi xong, nên ảnh chụp luôn nằm trong phần đã
    /// xuống đĩa. Không gọi FlushToDisk ở đây: trên HDD lệnh đó có thể chờ mãi khi dữ liệu mới vẫn đổ vào.
    /// </summary>
    private void Checkpoint()
    {
        string json;
        lock (_sync) json = StateStore.Serialize(_state);
        _saveState(json);
    }
}
