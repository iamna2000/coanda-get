using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows.Threading;
using IdmFake.Core;

namespace IdmFake.App;

public enum UpdateBannerKind { Hidden, Ready, ManualDownload }

/// <summary>
/// Lịch kiểm tra bản mới và tải sẵn ở nền. Bản mới được thay vào khi app thoát (xem App.OnExit),
/// nên người dùng không bị ngắt lượt tải đang chạy; muốn dùng ngay thì bấm khởi động lại.
/// </summary>
public sealed class UpdateController : IDisposable
{
    // Kiểm tra muộn một chút sau khi mở để không tranh băng thông lúc app tự tải tiếp các mục dở.
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(15);
    // GitHub cho 60 lượt gọi API mỗi giờ khi không đăng nhập; 6 giờ một lần là rất xa giới hạn.
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);

    private readonly Func<bool> _enabled;
    private readonly DispatcherTimer _timer;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private bool _busy;

    public UpdateController(Func<bool> enabled, Dispatcher dispatcher)
    {
        _enabled = enabled;
        ExePath = Environment.ProcessPath;
        CurrentVersion = Updater.ParseVersion(Assembly.GetEntryAssembly()?.GetName().Version?.ToString()) ?? new Version(0, 0, 0);
        _timer = new DispatcherTimer(FirstCheckDelay, DispatcherPriority.Background, async (_, _) => await TickAsync(), dispatcher);
    }

    public string? ExePath { get; }
    public Version CurrentVersion { get; }
    public UpdateBannerKind Banner { get; private set; }
    public Version? AvailableVersion { get; private set; }
    public string? PageUrl { get; private set; }
    public event Action? Changed;

    public void Start()
    {
        if (!Updater.CanSelfUpdate(ExePath)) return; // bản build khi phát triển: không tự thay exe
        // Bản đã tải ở lần mở trước nhưng chưa kịp thay (app bị tắt đột ngột): báo luôn, khỏi tải lại.
        var staged = Updater.StagedVersion(ExePath!);
        if (staged != null && Updater.IsNewer(staged, CurrentVersion)) SetBanner(UpdateBannerKind.Ready, staged, null);
        _timer.Start();
    }

    private async Task TickAsync()
    {
        _timer.Interval = CheckInterval;
        if (_busy || !_enabled()) return;
        _busy = true;
        try
        {
            var info = await Updater.CheckAsync(_http, Updater.ReleaseApiUrl(), CurrentVersion, CancellationToken.None);
            if (info == null) return;
            if (Updater.StagedVersion(ExePath!) == info.Version)
            {
                SetBanner(UpdateBannerKind.Ready, info.Version, info.PageUrl);
                return;
            }
            try
            {
                await Updater.StageAsync(_http, info.Asset, ExePath!, CancellationToken.None);
                SetBanner(UpdateBannerKind.Ready, info.Version, info.PageUrl);
            }
            catch (UnauthorizedAccessException)
            {
                // Exe nằm trong thư mục cần quyền quản trị (vd. Program Files): chỉ báo để tự tải.
                SetBanner(UpdateBannerKind.ManualDownload, info.Version, info.PageUrl);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            // Mất mạng, GitHub lỗi hay tệp tải về sai mã kiểm tra: im lặng, lần kiểm tra sau thử lại.
        }
        finally
        {
            _busy = false;
        }
    }

    public void Dismiss() => SetBanner(UpdateBannerKind.Hidden, AvailableVersion, PageUrl);

    private void SetBanner(UpdateBannerKind kind, Version? version, string? page)
    {
        Banner = kind;
        AvailableVersion = version;
        PageUrl = page ?? PageUrl;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _timer.Stop();
        _http.Dispose();
    }
}
