using System.Net.Http.Headers;

namespace IdmFake.Core;

public static class FileNameHelper
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static string FromResponse(ContentDispositionHeaderValue? disposition, Uri? finalUri)
    {
        string? name = disposition?.FileNameStar ?? disposition?.FileName;
        if (!string.IsNullOrWhiteSpace(name))
            return Sanitize(name.Trim('"', ' '));

        if (finalUri != null)
        {
            string last = finalUri.Segments.LastOrDefault() ?? "";
            last = Uri.UnescapeDataString(last).Trim('/');
            if (!string.IsNullOrWhiteSpace(last))
                return Sanitize(last);
        }
        return "download";
    }

    public static string Sanitize(string name)
    {
        // Tên do máy chủ gửi có thể chứa đường dẫn ("../x"): chỉ lấy phần cuối.
        name = name.Replace('\\', '/');
        int slash = name.LastIndexOf('/');
        if (slash >= 0) name = name[(slash + 1)..];

        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) || c < 32 ? '_' : c).ToArray();
        string result = new string(chars).Trim().TrimEnd('.', ' ');
        if (result.Length == 0) result = "download";

        string stem = Path.GetFileNameWithoutExtension(result);
        if (ReservedNames.Contains(stem))
            result = stem + "_" + Path.GetExtension(result);

        // Giới hạn để đường dẫn đầy đủ (kèm ".idmpart") không vượt MAX_PATH ở thư mục thường.
        if (result.Length > 180)
        {
            string ext = Path.GetExtension(result);
            if (ext.Length > 20) ext = "";
            result = result[..(180 - ext.Length)] + ext;
        }
        return result;
    }

    /// <summary>Thêm " (1)", " (2)"... cho tới khi isTaken trả về false.</summary>
    public static string MakeUnique(string fileName, Func<string, bool> isTaken)
    {
        if (!isTaken(fileName)) return fileName;
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 1; ; i++)
        {
            string candidate = $"{stem} ({i}){ext}";
            if (!isTaken(candidate)) return candidate;
        }
    }
}
