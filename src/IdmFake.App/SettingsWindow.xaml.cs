using System.Windows;
using IdmFake.Core;
using Microsoft.Win32;

namespace IdmFake.App;

public partial class SettingsWindow : Window
{
    public SettingsWindow(ManagerSettings current)
    {
        InitializeComponent();
        ConcurrentBox.Text = current.MaxConcurrentDownloads.ToString();
        ConnectionsBox.Text = current.ConnectionsPerDownload.ToString();
        SpeedBox.Text = current.SpeedLimitKBps.ToString();
        FolderBox.Text = current.DefaultSaveDirectory;
        UpdatesBox.IsChecked = current.CheckForUpdates;
        Loaded += (_, _) => ConcurrentBox.Focus();
    }

    public ManagerSettings? Result { get; private set; }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { InitialDirectory = FolderBox.Text, Title = "Chọn thư mục lưu mặc định" };
        if (dialog.ShowDialog(this) == true) FolderBox.Text = dialog.FolderName;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(ConcurrentBox.Text, out int concurrent) || concurrent is < 1 or > 20)
        {
            ShowError("Số tệp tải cùng lúc phải từ 1 đến 20.");
            return;
        }
        if (!int.TryParse(ConnectionsBox.Text, out int connections) || connections is < 1 or > 32)
        {
            ShowError("Số kết nối phải từ 1 đến 32.");
            return;
        }
        if (!long.TryParse(SpeedBox.Text, out long speed) || speed < 0)
        {
            ShowError("Giới hạn tốc độ phải là số không âm.");
            return;
        }
        if (string.IsNullOrWhiteSpace(FolderBox.Text))
        {
            ShowError("Hãy chọn thư mục lưu mặc định.");
            return;
        }
        Result = new ManagerSettings
        {
            MaxConcurrentDownloads = concurrent,
            ConnectionsPerDownload = connections,
            SpeedLimitKBps = speed,
            DefaultSaveDirectory = FolderBox.Text.Trim(),
            CheckForUpdates = UpdatesBox.IsChecked == true,
        };
        DialogResult = true;
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }
}
