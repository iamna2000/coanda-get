namespace IdmFake.Core;

/// <summary>Logic thuần chia và nhận đoạn tải; gọi trong khóa của engine.</summary>
public static class SegmentPlanner
{
    public static List<SegmentState> CreateInitial(long totalSize, int connections, long minSegmentSize)
    {
        // Kích thước 0 hoặc không rõ: một đoạn đọc tới hết luồng.
        if (totalSize <= 0)
            return new List<SegmentState> { new() { Start = 0, End = -1, Position = 0 } };

        long maxByMin = Math.Max(1, totalSize / Math.Max(1, minSegmentSize));
        int count = (int)Math.Clamp(Math.Min(connections, maxByMin), 1, int.MaxValue);
        long size = totalSize / count;
        var list = new List<SegmentState>(count);
        long start = 0;
        for (int i = 0; i < count; i++)
        {
            long end = i == count - 1 ? totalSize - 1 : start + size - 1;
            list.Add(new SegmentState { Start = start, End = end, Position = start });
            start = end + 1;
        }
        return list;
    }

    /// <summary>
    /// Lấy đoạn chưa xong và chưa có ai tải; nếu hết thì cắt đôi đoạn còn nhiều byte nhất
    /// (giống IDM) để kết nối rảnh giúp đoạn đang chậm.
    /// </summary>
    /// <param name="minSplitSize">
    /// Phải lớn hơn kích thước bộ đệm đọc: điểm cắt luôn cách phần đã nhận (Position + Pending) ít nhất
    /// minSplitSize, nên lần đọc đang dở của kết nối cũ không chạm sang đoạn mới.
    /// </param>
    public static SegmentState? ClaimNext(List<SegmentState> segments, ISet<SegmentState> active, long minSplitSize, bool allowSplit)
    {
        foreach (var s in segments)
        {
            if (!active.Contains(s) && !IsFinished(s))
                return s;
        }
        if (!allowSplit)
            return null;

        SegmentState? largest = null;
        foreach (var s in segments)
        {
            if (s.End < 0 || IsFinished(s)) continue;
            if (largest == null || s.Unreceived > largest.Unreceived) largest = s;
        }
        if (largest == null || largest.Unreceived < 2 * minSplitSize)
            return null;

        // Cắt trong phần chưa ai nhận: dữ liệu kết nối cũ đang gom trong bộ nhớ vẫn thuộc đoạn của nó.
        long mid = largest.Position + largest.Pending + largest.Unreceived / 2;
        var created = new SegmentState { Start = mid, End = largest.End, Position = mid };
        largest.End = mid - 1;
        segments.Insert(segments.IndexOf(largest) + 1, created);
        return created;
    }

    public static bool IsFinished(SegmentState s) => s.IsDone;

    public static bool AllDone(List<SegmentState> segments) => segments.Count > 0 && segments.All(s => s.IsDone);
}
