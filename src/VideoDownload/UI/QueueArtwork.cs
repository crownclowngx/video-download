using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace VideoDownload;

// 缺图时用固定配色的等高线封面，任务重排、滚动和重启均不改变图案。
internal sealed class QueueArtwork : Control
{
    private readonly LinearGradientBrush background;
    private readonly Pen lines;
    private readonly SolidColorBrush sun;
    private static readonly Geometry Contours = CreateContours();

    public QueueArtwork(Guid id)
    {
        var (top, bottom, stroke, highlight) = (id.ToByteArray()[0] % 3) switch
        {
            0 => ("#105055", "#0C242C", "#70E8CF", "#BAFA65"),
            1 => ("#27426A", "#111D37", "#87C9FF", "#FFC491"),
            _ => ("#483463", "#1C2039", "#C0B0FF", "#FFE1B8"),
        };
        background = new LinearGradientBrush
        {
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops = { new(Color.Parse(top), 0), new(Color.Parse(bottom), 1) },
        };
        lines = new Pen(new SolidColorBrush(Color.Parse(stroke), .68), .7);
        sun = new SolidColorBrush(Color.Parse(highlight));
        IsHitTestVisible = false;
    }

    private static Geometry CreateContours()
    {
        var geometry = new StreamGeometry();
        using var path = geometry.Open();
        for (int i = 0; i < 17; i++)
        {
            var y = 16 + i * 3.2;
            path.BeginFigure(new(-2, y), false);
            path.CubicBezierTo(new(28, y + 34), new(54, y - 46 + i), new(118, y - 8));
            path.EndFigure(false);
        }
        return geometry;
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(background, new Rect(Bounds.Size));
        using var scale = context.PushTransform(Matrix.CreateScale(Bounds.Width / 114, Bounds.Height / 64));
        context.DrawEllipse(sun, null, new Point(84, 18), 10, 10);
        context.DrawGeometry(null, lines, Contours);
    }
}
