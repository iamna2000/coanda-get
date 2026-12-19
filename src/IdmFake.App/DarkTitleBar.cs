using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace IdmFake.App;

/// <summary>Thanh tiêu đề tối cho mọi cửa sổ: mặc định Windows vẽ thanh tiêu đề trắng, lệch nền tối của app.</summary>
internal static class DarkTitleBar
{
    // DWMWA_USE_IMMERSIVE_DARK_MODE: 20 từ Windows 10 20H1; bản cũ hơn (1809-1909) dùng 19.
    private const int UseImmersiveDarkMode = 20;
    private const int UseImmersiveDarkModeOld = 19;

    public static void Register() =>
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) => Apply((Window)s)));

    public static void Apply(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int on = 1;
        if (DwmSetWindowAttribute(hwnd, UseImmersiveDarkMode, ref on, sizeof(int)) != 0)
            DwmSetWindowAttribute(hwnd, UseImmersiveDarkModeOld, ref on, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
