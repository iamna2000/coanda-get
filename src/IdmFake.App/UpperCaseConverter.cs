using System.Globalization;
using System.Windows.Data;

namespace IdmFake.App;

/// <summary>Viết hoa nhãn chữ (nút, tiêu đề cột) theo phong cách thương hiệu; nội dung khác giữ nguyên.</summary>
public sealed class UpperCaseConverter : IValueConverter
{
    // Dùng văn hóa tiếng Việt cố định để chữ có dấu (đ, ư, ơ...) viết hoa đúng bất kể ngôn ngữ máy.
    private static readonly CultureInfo Vietnamese = CultureInfo.GetCultureInfo("vi-VN");

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string s ? s.ToUpper(Vietnamese) : value;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
