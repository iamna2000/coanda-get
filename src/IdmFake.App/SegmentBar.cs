using System.Windows;
using System.Windows.Media;
using IdmFake.Core;

namespace IdmFake.App;

/// <summary>Thanh hiển thị từng đoạn đang tải song song, giống thanh tiến độ chia khúc của IDM.</summary>
public sealed class SegmentBar : FrameworkElement
{
    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.Register(
        nameof(Segments), typeof(IReadOnlyList<SegmentState>), typeof(SegmentBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TotalSizeProperty = DependencyProperty.Register(
        nameof(TotalSize), typeof(long), typeof(SegmentBar),
        new FrameworkPropertyMetadata(-1L, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(SegmentBar),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackProperty = DependencyProperty.Register(
        nameof(Track), typeof(Brush), typeof(SegmentBar),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));



    public IReadOnlyList<SegmentState>? Segments
    {
        get => (IReadOnlyList<SegmentState>?)GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public long TotalSize
    {
        get => (long)GetValue(TotalSizeProperty);
        set => SetValue(TotalSizeProperty, value);
    }

    public Brush Fill
    {
        get => (Brush)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public Brush Track
    {
        get => (Brush)GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    public static readonly DependencyProperty DividerProperty = DependencyProperty.Register(
        nameof(Divider), typeof(Brush), typeof(SegmentBar),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((SegmentBar)d)._dividerPen = null));

    /// <summary>Màu vạch chia giữa các đoạn: đặt bằng màu nền bao quanh để vạch trông như khe hở.</summary>
    public Brush Divider
    {
        get => (Brush)GetValue(DividerProperty);
        set => SetValue(DividerProperty, value);
    }

    private Pen? _dividerPen;

    public static readonly DependencyProperty IsCompleteProperty = DependencyProperty.Register(
        nameof(IsComplete), typeof(bool), typeof(SegmentBar),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>
    /// Tệp đã xong thì vẽ thanh liền: vị trí các đoạn được lưu theo nhịp lưu tiến độ nên có thể
    /// thiếu vài khúc cuối, vẽ theo đó làm tệp đã đủ trông như còn hở.
    /// </summary>
    public bool IsComplete
    {
        get => (bool)GetValue(IsCompleteProperty);
        set => SetValue(IsCompleteProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (IsComplete)
        {
            dc.DrawRectangle(Fill, null, new Rect(0, 0, w, h));
            return;
        }
        dc.DrawRectangle(Track, null, new Rect(0, 0, w, h));
        var segments = Segments;
        long total = TotalSize;
        if (segments == null || segments.Count == 0 || total <= 0 || w <= 0) return;

        double scale = w / total;
        foreach (var s in segments)
        {
            double x = s.Start * scale;
            double width = (s.Position - s.Start) * scale;
            if (width > 0) dc.DrawRectangle(Fill, null, new Rect(x, 0, width, h));
        }
        for (int i = 1; i < segments.Count; i++)
        {
            double x = Math.Round(segments[i].Start * scale) + 0.5;
            dc.DrawLine(_dividerPen ??= new Pen(Divider, 1.5), new Point(x, 0), new Point(x, h));
        }
    }
}
