using System.Diagnostics;
using System.IO;
using System.Windows;
using IdmFake.Core;

namespace IdmFake.App;

public partial class App : Application
{
    // Giữ tham chiếu để mutex không bị GC thu hồi khi app còn chạy.
    private Mutex? _singleInstance;
    private UpdateController? _updates;

    /// <summary>Bấm "Khởi động lại" ở thanh báo bản mới: thay exe rồi mở lại sau khi thoát.</summary>
    public bool RestartAfterExit { get; set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DarkTitleBar.Register();
        WaitForPreviousInstance(e.Args);
        _singleInstance = new Mutex(true, "IdmFake.SingleInstance", out bool isFirst);
        if (!isFirst)
        {
            // Hai bản cùng chạy sẽ tranh nhau tệp tiến độ và cổng nhận link từ trình duyệt.
            MessageDialog.Show(null, "Coanda Get đang chạy", "Ứng dụng đã được mở. Hãy dùng cửa sổ đang có.", "Đóng");
            Shutdown();
            return;
        }

        var store = new StateStore(StateStore.DefaultDataDirectory());
        var manager = new DownloadManager(store);
        _updates = new UpdateController(() => manager.Settings.CheckForUpdates, Dispatcher);
        if (_updates.ExePath != null && Updater.CanSelfUpdate(_updates.ExePath)) Updater.CleanupOld(_updates.ExePath);
        var window = new MainWindow(manager, _updates);
        MainWindow = window;
        window.Show();
        manager.LoadSaved();
        _updates.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _updates?.Dispose();
        bool replaced = false;
        string? exe = _updates?.ExePath;
        if (exe != null && Updater.CanSelfUpdate(exe))
        {
            try { replaced = Updater.ApplyStaged(exe, _updates!.CurrentVersion); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // giữ exe cũ, lần sau thử lại
        }
        _singleInstance?.Dispose();
        if (RestartAfterExit && exe != null)
        {
            // Bản mới phải chờ tiến trình này thoát hẳn, nếu không sẽ vấp khóa "chỉ một cửa sổ".
            Process.Start(new ProcessStartInfo(exe, $"--wait-pid {Environment.ProcessId}") { UseShellExecute = false });
        }
        base.OnExit(e);
    }

    private static void WaitForPreviousInstance(string[] args)
    {
        int i = Array.IndexOf(args, "--wait-pid");
        if (i < 0 || i + 1 >= args.Length || !int.TryParse(args[i + 1], out int pid)) return;
        try
        {
            using var previous = Process.GetProcessById(pid);
            previous.WaitForExit(TimeSpan.FromSeconds(30));
        }
        catch (ArgumentException) { } // đã thoát rồi
    }
}
