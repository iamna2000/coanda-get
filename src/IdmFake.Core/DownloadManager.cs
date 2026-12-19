using System.Net.NetworkInformation;

namespace IdmFake.Core;

/// <summary>Hàng đợi tải: giới hạn số tệp tải cùng lúc, lưu/khôi phục danh sách, tự tiếp tục khi mở lại app.</summary>
public sealed class DownloadManager : IDisposable
{
    private sealed class Item
    {
        public required DownloadState State { get; init; }
        public object Sync { get; } = new();
        public DownloadEngine? Engine { get; set; }
        public CancellationTokenSource? Cts { get; set; }
        public Task? Run { get; set; }

        /// <summary>Đang chuyển tệp tạm sang thư mục khác: không được chạy hay tiếp tục.</summary>
        public bool Moving { get; set; }
    }

    private readonly object _lock = new();
    private readonly List<Item> _items = new();
    private readonly StateStore _store;
    private readonly HttpRequester _requester;
    private readonly SpeedLimiter _limiter = new();
    private readonly Func<EngineOptions> _engineOptionsFactory;
    private ManagerSettings _settings;
    private bool _disposed;

    public DownloadManager(StateStore store, HttpClient? http = null, Func<EngineOptions>? engineOptionsFactory = null)
    {
        _store = store;
        _requester = new HttpRequester(http ?? HttpRequester.CreateClient());
        _engineOptionsFactory = engineOptionsFactory ?? (() => new EngineOptions());
        _settings = store.LoadSettings().Normalize();
        _limiter.BytesPerSecond = _settings.SpeedLimitKBps * 1024;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    public event Action? Changed;

    public ManagerSettings Settings
    {
        get { lock (_lock) return Clone(_settings); }
    }

    /// <summary>Nạp danh sách đã lưu. Mục đang tải lúc tắt app được xếp hàng tải tiếp.</summary>
    public void LoadSaved()
    {
        lock (_lock)
        {
            foreach (var state in _store.LoadDownloads())
            {
                if (_items.Any(i => i.State.Id == state.Id)) continue;
                if (state.Status is DownloadStatus.Downloading or DownloadStatus.Connecting)
                    state.Status = DownloadStatus.Queued;
                if (state.Status == DownloadStatus.Queued) state.Message = null;
                _items.Add(new Item { State = state });
            }
        }
        Pump();
    }

    public Guid Add(AddDownloadRequest request)
    {
        if (!Uri.TryCreate(request.Url?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Link phải bắt đầu bằng http:// hoặc https://");

        string dir;
        lock (_lock) dir = string.IsNullOrWhiteSpace(request.SaveDirectory) ? _settings.DefaultSaveDirectory : request.SaveDirectory!;

        var state = new DownloadState
        {
            Url = uri.AbsoluteUri,
            SaveDirectory = dir,
            Referer = request.Referer,
            Cookies = request.Cookies,
            UserAgent = request.UserAgent,
            Status = request.StartNow ? DownloadStatus.Queued : DownloadStatus.Paused,
        };
        var item = new Item { State = state };
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(request.FileName))
                state.FileName = ReserveFileNameLocked(dir, FileNameHelper.Sanitize(request.FileName));
            _items.Add(item);
        }
        Save(item);
        Pump();
        Changed?.Invoke();
        return state.Id;
    }

    public IReadOnlyList<DownloadSnapshot> GetSnapshots()
    {
        Item[] items;
        lock (_lock) items = _items.ToArray();
        var result = new List<DownloadSnapshot>(items.Length);
        foreach (var item in items)
        {
            int connections = item.Engine?.ActiveConnections ?? 0;
            lock (item.Sync)
            {
                var s = item.State;
                result.Add(new DownloadSnapshot(
                    s.Id, s.Url, s.FileName, s.SaveDirectory, s.TotalSize, s.Downloaded, s.Status, s.Message,
                    s.SupportsRanges, connections, s.Segments.Select(x => x.Clone()).ToArray(), s.AddedAt));
            }
        }
        return result;
    }

    public void Resume(Guid id)
    {
        var item = Find(id);
        if (item == null) return;
        lock (item.Sync)
        {
            if (!item.Moving && item.State.Status is DownloadStatus.Paused or DownloadStatus.Error)
            {
                item.State.Status = DownloadStatus.Queued;
                item.State.Message = null;
            }
        }
        Save(item);
        Pump();
        Changed?.Invoke();
    }

    public async Task PauseAsync(Guid id)
    {
        var item = Find(id);
        if (item == null) return;
        Task? run;
        CancellationTokenSource? cts;
        lock (item.Sync)
        {
            if (item.State.Status == DownloadStatus.Queued)
                item.State.Status = DownloadStatus.Paused;
            cts = item.Cts;
            run = item.Run;
        }
        // Hủy ngoài khóa: callback hủy có thể chạy đồng bộ ngay trên luồng này.
        cts?.Cancel();
        if (run != null) await run.ConfigureAwait(false);
        Save(item);
        Changed?.Invoke();
    }

    /// <summary>Xóa khỏi danh sách và xóa tệp tạm .idmpart. Tệp đã tải xong không bị xóa.</summary>
    public async Task RemoveAsync(Guid id)
    {
        var item = Find(id);
        if (item == null) return;
        Task? run;
        CancellationTokenSource? cts;
        lock (item.Sync)
        {
            cts = item.Cts;
            run = item.Run;
        }
        cts?.Cancel();
        if (run != null) await run.ConfigureAwait(false);
        lock (_lock) _items.Remove(item);
        _store.DeleteDownload(id);
        bool completed;
        lock (item.Sync) completed = item.State.Status == DownloadStatus.Completed;
        if (!completed && !string.IsNullOrEmpty(item.State.FileName))
        {
            try { File.Delete(item.State.PartPath); } catch (IOException) { }
        }
        Pump();
        Changed?.Invoke();
    }

    /// <summary>
    /// Thay link (vd. link có chữ ký đã hết hạn). Tiến độ giữ nguyên; lần kết nối sau
    /// engine kiểm tra kích thước/ETag, khác thì báo lỗi thay vì ghép nhầm dữ liệu.
    /// </summary>
    public async Task UpdateUrlAsync(Guid id, string newUrl)
    {
        if (!Uri.TryCreate(newUrl?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Link phải bắt đầu bằng http:// hoặc https://");
        var item = Find(id) ?? throw new ArgumentException("Không tìm thấy mục tải.");

        bool wasRunning;
        lock (item.Sync) wasRunning = item.Run != null || item.State.Status == DownloadStatus.Queued;
        await PauseAsync(id).ConfigureAwait(false);
        lock (item.Sync)
        {
            if (item.State.Status == DownloadStatus.Completed) return;
            // Cookie cũ thuộc về host cũ; giữ lại chỉ khi cùng host.
            if (!string.Equals(new Uri(item.State.Url).Host, uri.Host, StringComparison.OrdinalIgnoreCase))
                item.State.Cookies = null;
            item.State.Url = uri.AbsoluteUri;
            item.State.Message = null;
            item.State.Status = wasRunning || item.State.Status == DownloadStatus.Error ? DownloadStatus.Queued : DownloadStatus.Paused;
        }
        Save(item);
        Pump();
        Changed?.Invoke();
    }

    /// <summary>
    /// Đổi thư mục lưu của mục chưa tải xong và chuyển luôn phần đã tải (.idmpart) sang đó,
    /// không phải tải lại. Lý do có: tệp 195 GB đặt ở ổ C còn 35,8 GB trước đây buộc phải xóa và thêm lại.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thông báo cho người dùng (không đủ chỗ, đã xong...).</exception>
    public async Task ChangeSaveDirectoryAsync(Guid id, string newDirectory)
    {
        if (string.IsNullOrWhiteSpace(newDirectory)) throw new ArgumentException("Hãy chọn thư mục lưu.");
        string target = Path.GetFullPath(newDirectory.Trim());
        var item = Find(id) ?? throw new ArgumentException("Không tìm thấy mục tải.");

        lock (item.Sync)
        {
            if (item.State.Status == DownloadStatus.Completed)
                throw new InvalidOperationException("Mục này đã tải xong. Dùng \"Mở thư mục\" rồi tự chuyển tệp.");
            if (item.Moving)
                throw new InvalidOperationException("Mục này đang được chuyển thư mục.");
            if (string.Equals(Path.GetFullPath(item.State.SaveDirectory), target, StringComparison.OrdinalIgnoreCase))
                return;
            item.Moving = true;
        }

        try
        {
            bool wasRunning;
            lock (item.Sync) wasRunning = item.Run != null || item.State.Status == DownloadStatus.Queued;
            await PauseAsync(id).ConfigureAwait(false);

            string fileName;
            string? oldPart;
            long total;
            lock (item.Sync)
            {
                fileName = item.State.FileName;
                oldPart = string.IsNullOrEmpty(fileName) ? null : item.State.PartPath;
                total = item.State.TotalSize;
            }
            long partLength = oldPart != null && File.Exists(oldPart) ? new FileInfo(oldPart).Length : 0;

            Directory.CreateDirectory(target);
            EnsureFitsAfterMove(target, oldPart, total, partLength);

            string newName = string.IsNullOrEmpty(fileName) ? "" : ReserveFileName(target, fileName, except: item);
            if (partLength > 0 || (oldPart != null && File.Exists(oldPart)))
            {
                SetMessage(item, $"Đang chuyển phần đã tải ({Formatting.Size(partLength)}) sang {target}...");
                string newPart = Path.Combine(target, newName + ".idmpart");
                // Khác ổ thì là sao chép rồi xóa, có thể mất vài phút với tệp lớn: không chặn luồng gọi.
                await Task.Run(() => File.Move(oldPart!, newPart)).ConfigureAwait(false);
            }

            lock (item.Sync)
            {
                item.State.SaveDirectory = target;
                item.State.FileName = newName;
                item.State.Message = null;
                item.State.Status = wasRunning || item.State.Status == DownloadStatus.Error ? DownloadStatus.Queued : DownloadStatus.Paused;
            }
        }
        catch
        {
            SetMessage(item, null);
            throw;
        }
        finally
        {
            lock (item.Sync) item.Moving = false;
            Save(item);
            Pump();
            Changed?.Invoke();
        }
    }

    private void EnsureFitsAfterMove(string target, string? oldPart, long total, long partLength)
    {
        var provider = _engineOptionsFactory().DiskSpaceProvider;
        var space = provider(target);
        if (space == null) return;
        // Cùng ổ thì chỉ đổi tên, phần đã tải không chiếm thêm chỗ. Xác định ổ bằng cùng nguồn với số chỗ trống.
        var oldSpace = oldPart != null ? provider(Path.GetDirectoryName(oldPart)!) : null;
        bool sameDrive = oldSpace != null && string.Equals(oldSpace.Value.Target.Name, space.Value.Target.Name, StringComparison.OrdinalIgnoreCase);
        long needed = total > 0 ? (sameDrive ? total - partLength : total) : (sameDrive ? 0 : partLength);
        string? problem = DiskSpace.CheckFits(needed, space.Value.Target, space.Value.All);
        if (problem != null) throw new InvalidOperationException(problem);
    }

    private void SetMessage(Item item, string? message)
    {
        lock (item.Sync) item.State.Message = message;
        Changed?.Invoke();
    }

    public void ApplySettings(ManagerSettings settings)
    {
        settings = Clone(settings).Normalize();
        lock (_lock) _settings = settings;
        _limiter.BytesPerSecond = settings.SpeedLimitKBps * 1024;
        _store.SaveSettings(settings);
        Pump();
        Changed?.Invoke();
    }

    /// <summary>
    /// Dừng mọi lượt tải và lưu tiến độ; dùng khi đóng app. Mục đang tải được lưu lại
    /// là "Đang chờ" để lần mở app sau tự tải tiếp, chỉ mục người dùng tự dừng mới giữ "Tạm dừng".
    /// </summary>
    public async Task ShutdownAsync()
    {
        Item[] items;
        lock (_lock)
        {
            _disposed = true;
            items = _items.ToArray();
        }
        var runs = new List<Task>();
        var toCancel = new List<CancellationTokenSource>();
        var interrupted = new List<Item>();
        foreach (var item in items)
        {
            lock (item.Sync)
            {
                if (item.Cts != null) toCancel.Add(item.Cts);
                if (item.Run != null)
                {
                    runs.Add(item.Run);
                    interrupted.Add(item);
                }
            }
        }
        foreach (var cts in toCancel) cts.Cancel();
        await Task.WhenAll(runs).ConfigureAwait(false);
        foreach (var item in interrupted)
        {
            lock (item.Sync)
            {
                if (item.State.Status == DownloadStatus.Paused) item.State.Status = DownloadStatus.Queued;
            }
            Save(item);
        }
    }

    public void Dispose()
    {
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        lock (_lock) _disposed = true;
    }

    private void Pump()
    {
        var toStart = new List<Item>();
        lock (_lock)
        {
            if (_disposed) return;
            int running = _items.Count(i => i.Run != null);
            foreach (var item in _items)
            {
                if (running >= _settings.MaxConcurrentDownloads) break;
                bool queued;
                lock (item.Sync) queued = item.Run == null && !item.Moving && item.State.Status == DownloadStatus.Queued;
                if (!queued) continue;
                toStart.Add(item);
                running++;
                lock (item.Sync)
                {
                    item.State.Status = DownloadStatus.Connecting;
                    item.Cts = new CancellationTokenSource();
                    var options = _engineOptionsFactory();
                    options.Connections = _settings.ConnectionsPerDownload;
                    item.Engine = new DownloadEngine(item.State, item.Sync, _requester, _limiter, options,
                        json => _store.SaveDownload(item.State.Id, json), ReserveFileName);
                    // Gán Run trong khóa _lock để lượt Pump khác đếm đúng số đang chạy.
                    item.Run = RunItemAsync(item, item.Engine, item.Cts.Token);
                }
            }
        }
        if (toStart.Count > 0) Changed?.Invoke();
    }

    private async Task RunItemAsync(Item item, DownloadEngine engine, CancellationToken ct)
    {
        await Task.Yield();
        try
        {
            await engine.RunAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (item.Sync)
            {
                item.State.Status = DownloadStatus.Paused;
                item.State.Message = null;
            }
        }
        catch (Exception ex)
        {
            lock (item.Sync)
            {
                item.State.Status = DownloadStatus.Error;
                item.State.Message = ex is DownloadFailedException ? ex.Message : RetryPolicy.Describe(ex);
            }
        }
        finally
        {
            lock (item.Sync)
            {
                item.Run = null;
                item.Engine = null;
                // Không Dispose: nơi khác có thể vừa lấy Cts ra để Cancel; CTS không hẹn giờ thì GC tự dọn.
                item.Cts = null;
            }
            bool stillListed;
            lock (_lock) stillListed = _items.Contains(item);
            if (stillListed) Save(item);
            Pump();
            Changed?.Invoke();
        }
    }

    private string ReserveFileName(string directory, string suggested) => ReserveFileName(directory, suggested, except: null);

    private string ReserveFileName(string directory, string suggested, Item? except)
    {
        lock (_lock) return ReserveFileNameLocked(directory, suggested, except);
    }

    private string ReserveFileNameLocked(string directory, string suggested, Item? except = null)
    {
        return FileNameHelper.MakeUnique(suggested, name =>
        {
            string full = Path.Combine(directory, name);
            if (File.Exists(full) || File.Exists(full + ".idmpart")) return true;
            return _items.Any(i => i != except &&
                string.Equals(i.State.FileName, name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFullPath(i.State.SaveDirectory), Path.GetFullPath(directory), StringComparison.OrdinalIgnoreCase));
        });
    }

    private void Save(Item item)
    {
        string json;
        lock (item.Sync) json = StateStore.Serialize(item.State);
        _store.SaveDownload(item.State.Id, json);
    }

    private Item? Find(Guid id)
    {
        lock (_lock) return _items.FirstOrDefault(i => i.State.Id == id);
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable) return;
        Item[] items;
        lock (_lock) items = _items.ToArray();
        foreach (var item in items) item.Engine?.WakeRetries();
    }

    private static ManagerSettings Clone(ManagerSettings s) => new()
    {
        MaxConcurrentDownloads = s.MaxConcurrentDownloads,
        ConnectionsPerDownload = s.ConnectionsPerDownload,
        SpeedLimitKBps = s.SpeedLimitKBps,
        DefaultSaveDirectory = s.DefaultSaveDirectory,
        CheckForUpdates = s.CheckForUpdates,
    };
}
