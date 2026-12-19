using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace IdmFake.Core;

/// <summary>
/// Đánh dấu tệp tạm là "sparse" trên NTFS.
/// Lý do: với tệp thường, NTFS bắt buộc lấp số 0 từ cuối phần đã ghi tới vị trí ghi mới, đồng bộ trong lệnh ghi.
/// Đã đo trên ổ E: ghi 64 KB tại vị trí 3 GB của tệp 10 GB mất 246,8 s; tệp sparse 0,14 s.
/// Với tệp 195 GB chia 8 đoạn, mọi kết nối trừ đoạn đầu bị kẹt hàng chục phút, nên app chỉ còn 1 luồng.
/// Tệp thường đã cấp trước rồi mới chuyển sang sparse: lần ghi đầu tại 3 GB mất 1,7 s, nên chuyển khi mở lại cũng đủ.
/// </summary>
public static class SparseFile
{
    private const uint FsctlSetSparse = 0x000900C4;

    /// <summary>Trả về false nếu hệ thống tệp không hỗ trợ (FAT32, exFAT, ổ mạng...): khi đó vẫn tải được, chỉ chậm hơn.</summary>
    public static bool TryMarkSparse(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows()) return false;
        return DeviceIoControl(handle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    /// <summary>Đọc cờ sparse của tệp (dùng để kiểm tra).</summary>
    public static bool IsSparse(string path) => (File.GetAttributes(path) & FileAttributes.SparseFile) != 0;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint ioControlCode, IntPtr inBuffer, uint inBufferSize,
        IntPtr outBuffer, uint outBufferSize, out uint bytesReturned, IntPtr overlapped);
}
