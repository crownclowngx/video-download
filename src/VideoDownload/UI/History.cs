using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    // 勾选和连选起点独立于控件。页面重绘后只重建视图，不把新归档的任务加入选择。
    private sealed class HistoryBatch
    {
        public HashSet<Guid> Selected { get; } = [];
        public Guid? Anchor;
        public Job[] Rows = [];
        public Action Refresh = () => { };

        public Job[] Chosen() => Rows.Where(j => Selected.Contains(j.Id)).ToArray();

        public void Select(Job[] range, bool value)
        {
            Anchor = null;
            foreach (var job in range)
                if (value) Selected.Add(job.Id);
                else Selected.Remove(job.Id);
            Refresh();
        }

        public void Toggle(Job job, bool extend)
        {
            int start = extend ? Array.FindIndex(Rows, j => j.Id == Anchor) : -1;
            if (start >= 0)
            {
                int end = Array.IndexOf(Rows, job);
                for (int i = Math.Min(start, end); i <= Math.Max(start, end); i++)
                    Selected.Add(Rows[i].Id);
            }
            else
            {
                Anchor = job.Id;
                if (!Selected.Add(job.Id)) Selected.Remove(job.Id);
            }
            Refresh();
        }
    }

    private HistoryBatch? historyBatch;
    private Action? refreshHistory;
    private TextBlock? historyNotice;

    private void SetHistoryMode(bool active)
    {
        historyBatch = active ? new() : null;
        Draw();
    }

    private bool HistoryShortcut(KeyEventArgs e)
    {
        if (historyBatch is not { } batch || e.Source is TextBox) return false;
        if (e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None)
            _ = RemoveSelectedHistory();
        else if (e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control)
            batch.Select(batch.Rows, true);
        else if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
            HistoryFeedback("请先退出批量选择，再修改搜索条件。");
        else return false;
        e.Handled = true;
        return true;
    }

    private Control HistoryPage(StackPanel tools)
    {
        var batch = historyBatch;
        var count = T("", 13, "SecondaryText");
        var heading = H(12, T(titles[1], narrow ? 21 : 24, "Text", true), count);
        var enter = B("批量选择", () => SetHistoryMode(true), "select", "outline");
        tools.Children.Add(enter);
        var list = NewList();
        var rows = items!.Children;
        historyNotice = Wrap("", "Accent", 13);
        historyNotice.IsVisible = false;
        historyNotice.Margin = new Thickness(2, 6);
        Control header;
        Control toolbar = new Border();
        var checks = new List<Action>();
        if (batch == null)
        {
            header = Col("*,Auto", heading, tools);
            if (!searchOpen)
                Dispatcher.UIThread.Post(() => { if (dismiss == null) enter.Focus(); }, DispatcherPriority.Loaded);
        }
        else
        {
            var scope = T(searchText == "" ? "" : $"搜索结果「{searchText}」", 13, "SecondaryText");
            scope.HorizontalAlignment = HorizontalAlignment.Right;
            ToolTip.SetTip(scope, scope.Text);
            header = Col("Auto,*,Auto", heading, scope, B("退出批量", () => SetHistoryMode(false), "close"));
            var all = Check(searchText == "" ? "全选" : "全选搜索结果", false,
                _ => batch.Select(batch.Rows, batch.Selected.Count != batch.Rows.Length));
            var selected = T("", 14, "Accent", true);
            var copy = B("复制文件路径", () => _ = CopyHistoryPaths(batch), "copy", "outline");
            var remove = DangerButton("移除记录", () => _ = RemoveSelectedHistory(), "minusCircle");
            var noFiles = T("所选记录没有已完成文件", 13, "SecondaryText");
            var divider = new Border { Width = 1, Height = 18, Background = C("Border") };
            toolbar = Line(Pad(Col("Auto,*,Auto", H(16, all, divider, selected),
                Pad(noFiles, 12), H(8, copy, remove)), 0, 10));
            batch.Refresh = () =>
            {
                int n = batch.Selected.Count;
                all.IsChecked = n == 0 ? false : n == batch.Rows.Length ? true : null;
                all.IsEnabled = batch.Rows.Length > 0;
                selected.Text = $"已选 {n} 条";
                remove.IsEnabled = n > 0;
                copy.IsEnabled = n > 0 && HistoryPaths(batch).Any();
                noFiles.IsVisible = n > 0 && !copy.IsEnabled;
                foreach (var update in checks) update();
            };
            Dispatcher.UIThread.Post(() => { if (dismiss == null) all.Focus(); }, DispatcherPriority.Loaded);
        }

        Job[]? previous = null;
        string? term = null;
        refreshHistory = () =>
        {
            var completed = queue.Jobs.Where(j => j.Finished != null && Matches(j))
                .OrderByDescending(j => j.Finished).ToArray();
            if (previous != null && previous.SequenceEqual(completed) && term == searchText) return;
            previous = completed;
            term = searchText;
            rows.Clear();
            checks.Clear();
            count.Text = (term == "" ? "共 " : "匹配 ") + completed.Length + " 条";
            enter.IsEnabled = completed.Length > 0;
            if (batch != null)
            {
                batch.Rows = completed;
                batch.Selected.IntersectWith(completed.Select(j => j.Id));
            }
            foreach (var group in completed.GroupBy(j => j.Finished!.Value.Date))
            {
                var day = group.Key.ToString("yyyy 年 M 月 d 日");
                if (batch == null)
                    rows.Add(Pad(T(day, 14, "SecondaryText", true), 0, 15));
                else
                {
                    var jobs = group.ToArray();
                    var date = Check(day, false, _ => batch.Select(jobs, jobs.Any(j => !batch.Selected.Contains(j.Id))));
                    var number = T("", 13, "SecondaryText");
                    rows.Add(Line(Pad(H(10, date, number), 0, 8)));
                    checks.Add(() =>
                    {
                        int n = jobs.Count(j => batch.Selected.Contains(j.Id));
                        date.IsChecked = n == 0 ? false : n == jobs.Length ? true : null;
                        number.Text = $"{n} / {jobs.Length}";
                    });
                }
                foreach (var job in group) rows.Add(HistoryRow(job, batch, checks));
            }
            batch?.Refresh();
        };
        UpdateList();
        return Rows(narrow ? "76,Auto,Auto,Auto,*" : "90,Auto,Auto,Auto,*",
            Line(header), toolbar, Notice(), historyNotice, list);
    }

    private Control HistoryRow(Job job, HistoryBatch? batch, List<Action> checks)
    {
        var title = T(job.Title, 16, "Text", true);
        ToolTip.SetTip(title, job.Title);
        var source = sites.All.GetValueOrDefault(job.Site)?.Name ?? job.Site;
        var info = $"{source}  ·  {job.Files.Count(f => f.State == Status.Completed)} 个文件  ·  {Bytes(job.Files.Sum(f => f.Length))}";
        if (searchText != "" && !job.Title.Contains(searchText, StringComparison.OrdinalIgnoreCase)
            && !job.Source.Contains(searchText, StringComparison.OrdinalIgnoreCase))
        {
            var match = job.Files.Select(f => Path.GetFileName(f.Output.Path))
                .FirstOrDefault(name => name.Contains(searchText, StringComparison.OrdinalIgnoreCase));
            if (match != null) info += "  ·  匹配文件 " + match;
        }
        var meta = T(info, 13, "SecondaryText");
        ToolTip.SetTip(meta, info);
        var text = V(6, title, meta);
        text.VerticalAlignment = VerticalAlignment.Center;
        var cover = Cover(job.Cover, 104, new QueueArtwork(job.Id));
        var time = T($"{job.Finished:HH:mm}", 13, "SecondaryText");
        if (batch == null)
        {
            var actions = H(8, B("打开目录", () => Open(job.Directory), "folder", "outline"),
                B("再次下载", () => _ = Parse(job.Source, job.Files.Select(f => f.Output), sourceSite: job.Site),
                    "retry", "muted"),
                B("", () => Details(job), "more", "muted", "查看记录"));
            return Line(Pad(Col("Auto,*,Auto,Auto", cover, Pad(text, 18), Pad(time, 14), actions), 0, 16));
        }

        bool shift = false;
        var check = Check("", batch.Selected.Contains(job.Id), _ =>
        {
            batch.Toggle(job, shift);
            shift = false;
        });
        check.KeyDown += (_, _) => shift = false;
        check.MinWidth = 0;
        AutomationProperties.SetName(check, $"{job.Finished:yyyy 年 M 月 d 日 HH:mm} {job.Title}");
        var content = Pad(Col("Auto,*,Auto", cover, Pad(text, 18), Pad(time, 14)), 0, 16);
        content.Background = Brushes.Transparent;
        var line = Line(Col("34,*", check, content));
        line.AddHandler(PointerPressedEvent, (_, e) => shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift),
            RoutingStrategies.Tunnel);
        content.Tapped += (_, _) =>
        {
            check.Focus();
            batch.Toggle(job, shift);
            shift = false;
        };
        var tint = new SolidColorBrush(((SolidColorBrush)C("Progress")).Color, .06);
        void Highlight() => line.Background = check.IsChecked == true ? tint
            : line.IsPointerOver ? C("Hover") : Brushes.Transparent;
        line.PointerEntered += (_, _) => Highlight();
        line.PointerExited += (_, _) => Highlight();
        checks.Add(() =>
        {
            check.IsChecked = batch.Selected.Contains(job.Id);
            Highlight();
        });
        return line;
    }

    private static IEnumerable<string> HistoryPaths(HistoryBatch batch) =>
        batch.Rows.Where(j => batch.Selected.Contains(j.Id)).SelectMany(j => j.Files)
            .Where(f => f.State == Status.Completed && !string.IsNullOrWhiteSpace(f.Output.Path))
            .Select(f => f.Output.Path)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private async Task CopyHistoryPaths(HistoryBatch batch)
    {
        var paths = HistoryPaths(batch).ToArray();
        if (paths.Length == 0) return;
        try
        {
            if (Clipboard == null) throw new InvalidOperationException();
            await Clipboard.SetTextAsync(string.Join(Environment.NewLine, paths));
            if (batch == historyBatch) HistoryFeedback($"已复制 {paths.Length} 个文件路径。");
        }
        catch (Exception)
        {
            if (batch == historyBatch) HistoryFeedback("无法写入剪贴板，请重试。", true);
        }
    }

    private async Task RemoveSelectedHistory()
    {
        if (historyBatch is not { } batch || batch.Selected.Count == 0 || dismiss != null) return;
        await ConfirmHistoryRemoval(batch.Chosen());
    }

    private async Task<bool> ConfirmHistoryRemoval(Job[] jobs)
    {
        var ids = jobs.Select(j => j.Id).ToArray();
        int files = jobs.Sum(j => j.Files.Count(f => f.State == Status.Completed));
        var scope = jobs.Length == queue.Jobs.Count(j => j.Finished != null) ? "全部历史记录"
            : searchText == "" ? "所选历史记录" : "当前搜索结果中的记录";
        if (!await Dialog($"移除 {ids.Length} 条历史记录？",
            V(12, Line(Pad(T($"{scope}  ·  涉及 {files} 个已完成文件", 14, "SecondaryText"), 0, 8)),
                Wrap("已下载的文件会保留。整条记录及其文件明细将被移除，无法撤销。", "Text"),
                Wrap("今后下载相同内容时，拾流可能无法自动跳过已下载的文件，仍会检查同名冲突。", size: 13)),
            $"移除 {ids.Length} 条记录", "取消", 590, destructive: true) || closing)
            return false;

        switch (queue.RemoveHistory(ids))
        {
            case QueueResult.Applied:
                if (historyBatch != null) SetHistoryMode(false);
                HistoryFeedback($"已移除 {ids.Length} 条历史记录，文件已保留。");
                return true;
            case QueueResult.Stale:
                UpdateList();
                HistoryFeedback("部分记录已变化，请重新核对。", true);
                break;
            case QueueResult.SaveFailed:
                HistoryFeedback("未移除任何记录。请检查保存位置后重试。", true);
                break;
        }
        return false;
    }

    private void HistoryFeedback(string text, bool error = false)
    {
        if (historyNotice is not { } notice) return;
        notice.Text = text;
        notice.Foreground = C(error ? "Error" : "Accent");
        notice.IsVisible = true;
        if (!error)
            DispatcherTimer.RunOnce(() =>
            {
                if (notice.Text == text) notice.IsVisible = false;
            }, TimeSpan.FromSeconds(4));
    }
}
