using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using static VideoDownload.Ui;

namespace VideoDownload;

// 只改变渲染属性，保持点击区域、键盘焦点和虚拟列表布局稳定。
internal static class Motion
{
    private static DoubleTransition Ease(AvaloniaProperty property, int ms) => new()
    {
        Property = property,
        Duration = TimeSpan.FromMilliseconds(ms),
        Easing = new QuadraticEaseOut(),
    };

    public static void Smooth(ProgressBar bar) =>
        bar.Transitions = [Ease(RangeBase.ValueProperty, 200)];

    public static void LinkBox(Border entry, TextBox input, Button button, Control arrow, bool reduced)
    {
        void Restore() => entry.BorderBrush = C(input.IsFocused ? "Accent" : "Border");
        input.GotFocus += (_, _) => Restore();
        input.LostFocus += (_, _) => Restore();
        if (reduced) return;

        var accent = ((SolidColorBrush)C("Accent")).Color;
        var border = ((SolidColorBrush)C("Border")).Color;
        var edge = new GradientStop(border, 1);
        var glow = new RadialGradientBrush
        {
            RadiusX = new(144, RelativeUnit.Absolute),
            RadiusY = new(92, RelativeUnit.Absolute),
            GradientStops = { new(accent, 0), edge },
        };

        var follow = new TranslateTransform
        {
            Transitions = [Ease(TranslateTransform.XProperty, 120), Ease(TranslateTransform.YProperty, 120)]
        };
        arrow.RenderTransform = follow;
        var press = new ScaleTransform
        {
            Transitions = [Ease(ScaleTransform.ScaleXProperty, 80), Ease(ScaleTransform.ScaleYProperty, 80)]
        };
        ((Control)button.Content!).RenderTransform = press;
        button.PropertyChanged += (_, e) =>
        {
            if (e.Property == Button.IsPressedProperty)
                press.ScaleX = press.ScaleY = button.IsPressed ? .98 : 1;
        };
        entry.PointerMoved += (_, e) =>
        {
            edge.Color = input.IsFocused ? Color.FromArgb(150, accent.R, accent.G, accent.B) : border;
            glow.Center = glow.GradientOrigin = new RelativePoint(e.GetPosition(entry), RelativeUnit.Absolute);
            entry.BorderBrush = glow;
            var delta = e.GetPosition(button) - new Point(button.Bounds.Width / 2, button.Bounds.Height / 2);
            var amount = .12 * Math.Max(0, 1 - double.Hypot(delta.X, delta.Y) / 100);
            follow.X = delta.X * amount;
            follow.Y = delta.Y * amount;
        };
        entry.PointerExited += (_, _) =>
        {
            follow.X = follow.Y = 0;
            Restore();
        };
    }

    public static void Enter(Control target, double y = 6, bool zoom = false)
    {
        var move = new TranslateTransform(0, y);
        var scale = new ScaleTransform(.96, .96);
        target.RenderTransform = zoom ? new TransformGroup { Children = { scale, move } } : move;
        target.Opacity = .55;
        target.Loaded += Start;
        void Start(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
        {
            target.Loaded -= Start;
            target.Transitions = [Ease(Visual.OpacityProperty, 150)];
            target.Opacity = 1;
            move.Transitions = [Ease(TranslateTransform.YProperty, 180)];
            move.Y = 0;
            if (!zoom) return;
            scale.Transitions = [Ease(ScaleTransform.ScaleXProperty, 220), Ease(ScaleTransform.ScaleYProperty, 220)];
            scale.ScaleX = scale.ScaleY = 1;
        }
    }

    public static void SlideIndicator(Border indicator, Control previous, Control current)
    {
        indicator.Loaded += Start;
        void Start(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
        {
            indicator.Loaded -= Start;
            var move = new TranslateTransform(previous.Bounds.Center.X - current.Bounds.Center.X, 0);
            indicator.RenderTransform = move;
            move.Transitions = [Ease(TranslateTransform.XProperty, 220)];
            move.X = 0;
        }
    }
}
