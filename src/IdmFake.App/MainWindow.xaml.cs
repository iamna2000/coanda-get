using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using IdmFake.Core;

namespace IdmFake.App;

public partial class MainWindow : Window
{
    public static readonly RoutedUICommand AddCommand = new("Thêm link", nameof(AddCommand), typeof(MainWindow));
    public static readonly RoutedUICommand ResumeCommand = new("Tiếp tục", nameof(ResumeCommand), typeof(MainWindow));
    public static readonly RoutedUICommand PauseCommand = new("Tạm dừng", nameof(PauseCommand), typeof(MainWindow));
    public static readonly RoutedUICommand RemoveCommand = new("Xóa", nameof(RemoveCommand), typeof(MainWindow));
    public static readonly RoutedUICommand RefreshLinkCommand = new("Cập nhật link", nameof(RefreshLinkCommand), typeof(MainWindow));
    public static readonly RoutedUICommand OpenFolderCommand = new("Mở thư mục", nameof(OpenFolderCommand), typeof(MainWindow));
    public static readonly RoutedUICommand ChangeFolderCommand = new("Đổi thư mục lưu", nameof(ChangeFolderCommand), typeof(MainWindow));
    public static readonly RoutedUICommand CopyLinkCommand = new("Sao chép link", nameof(CopyLinkCommand), typeof(MainWindow));
    public static readonly RoutedUICommand SettingsCommand = new("Cài đặt", nameof(SettingsCommand), typeof(MainWindow));

    private readonly DownloadManager _manager;
    private readonly UpdateController _updates;
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<Guid, DownloadRowViewModel> _rowsById = new();
    private BrowserBridgeServer? _bridge;
    private bool _closingSaved;

    public MainWindow(DownloadManager manager, UpdateController updates)
    {
        _manager = manager;
        _updates = updates;
        InitializeComponent();
        _updates.Changed += () => Dispatcher.BeginInvoke(ShowUpdateBanner);
        // 500 ms đủ mượt cho tốc độ/tiến độ mà không tốn CPU khi tải nhiều tệp.
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => RefreshRows(), Dispatcher);
        _manager.Changed += () => Dispatcher.BeginInvoke(RefreshRows);
        StateChanged += (_, _) =>
        {
            // Thu nhỏ thì dừng cập nhật giao diện; tải vẫn chạy nền.
            if (WindowState == WindowState.Minimized) _timer.Stop();
            else { _timer.Start(); RefreshRows(); }
        };
        Loaded += (_, _) =>
        {
            StartBridge();
            RefreshRows();
            _timer.Start();
        };
    }

    public ObservableCollection<DownloadRowViewModel> Rows { get; } = new();

    // WPF hỏi CanExecute ngay khi đang nạp XAML, lúc Grid còn null.
    private IList<DownloadRowViewModel> Selected =>
        Grid?.SelectedItems.Cast<DownloadRowViewModel>().ToList() ?? new List<DownloadRowViewModel>();

    private DownloadRowViewModel? SingleSelected => Grid?.SelectedItems.Count == 1 ? (DownloadRowViewModel)Grid.SelectedItem : null;

    private void StartBridge()
    {
        try
        {
            _bridge = new BrowserBridgeServer(BrowserBridgeServer.DefaultPort, OnBrowserRequest);
            _bridge.Start();
            BridgeStatus.Text = $"Tiện ích trình duyệt: đang nhận link (cổng {BrowserBridgeServer.DefaultPort})";
        }
        catch (HttpListenerException ex)
        {
            _bridge = null;
            BridgeStatus.Text = $"Tiện ích trình duyệt: không mở được cổng {BrowserBridgeServer.DefaultPort} ({ex.Message})";
            BridgeStatus.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
        }
    }

    private Task OnBrowserRequest(BridgeDownloadRequest request)
    {
        // Gọi từ luồng của máy chủ HTTP; lỗi link sai sẽ thành phản hồi 400 cho tiện ích.
        _manager.Add(new AddDownloadRequest
        {
            Url = request.Url!,
            Referer = request.Referer,
            Cookies = request.Cookies,
            UserAgent = request.UserAgent,
            FileName = request.FileName,
            StartNow = true,
        });
        Dispatcher.BeginInvoke(() =>
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        });
        return Task.CompletedTask;
    }

    private void RefreshRows()
    {
        var snapshots = _manager.GetSnapshots();
        double now = _clock.Elapsed.TotalSeconds;
        var seen = new HashSet<Guid>();
        foreach (var s in snapshots)
        {
            seen.Add(s.Id);
            if (!_rowsById.TryGetValue(s.Id, out var row))
            {
                row = new DownloadRowViewModel(s.Id);
                _rowsById[s.Id] = row;
                Rows.Add(row);
            }
            row.Update(s, now);
        }
        foreach (var gone in _rowsById.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            Rows.Remove(_rowsById[gone]);
            _rowsById.Remove(gone);
        }

        EmptyState.Visibility = Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        int active = snapshots.Count(s => s.Status is DownloadStatus.Downloading or DownloadStatus.Connecting);
        int queued = snapshots.Count(s => s.Status == DownloadStatus.Queued);
        double totalSpeed = Rows.Sum(r => r.SpeedBytesPerSecond);
        var settings = _manager.Settings;
        string limit = settings.SpeedLimitKBps > 0 ? $"   Giới hạn: {Formatting.Size(settings.SpeedLimitKBps * 1024)}/s" : "";
        string summary = $"Đang tải: {active}   Đang chờ: {queued}   Tổng tốc độ: {(totalSpeed > 0 ? Formatting.Speed(totalSpeed) : "0 B/s")}{limit}";
        if (SummaryText.Text != summary) SummaryText.Text = summary;

        UpdateDetails();
        CommandManager.InvalidateRequerySuggested();
    }

    private void UpdateDetails()
    {
        if (Grid == null || DetailsPanel == null) return; // sự kiện chọn có thể đến khi XAML chưa nạp xong
        var items = Grid.SelectedItems;
        // Nút thao tác trên mục chỉ hiện khi có mục được chọn: thanh công cụ không còn đầy nút mờ.
        var actions = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (RowActions.Visibility != actions) RowActions.Visibility = actions;
        var hint = items.Count == 0 && Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (SelectHint.Visibility != hint) SelectHint.Visibility = hint;
        if (items.Count != 1)
        {
            DetailsPanel.Visibility = Visibility.Collapsed;
            return;
        }
        var row = (DownloadRowViewModel)items[0]!;
        DetailsPanel.Visibility = Visibility.Visible;
        if (DetailUrl.Text != row.Url)
        {
            DetailUrl.Text = row.Url;
            DetailUrl.ToolTip = row.Url;
        }
        bool complete = row.Status == DownloadStatus.Completed;
        if (DetailSegments.IsComplete != complete) DetailSegments.IsComplete = complete;
        string path = string.IsNullOrEmpty(row.FileName) ? row.SaveDirectory : row.FullPath;
        if (DetailPath.Text != path) DetailPath.Text = path;
        if (!ReferenceEquals(DetailSegments.Segments, row.Segments)) DetailSegments.Segments = row.Segments;
        if (DetailSegments.TotalSize != row.TotalSize) DetailSegments.TotalSize = row.TotalSize;
        if (DetailConnections.Text != row.ConnectionsText) DetailConnections.Text = row.ConnectionsText;

        string? message = row.Message;
        DetailMessage.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        if (DetailMessage.Text != (message ?? "")) DetailMessage.Text = message ?? "";
        DetailMessage.Foreground = (System.Windows.Media.Brush)FindResource(row.Status == DownloadStatus.Error ? "DangerBrush" : "WarningBrush");
    }

    private void OnSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => UpdateDetails();

    private void OnGridKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && RemoveCommand.CanExecute(null, this))
        {
            RemoveCommand.Execute(null, this);
            e.Handled = true;
        }
    }

    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Grid.SelectedItems.Count == 1) OpenFolder((DownloadRowViewModel)Grid.SelectedItem);
    }

    private void OnAdd(object sender, ExecutedRoutedEventArgs e)
    {
        var dialog = new AddDownloadWindow(_manager.Settings.DefaultSaveDirectory) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        foreach (var request in dialog.Requests)
        {
            try { _manager.Add(request); }
            catch (ArgumentException ex) { MessageDialog.Show(this, "Không thêm được link", ex.Message, "Đóng"); }
        }
        RefreshRows();
    }

    private void CanResume(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = Selected.Any(r => r.Status is DownloadStatus.Paused or DownloadStatus.Error);

    private void OnResume(object sender, ExecutedRoutedEventArgs e)
    {
        foreach (var row in Selected.ToList()) _manager.Resume(row.Id);
        RefreshRows();
    }

    private void CanPause(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = Selected.Any(r => r.Status is DownloadStatus.Downloading or DownloadStatus.Connecting or DownloadStatus.Queued);

    private async void OnPause(object sender, ExecutedRoutedEventArgs e)
    {
        await Task.WhenAll(Selected.ToList().Select(r => _manager.PauseAsync(r.Id)));
        RefreshRows();
    }

    private void HasSelection(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = Selected.Count > 0;

    private void HasSingleSelection(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = SingleSelected != null;

    private async void OnRemove(object sender, ExecutedRoutedEventArgs e)
    {
        var rows = Selected.ToList();
        if (rows.Count == 0) return;
        string what = rows.Count == 1 ? $"\"{rows[0].FileName}\"" : $"{rows.Count} mục";
        bool ok = MessageDialog.Show(this, "Xóa khỏi danh sách?",
            $"Xóa {what} khỏi danh sách. Phần đã tải dở của mục chưa xong sẽ bị xóa và không khôi phục được. Tệp đã tải xong vẫn được giữ nguyên trên ổ đĩa.",
            "Xóa", "Hủy", danger: true);
        if (!ok) return;
        await Task.WhenAll(rows.Select(r => _manager.RemoveAsync(r.Id)));
        RefreshRows();
    }

    private void CanRefreshLink(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = SingleSelected is { Status: not DownloadStatus.Completed };

    private async void OnRefreshLink(object sender, ExecutedRoutedEventArgs e)
    {
        var row = (DownloadRowViewModel)Grid.SelectedItem;
        var dialog = new RefreshLinkWindow(row.FileName) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try
        {
            await _manager.UpdateUrlAsync(row.Id, dialog.NewUrl);
        }
        catch (ArgumentException ex)
        {
            MessageDialog.Show(this, "Không cập nhật được link", ex.Message, "Đóng");
        }
        RefreshRows();
    }

    private void CanChangeFolder(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = SingleSelected is { Status: not DownloadStatus.Completed } row && !_changingFolder.Contains(row.Id);

    private readonly HashSet<Guid> _changingFolder = new();

    private async void OnChangeFolder(object sender, ExecutedRoutedEventArgs e)
    {
        var row = SingleSelected;
        if (row == null) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = $"Chọn thư mục mới cho \"{row.FileName}\"",
            InitialDirectory = Directory.Exists(row.SaveDirectory) ? row.SaveDirectory : null,
        };
        if (dialog.ShowDialog(this) != true) return;

        _changingFolder.Add(row.Id);
        try
        {
            await _manager.ChangeSaveDirectoryAsync(row.Id, dialog.FolderName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            MessageDialog.Show(this, "Không đổi được thư mục lưu", ex.Message, "Đóng");
        }
        finally
        {
            _changingFolder.Remove(row.Id);
            RefreshRows();
        }
    }

    private void OnOpenFolder(object sender, ExecutedRoutedEventArgs e) => OpenFolder((DownloadRowViewModel)Grid.SelectedItem);

    private static void OpenFolder(DownloadRowViewModel row)
    {
        // Chỉ mở thư mục và chọn sẵn tệp, không chạy tệp vừa tải về.
        if (row.Status == DownloadStatus.Completed && File.Exists(row.FullPath))
            Process.Start("explorer.exe", $"/select,\"{row.FullPath}\"");
        else if (Directory.Exists(row.SaveDirectory))
            Process.Start("explorer.exe", $"\"{row.SaveDirectory}\"");
    }

    private void ShowUpdateBanner()
    {
        string version = _updates.AvailableVersion?.ToString(3) ?? "";
        switch (_updates.Banner)
        {
            case UpdateBannerKind.Ready:
                UpdateText.Text = $"Đã tải sẵn bản {version}. Bản mới sẽ được dùng từ lần mở app sau. Khởi động lại để dùng ngay; các lượt đang tải sẽ tự tải tiếp.";
                UpdatePrimaryButton.Content = "Khởi động lại";
                break;
            case UpdateBannerKind.ManualDownload:
                UpdateText.Text = $"Có bản mới {version}. App không tự thay được vì thư mục chứa app cần quyền quản trị: hãy tải bản mới về và thay tệp exe.";
                UpdatePrimaryButton.Content = "Mở trang tải";
                break;
        }
        UpdateNotesButton.Visibility = _updates.Banner == UpdateBannerKind.Ready && IsWebLink(_updates.PageUrl) ? Visibility.Visible : Visibility.Collapsed;
        UpdateBanner.Visibility = _updates.Banner == UpdateBannerKind.Hidden ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnUpdatePrimary(object sender, RoutedEventArgs e)
    {
        if (_updates.Banner == UpdateBannerKind.Ready)
        {
            // Đóng như bình thường để lưu tiến độ; App.OnExit thay exe rồi mở lại bản mới.
            ((App)Application.Current).RestartAfterExit = true;
            Close();
        }
        else
        {
            OpenWebLink(_updates.PageUrl);
        }
    }

    private void OnUpdateNotes(object sender, RoutedEventArgs e) => OpenWebLink(_updates.PageUrl);

    private void OnUpdateDismiss(object sender, RoutedEventArgs e) => _updates.Dismiss();

    // Link lấy từ phản hồi của GitHub: chỉ mở địa chỉ https, không mở tệp hay giao thức lạ.
    private static bool IsWebLink(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    private static void OpenWebLink(string? url)
    {
        if (IsWebLink(url)) Process.Start(new ProcessStartInfo(url!) { UseShellExecute = true });
    }

    private void OnCopyLink(object sender, ExecutedRoutedEventArgs e) =>
        Clipboard.SetText(((DownloadRowViewModel)Grid.SelectedItem).Url);

    private void OnSettings(object sender, ExecutedRoutedEventArgs e)
    {
        var dialog = new SettingsWindow(_manager.Settings) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Result != null)
        {
            _manager.ApplySettings(dialog.Result);
            RefreshRows();
        }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_closingSaved)
        {
            base.OnClosing(e);
            return;
        }
        // Đóng app phải chờ lưu tiến độ xong, nếu không lần sau sẽ mất phần vừa tải.
        e.Cancel = true;
        IsEnabled = false;
        Title = "Coanda Get - đang lưu tiến độ...";
        _timer.Stop();
        _bridge?.Dispose();
        var shutdown = _manager.ShutdownAsync();
        await Task.WhenAny(shutdown, Task.Delay(TimeSpan.FromSeconds(10)));
        _manager.Dispose();
        _closingSaved = true;
        // Hoãn Close sang lượt sau: nếu không có gì đang tải, await trên kết thúc ngay và Close
        // bị gọi khi WPF vẫn đang trong OnClosing -> InvalidOperationException làm sập app (đã gặp).
        _ = Dispatcher.BeginInvoke(Close);
    }
}
