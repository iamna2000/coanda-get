using System.Windows;

namespace IdmFake.App;

public partial class RefreshLinkWindow : Window
{
    public RefreshLinkWindow(string fileName)
    {
        InitializeComponent();
        FileText.Text = "Tệp: " + fileName;
        Loaded += (_, _) => UrlBox.Focus();
    }

    public string NewUrl { get; private set; } = "";

    private void OnOk(object sender, RoutedEventArgs e)
    {
        string url = UrlBox.Text.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
        {
            ErrorText.Text = "Link không hợp lệ (cần http:// hoặc https://).";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        NewUrl = url;
        DialogResult = true;
    }
}
