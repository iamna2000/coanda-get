using System.IO;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using IdmFake.Core;

namespace IdmFake.App;

public sealed class DownloadRowViewModel : INotifyPropertyChanged
{
    private readonly SpeedMeter _meter = new();
    private string _fileName = "";
    private string _sizeText = "";
    private double _progress;
    private string _progressText = "";
    private string _speedText = "";
    private string _etaText = "";
    private DownloadStatus _status;
    private string _statusText = "";
    private string? _message;
    private string _errorNote = "";
    private string _url = "";
    private string _saveDirectory = "";
    private string _connectionsText = "";
    private long _totalSize = -1;
    private IReadOnlyList<SegmentState> _segments = Array.Empty<SegmentState>();

    public DownloadRowViewModel(Guid id) => Id = id;

    public event PropertyChangedEventHandler? PropertyChanged;

    public Guid Id { get; }
    public double SpeedBytesPerSecond => _meter.BytesPerSecond;

    public string FileName { get => _fileName; private set => Set(ref _fileName, value); }
    public string SizeText { get => _sizeText; private set => Set(ref _sizeText, value); }
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public string ProgressText { get => _progressText; private set => Set(ref _progressText, value); }
    public string SpeedText { get => _speedText; private set => Set(ref _speedText, value); }
    public string EtaText { get => _etaText; private set => Set(ref _etaText, value); }
    public DownloadStatus Status { get => _status; private set => Set(ref _status, value); }
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public string? Message { get => _message; private set => Set(ref _message, value); }
    /// <summary>Lý do lỗi ngắn hiện ngay trên dòng; rỗng khi không lỗi.</summary>
    public string ErrorNote { get => _errorNote; private set => Set(ref _errorNote, value); }
    public string Url { get => _url; private set => Set(ref _url, value); }
    public string SaveDirectory { get => _saveDirectory; private set => Set(ref _saveDirectory, value); }
    public string ConnectionsText { get => _connectionsText; private set => Set(ref _connectionsText, value); }
    public long TotalSize { get => _totalSize; private set => Set(ref _totalSize, value); }
    public IReadOnlyList<SegmentState> Segments { get => _segments; private set => _segments = value; }
    public string FullPath => Path.Combine(SaveDirectory, FileName);

    /// <summary>Cập nhật từ ảnh chụp; chỉ báo thay đổi cho thuộc tính thật sự đổi giá trị.</summary>
    public void Update(DownloadSnapshot s, double nowSeconds)
    {
        bool running = s.Status is DownloadStatus.Downloading or DownloadStatus.Connecting;
        double speed = running ? _meter.Sample(s.Downloaded, nowSeconds) : 0;
        if (!running) _meter.Reset();

        FileName = string.IsNullOrEmpty(s.FileName) ? FileNameFromUrl(s.Url) : s.FileName;
        // Chưa kết nối lần nào thì chưa biết kích thước: để trống thay vì "Không rõ".
        SizeText = s.TotalSize > 0 ? Formatting.Size(s.TotalSize) : Formatting.Empty;
        double pct = s.TotalSize > 0 ? Math.Min(100, s.Downloaded * 100.0 / s.TotalSize) : (s.Status == DownloadStatus.Completed ? 100 : 0);
        Progress = Math.Round(pct, 1);
        ProgressText = Formatting.ProgressText(s.TotalSize, s.Downloaded, s.Status);
        string speedText = running ? Formatting.Speed(speed) : "";
        SpeedText = speedText.Length > 0 ? speedText : Formatting.Empty;
        string eta = running && s.TotalSize > 0 ? Formatting.Eta(s.TotalSize - s.Downloaded, speed) : "";
        EtaText = eta.Length > 0 ? eta : Formatting.Empty;
        Status = s.Status;
        bool waitingForNetwork = s.Status == DownloadStatus.Downloading && speed <= 0 && !string.IsNullOrEmpty(s.Message);
        StatusText = waitingForNetwork ? "Chờ kết nối lại" : Formatting.Status(s.Status);
        Message = s.Message;
        ErrorNote = s.Status == DownloadStatus.Error ? Formatting.ErrorSummary(s.Message) : "";
        Url = s.Url;
        SaveDirectory = s.SaveDirectory;
        ConnectionsText = s.Status == DownloadStatus.Downloading ? $"{s.ActiveConnections} kết nối" : "";
        TotalSize = s.TotalSize;

        if (!SameSegments(_segments, s.Segments))
        {
            Segments = s.Segments;
            OnPropertyChanged(nameof(Segments));
        }
    }

    private static bool SameSegments(IReadOnlyList<SegmentState> a, IReadOnlyList<SegmentState> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Start != b[i].Start || a[i].End != b[i].End || a[i].Position != b[i].Position) return false;
        }
        return true;
    }

    private static string FileNameFromUrl(string url)
    {
        try { return FileNameHelper.FromResponse(null, new Uri(url)); }
        catch (UriFormatException) { return url; }
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnPropertyChanged(name);
    }

    private void OnPropertyChanged(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
