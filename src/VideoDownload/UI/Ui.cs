using System.Globalization;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Shape = Avalonia.Controls.Shapes.Path;

namespace VideoDownload;

/// <summary>
/// 各页面共用的轻量控件构造方法。颜色、图标和波形直接读取设计目录嵌入的资源，不依赖工作目录。
/// </summary>
internal static class Ui
{
    private static Stream Embedded(string name) =>
        typeof(Ui).Assembly.GetManifestResourceStream(name)!;

    private static readonly JsonNode Colors = JsonNode.Parse(Embedded("tokens"))!["color"]!;
    private static readonly JsonNode Paths = JsonNode.Parse(Embedded("icons"))!["paths"]!;
    private static readonly Dictionary<string, IBrush> BrushesByKey = [];

    public static IBrush C(string name) => BrushesByKey[name];

    /// <summary>
    /// 切换 Fluent 主题并解析语义色，供 XAML 动态资源和代码构建的控件共同使用。
    /// </summary>
    public static void SetColors(bool dark)
    {
        var app = Application.Current!;
        app.RequestedThemeVariant = dark
            ? Avalonia.Styling.ThemeVariant.Dark
            : Avalonia.Styling.ThemeVariant.Light;
        foreach (var pair in Colors.AsObject())
        {
            var color = Color.Parse(pair.Value![dark ? "dark" : "light"]!.ToString());
            var brush = new SolidColorBrush(color);
            BrushesByKey[pair.Key] = brush;
            app.Resources["Brush." + pair.Key] = brush;
            // Fluent 默认使用白色勾号。深色主题的强调底色为浅绿，勾选和半选都要跟随前景色。
            if (pair.Key == "OnAccent")
            {
                foreach (var state in new[] { "Checked", "Indeterminate" })
                foreach (var input in new[] { "", "PointerOver", "Pressed" })
                    app.Resources["CheckBoxCheckGlyphForeground" + state + input] = brush;
            }
            if (pair.Key == "Accent")
            {
                app.Resources["SystemAccentColor"] = color;
                app.Resources["SystemControlHighlightAccentBrush"] = brush;
            }
        }
    }

    public static TextBlock T(
        string text,
        double size = 14,
        string color = "Text",
        bool bold = false
    ) =>
        new()
        {
            Text = text,
            FontSize = size,
            Foreground = C(color),
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

    public static TextBlock Wrap(string text, string color = "SecondaryText", double size = 14)
    {
        var block = T(text, size, color);
        block.TextWrapping = TextWrapping.Wrap;
        block.TextTrimming = TextTrimming.None;
        block.LineHeight = size * 1.65;
        return block;
    }

    public static Control Icon(string name, string color = "SecondaryText", double size = 17)
    {
        var definition = Paths[name]!;
        var p = new Shape
        {
            Data = Geometry.Parse(definition["d"]!.ToString()),
            Stroke = C(color),
            StrokeThickness = definition["strokeWidth"]?.GetValue<double>() ?? 1.75,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Fill = definition["fill"] == null ? null : C(color),
        };
        return new Viewbox
        {
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Canvas
            {
                Width = 24,
                Height = 24,
                Children = { p },
            },
        };
    }

    /// <summary>
    /// 读取基准图中的矢量曲线，使用当前主题的进度色绘制。速度数值来自真实队列。
    /// </summary>
    public static Control Wave()
    {
        var canvas = new Canvas { Width = 920, Height = 160 };
        var gradient = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, .5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, .5, RelativeUnit.Relative),
        };
        var green = ((SolidColorBrush)C("Progress")).Color;
        foreach (var (offset, opacity) in new[] { (0d, 0d), (.26, .35), (.64, 1), (1, .05) })
            gradient.GradientStops.Add(
                new GradientStop(
                    Color.FromArgb((byte)(opacity * 255), green.R, green.G, green.B),
                    offset
                )
            );
        foreach (
            var e in XDocument
                .Load(Embedded("wave"))
                .Descendants()
                .Where(n => n.Name.LocalName == "path" && n.Attribute("stroke") != null)
        )
        {
            canvas.Children.Add(
                new Shape
                {
                    Data = Geometry.Parse(e.Attribute("d")!.Value),
                    Stroke = gradient,
                    Opacity = double.Parse(
                        e.Attribute("opacity")?.Value ?? "1",
                        CultureInfo.InvariantCulture
                    ),
                    StrokeThickness = double.Parse(
                        e.Attribute("stroke-width")?.Value ?? "1",
                        CultureInfo.InvariantCulture
                    ),
                }
            );
        }
        return new Viewbox
        {
            Child = canvas,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false,
            ClipToBounds = true,
        };
    }

    public static StackPanel H(double gap, params Control[] children)
    {
        var p = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = gap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        p.Children.AddRange(children);
        return p;
    }

    public static StackPanel V(double gap, params Control[] children)
    {
        var p = new StackPanel { Spacing = gap };
        p.Children.AddRange(children);
        return p;
    }

    public static Grid Col(string sizes, params Control[] children)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(sizes) };
        for (int i = 0; i < children.Length; i++)
        {
            Grid.SetColumn(children[i], i);
            grid.Children.Add(children[i]);
        }
        return grid;
    }

    public static Grid Rows(string sizes, params Control[] children)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions(sizes) };
        for (int i = 0; i < children.Length; i++)
        {
            Grid.SetRow(children[i], i);
            grid.Children.Add(children[i]);
        }
        return grid;
    }

    public static Border Pad(Control child, double x = 0, double y = 0) =>
        new() { Child = child, Padding = new Thickness(x, y) };

    public static Border Line(Control child, bool top = false) =>
        new()
        {
            Child = child,
            BorderBrush = C("Divider"),
            BorderThickness = top ? new Thickness(0, 1, 0, 0) : new Thickness(0, 0, 0, 1),
        };

    public static ScrollViewer Scroll(Control child) =>
        new()
        {
            Content = child,
            HorizontalScrollBarVisibility = Avalonia
                .Controls
                .Primitives
                .ScrollBarVisibility
                .Disabled,
        };

    // 仅构建视口附近的行。回收容器时 Avalonia 可能将空内容传回模板。
    public static void Virtualize<TItem>(ItemsControl list, Func<TItem, Control> row)
        where TItem : class
    {
        list.ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() =>
            new VirtualizingStackPanel()
        );
        list.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<TItem>(
            (item, _) => item is null ? null : row(item)
        );
    }

    public static ProgressBar ProgressStrip(string color) =>
        new()
        {
            Height = 5,
            MinWidth = 20,
            Foreground = C(color),
            Background = C("Track"),
            VerticalAlignment = VerticalAlignment.Center,
            Maximum = 1,
        };

    public static string? Remaining(Transfer? transfer)
    {
        if (transfer is not { Speed: > 0, Total: > 0 } || transfer.Received >= transfer.Total)
            return null;
        var seconds = Math.Ceiling((transfer.Total.Value - transfer.Received) / transfer.Speed);
        if (seconds > TimeSpan.MaxValue.TotalSeconds - 1)
            return null;
        var time = TimeSpan.FromSeconds(seconds);
        return $"预计剩余 {(long)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";
    }

    public static Button B(
        string caption,
        Action action,
        string icon = "",
        string style = "flat",
        string? hint = null
    )
    {
        var color = style switch
        {
            "primary" => "OnAccent",
            "accent" or "soft" => "Accent",
            "error" => "Error",
            "muted" => "SecondaryText",
            _ => "Text",
        };
        var text = T(caption, 14, color, style == "primary");
        var button = new Button
        {
            Content =
                icon == "" ? text
                : caption == "" ? Icon(icon, color, 18)
                : H(8, Icon(icon, color), text),
            Background = style switch
            {
                "primary" => C("Accent"),
                "soft" => C("AccentSurface"),
                _ => Brushes.Transparent,
            },
            BorderBrush = style == "outline" ? C("Border") : Brushes.Transparent,
            BorderThickness = new Thickness(1),
        };
        if (caption == "")
            button.Padding = new Thickness(8);
        if (style == "primary")
        {
            button.Classes.Add("primary");
            button.MinHeight = 40;
            button.Padding = new Thickness(18, 6);
        }
        if (hint != null)
            ToolTip.SetTip(button, hint);
        AutomationProperties.SetName(button, hint ?? caption);
        button.Click += (_, _) => action();
        return button;
    }

    public static Button DangerButton(string caption, Action action, string icon = "")
    {
        var button = B(caption, action, icon, "error");
        button.BorderBrush = new SolidColorBrush(((SolidColorBrush)C("Error")).Color, .5);
        return button;
    }

    public static ComboBox Choose(
        string[] values,
        string selected,
        Action<string> apply,
        double width = 145
    )
    {
        return ChooseIndex(values, Array.IndexOf(values, selected), i => apply(values[i]), width);
    }

    public static ComboBox ChooseIndex(string[] values, int index, Action<int> apply, double width = 145)
    {
        var combo = new ComboBox
        {
            ItemsSource = values,
            SelectedIndex = index,
            Width = width,
            VerticalAlignment = VerticalAlignment.Center,
            Background = C("Surface"),
            BorderBrush = C("Border"),
            Foreground = C("Text"),
        };
        combo.SelectionChanged += (_, _) =>
        {
            var i = combo.SelectedIndex;
            if (i >= 0 && i != index)
            {
                index = i;
                apply(i);
            }
        };
        return combo;
    }

    public static CheckBox Check(string label, bool? value, Action<bool> apply)
    {
        var check = new CheckBox
        {
            Content = label,
            IsChecked = value,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 14,
            Foreground = C("Text"),
            MinHeight = 30,
        };
        check.Click += (_, _) => apply(check.IsChecked == true);
        return check;
    }

    public static string Bytes(double value) =>
        value >= 1073741824 ? $"{value / 1073741824:0.0} GB"
        : value >= 1048576 ? $"{value / 1048576:0.0} MB"
        : $"{value / 1024:0.#} KB";

    private static readonly HttpClient Images = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 5_000_000,
    };
    private static readonly Dictionary<string, Bitmap> Cache = [];

    /// <summary>
    /// 封面按需异步加载并限制解码宽度及缓存条数。失败时保留占位图标，不影响目录和下载。
    /// </summary>
    public static Border Cover(string? url, double width, Control? placeholder = null)
    {
        var border = new Border
        {
            Width = width,
            Height = width * .565,
            CornerRadius = new CornerRadius(7),
            ClipToBounds = true,
            Background = C("Surface"),
            Child = placeholder ?? Icon("video", "SecondaryText", 26),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (url != null)
            _ = Load();
        return border;
        async Task Load()
        {
            try
            {
                if (!Cache.TryGetValue(url!, out var bitmap))
                {
                    var bytes = await Images.GetByteArrayAsync(url);
                    bitmap = Bitmap.DecodeToWidth(new MemoryStream(bytes), 360);
                    if (Cache.Count >= 80)
                        Cache.Remove(Cache.Keys.First());
                    Cache[url!] = bitmap;
                }
                border.Child = new Image { Source = bitmap, Stretch = Stretch.UniformToFill };
            }
            catch (Exception)
            { /* Covers are optional. */
            }
        }
    }
}
