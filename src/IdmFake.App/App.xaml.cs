using System.Windows;
using IdmFake.Core;

namespace IdmFake.App;

public partial class App : Application
{
    // Giữ tham chiếu để mutex không bị GC thu hồi khi app còn chạy.
    private Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DarkTitleBar.Register();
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
        var window = new MainWindow(manager);
        MainWindow = window;
        window.Show();
        manager.LoadSaved();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
