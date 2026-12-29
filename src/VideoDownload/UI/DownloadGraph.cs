using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using static VideoDownload.Ui;

namespace VideoDownload;

// 只保存可见时采集的队列总速率。换主题、筛选和重建控件时沿用同一段历史。
internal sealed class SpeedHistory
{
    public const int Seconds = 30;
    private readonly List<(double Time, double Rate)> samples = [];
    public IReadOnlyList<(double Time, double Rate)> Samples => samples;
    public bool Active { get; private set; }

    public bool Record(double time, double rate, bool active)
    {
        if (!active && !Active) return false;
        Active = active;
        samples.RemoveAll(p => time - p.Time > Seconds);
        // 状态通知和定时刷新可能紧邻，限制同一时间段内的采样密度。
        if (samples.Count > 0 && time - samples[^1].Time < .2)
            samples[^1] = (samples[^1].Time, rate);
        else
            samples.Add((time, rate));
        return true;
    }
}

internal sealed class DownloadGraph(SpeedHistory history) : Control
{
    private readonly Pen stroke = new(C("Progress"), 1.8);
    private readonly Pen grid = new(C("Divider"), 1, new DashStyle([2, 6], 0));
    private readonly LinearGradientBrush fill = new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops = { new(((SolidColorBrush)C("Progress")).Color, 0),
            new(Colors.Transparent, 1) },
        Opacity = .22,
    };

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width - 16;
        var floor = Bounds.Height - 8;
        if (width <= 0 || floor <= 8) return;
        for (int i = 0; i <= 3; i++)
        {
            double y = 8 + (floor - 8) * i / 3;
            context.DrawLine(grid, new(8, y), new(8 + width, y));
        }
        var data = history.Samples;
        if (data.Count == 0) return;
        var end = data[^1].Time;
        var peak = Math.Max(1, data.Max(s => s.Rate)) * 1.12;
        Point At(int i) => new(8 + width * (1 - (end - data[i].Time) / SpeedHistory.Seconds),
            floor - (floor - 8) * data[i].Rate / peak);
        using var tint = context.PushOpacity(history.Active ? 1 : .12);
        var line = new StreamGeometry();
        var area = new StreamGeometry();
        using (var path = line.Open())
        using (var shade = area.Open())
        {
            var previous = At(0);
            for (int i = 0; i < data.Count; i++)
            {
                var point = At(i);
                // 离开页面或休眠期间没有采样，空白处不做插值。
                if (i == 0 || data[i].Time - data[i - 1].Time > 1.2)
                {
                    if (i > 0) EndSegment();
                    path.BeginFigure(point, false);
                    shade.BeginFigure(new(point.X, floor), true);
                    shade.LineTo(point);
                }
                else
                {
                    double x = (previous.X + point.X) / 2;
                    path.CubicBezierTo(new(x, previous.Y), new(x, point.Y), point);
                    shade.CubicBezierTo(new(x, previous.Y), new(x, point.Y), point);
                }
                previous = point;
            }
            EndSegment();
            void EndSegment()
            {
                path.EndFigure(false);
                shade.LineTo(new(previous.X, floor));
                shade.EndFigure(true);
            }
        }
        context.DrawGeometry(fill, null, area);
        context.DrawGeometry(null, stroke, line);
        var last = At(data.Count - 1);
        using (context.PushOpacity(.18))
            context.DrawEllipse(stroke.Brush, null, last, 7, 7);
        context.DrawEllipse(stroke.Brush, null, last, 3.2, 3.2);
    }
}
