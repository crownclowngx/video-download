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
            if (expanded) toggle.IsVisible = true;
        }
        toggle.IsVisible = false;
        Update();
        text.SizeChanged += (_, _) =>
        {
            if (expanded || text.Bounds.Width <= 0) return;
            var last = text.TextLayout.TextLines.LastOrDefault();
            toggle.IsVisible = last != null && (last.HasCollapsed ||
                last.FirstTextSourceIndex + last.Length < brief.Length);
        };
        panel.Children.Add(V(2, text, toggle));
    }
}
