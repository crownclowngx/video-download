using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    // 目录折叠和说明折叠相互独立。虚拟列表重新创建一行时仍能恢复用户的选择。
    private readonly HashSet<(string View, string Course, string? Node)> expandedDescriptions = [];

    private void AddDescription(StackPanel panel, string? value, string title,
        string view, string course, string? node = null, int lines = 3)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var key = (view, course, node);
        var full = value.Trim();
        var brief = string.Join('\n', full.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var text = Wrap(brief, "SecondaryText", 13);
        var expanded = expandedDescriptions.Contains(key);
        Button toggle = null!;
        toggle = B("展开全文", Toggle, "", "accent");
        toggle.HorizontalAlignment = HorizontalAlignment.Left;
        toggle.Padding = new Thickness(0, 2);
        toggle.MinHeight = 24;
        toggle.MinWidth = 0;
        void Toggle()
        {
            expanded = !expanded;
            if (expanded) expandedDescriptions.Add(key);
            else expandedDescriptions.Remove(key);
            Update();
        }
        void Update()
        {
            text.Text = expanded ? full : brief;
            text.MaxLines = expanded ? 0 : lines;
            text.TextTrimming = expanded ? TextTrimming.None : TextTrimming.CharacterEllipsis;
            var caption = expanded ? "收起全文" : "展开全文";
            toggle.Content = T(caption, 13, "Accent");
            AutomationProperties.SetName(toggle, caption + " " + title);
        }
        Update();
        panel.Children.Add(new DescriptionPanel(text, toggle) { Spacing = 2, Children = { text, toggle } });
    }

    private sealed class DescriptionPanel(TextBlock text, Button toggle) : StackPanel
    {
        protected override Size MeasureOverride(Size availableSize)
        {
            // 虚拟列表用首次测量的行高定位。等到 SizeChanged 再显示按钮会触发二次定位。
            text.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            var last = text.TextLayout.TextLines.LastOrDefault();
            toggle.IsVisible = text.MaxLines == 0 || last != null && (last.HasCollapsed ||
                last.FirstTextSourceIndex + last.Length < text.Text!.Length);
            return base.MeasureOverride(availableSize);
        }
    }
}
