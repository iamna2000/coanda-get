namespace IdmFake.Core;

public sealed record DriveSpace(string Name, long FreeBytes);

/// <summary>
/// Kiểm tra chỗ trống trước khi tạo tệp tạm. Đã gặp: tệp 194,7 GB lưu vào ổ C còn 35,8 GB,
/// app chỉ báo "Ổ đĩa đã đầy" mà không nói thiếu bao nhiêu hay nên lưu sang đâu.
/// </summary>
public static class DiskSpace
{
    /// <returns>null nếu đủ chỗ, ngược lại là thông báo cho người dùng.</returns>
    public static string? CheckFits(long neededBytes, DriveSpace target, IEnumerable<DriveSpace> allDrives)
    {
        if (neededBytes <= 0 || target.FreeBytes >= neededBytes) return null;

        var alternatives = allDrives
            .Where(d => d.FreeBytes >= neededBytes && !string.Equals(d.Name, target.Name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => d.FreeBytes)
            .Select(d => $"{d.Name.TrimEnd('\\')} (còn {Formatting.Size(d.FreeBytes)})")
            .ToList();

        string message = $"Không đủ chỗ trống: tệp cần {Formatting.Size(neededBytes)}, ổ {target.Name.TrimEnd('\\')} chỉ còn {Formatting.Size(target.FreeBytes)}.";
        message += alternatives.Count > 0
            ? $" Ổ còn đủ chỗ: {string.Join(", ", alternatives)}. Xóa mục này rồi thêm lại link, chọn thư mục lưu ở ổ đó."
            : " Không ổ nào còn đủ chỗ: hãy giải phóng dung lượng rồi bấm Tiếp tục.";
        return message;
    }

    public static IReadOnlyList<DriveSpace> ReadyDrives() =>
        DriveInfo.GetDrives()
            .Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Network)
            .Select(d => new DriveSpace(d.Name, d.AvailableFreeSpace))
            .ToList();
}
