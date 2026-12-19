using System.Windows;
using IdmFake.Core;
using Microsoft.Win32;

namespace IdmFake.App;

public partial class AddDownloadWindow : Window
{
    public AddDownloadWindow(string defaultFolder)
    {
        InitializeComponent();
        FolderBox.Text = defaultFolder;
        Loaded += (_, _) => UrlsBox.Focus();
    }

    public List<AddDownloadRequest> Requests { get; } = new();

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { InitialDirectory = FolderBox.Text, Title = "Chọn thư mục lưu" };
        if (dialog.ShowDialog(this) == true) FolderBox.Text = dialog.FolderName;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        var urls = UrlsBox.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (urls.Length == 0)
        {
            ShowError("Hãy dán ít nhất một link.");
            return;
        }
        var bad = urls.FirstOrDefault(u => !Uri.TryCreate(u, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"));
        if (bad != null)
        {
            ShowError($"Link không hợp lệ (cần http:// hoặc https://): {bad}");
            return;
        }
        if (string.IsNullOrWhiteSpace(FolderBox.Text))
        {
            ShowError("Hãy chọn thư mục lưu.");
            return;
        }

        string? fileName = urls.Length == 1 && !string.IsNullOrWhiteSpace(FileNameBox.Text) ? FileNameBox.Text.Trim() : null;
        foreach (var url in urls)
        {
            Requests.Add(new AddDownloadRequest
            {
                Url = url,
                SaveDirectory = FolderBox.Text.Trim(),
                FileName = fileName,
                Referer = NullIfEmpty(RefererBox.Text),
                Cookies = NullIfEmpty(CookieBox.Text),
                StartNow = StartNowBox.IsChecked == true,
            });
        }
        DialogResult = true;
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
