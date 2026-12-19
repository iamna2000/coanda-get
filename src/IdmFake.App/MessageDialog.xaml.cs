using System.Windows;

namespace IdmFake.App;

/// <summary>Hộp thoại cùng phong cách app, thay cho MessageBox mặc định của Windows.</summary>
public partial class MessageDialog : Window
{
    private MessageDialog()
    {
        InitializeComponent();
    }

    /// <returns>true nếu người dùng bấm nút chính.</returns>
    public static bool Show(Window? owner, string heading, string body, string okText, string? cancelText = null, bool danger = false)
    {
        var dialog = new MessageDialog { Title = heading };
        if (owner is { IsVisible: true }) dialog.Owner = owner;
        else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.HeadingText.Text = heading;
        dialog.BodyText.Text = body;
        dialog.OkButton.Content = okText;
        if (danger) dialog.OkButton.Style = (Style)dialog.FindResource("DangerButton");
        if (cancelText == null) dialog.CancelButton.Visibility = Visibility.Collapsed;
        else dialog.CancelButton.Content = cancelText;
        // Thao tác nguy hiểm: để nút Hủy nhận tiêu điểm trước, Enter vô tình không xóa.
        dialog.Loaded += (_, _) => (danger && cancelText != null ? dialog.CancelButton : dialog.OkButton).Focus();
        return dialog.ShowDialog() == true;
    }

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
