using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    // 按提交时确定的成品路径组织行。目录尚未创建或文件已移走时仍能展示完整任务。
    private sealed class DetailItem(string path, DetailItem? parent = null, Entry? file = null)
    {
        public string Path { get; } = path;
        public DetailItem? Parent { get; } = parent;
        public Entry? File { get; } = file;
        public int Depth { get; } = parent == null ? -1 : parent.Depth + 1;
        public List<DetailItem> Children { get; } = [];
        public List<Entry> Files { get; } = [];
        public bool Expanded { get; set; }

        public IEnumerable<DetailItem> VisibleRows()
        {
            foreach (var child in Children)
            {
                yield return child;
                if (child.Expanded)
                    foreach (var row in child.VisibleRows())
                        yield return row;
            }
        }

        public void Reveal()
        {
            for (var folder = Parent; folder != null; folder = folder.Parent)
                folder.Expanded = true;
        }
    }

    private static DetailItem DetailTree(Job job, Dictionary<Entry, DetailItem> leaves)
    {
        var root = new DetailItem(job.Directory);
        var folders = new Dictionary<string, DetailItem>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        foreach (var file in job.Files)
        {
            var parent = root;
            var relative = Path.GetRelativePath(job.Directory, file.Output.Path);
            var parts = relative.Split(Path.DirectorySeparatorChar);
            for (var i = 0; i < parts.Length - 1; i++)
            {
                var path = Path.Combine(parent.Path, parts[i]);
                if (!folders.TryGetValue(path, out var folder))
                {
                    folder = new(path, parent);
                    parent.Children.Add(folder);
                    folders.Add(path, folder);
                }
                folder.Files.Add(file);
                parent = folder;
            }
            var leaf = new DetailItem(file.Output.Path, parent, file);
            parent.Children.Add(leaf);
            leaves.Add(file, leaf);
        }
        return root;
    }

    // 状态变化时更新已挂载的行。虚拟列表回收行、关闭或替换对话框时一并退订。
    private void WatchQueue(Control view, Action update)
    {
        view.AttachedToVisualTree += (_, _) =>
        {
            queue.Changed += update;
            update();
        };
        view.DetachedFromVisualTree += (_, _) => queue.Changed -= update;
    }

    private static string FileCounts(List<Entry> files)
    {
        var completed = files.Count(f => f.State == Status.Completed);
        var skipped = files.Count(f => f.State == Status.Skipped);
        var blocked = files.Count(f => f.State is Status.Failed or Status.Login or Status.Restart);
        return $"已完成 {completed} / {files.Count} 个文件"
            + (skipped > 0 ? $"   已跳过 {skipped}" : "")
            + (blocked > 0 ? $"   需处理 {blocked}" : "");
    }

    private void Details(Job job, Control? origin = null)
    {
        var leaves = new Dictionary<Entry, DetailItem>();
        var root = DetailTree(job, leaves);
        var initial =
            job.Active ?? job.Files.FirstOrDefault(f => !f.Done) ?? job.Files.FirstOrDefault();
        if (initial != null)
            leaves[initial].Reveal();
        var rows = root.VisibleRows().ToList();
        var list = new ItemsControl { ItemsSource = rows };
        var tree = Scroll(list);
        Virtualize<DetailItem>(list, Row);
        tree.MaxHeight = Math.Clamp(Bounds.Height - 345, 230, 470);
        tree.MinHeight = 90;

        void Show(DetailItem item)
        {
            var index = rows.IndexOf(item);
            if (index < 0)
            {
                item.Reveal();
                rows = root.VisibleRows().ToList();
                list.ItemsSource = rows;
                index = rows.IndexOf(item);
            }
            Dispatcher.UIThread.Post(() =>
            {
                if (TopLevel.GetTopLevel(list) != null && index >= 0 && index < rows.Count)
                    list.ScrollIntoView(index);
            }, DispatcherPriority.Loaded);
        }

        Control Row(DetailItem item)
        {
            var depth = Math.Min(item.Depth * 18, 180);
            if (item.File is { } file)
                return Line(
                    new Border
                    {
                        Padding = new Thickness(depth + 6, 6, 12, 6),
                        Child = FileRow(job, file),
                    }
                );

            var label = T(Path.GetFileName(item.Path), 14, "Text", true);
            var status = T("", 12, "SecondaryText");
            var expand = B("", () =>
            {
                var offset = tree.Offset;
                item.Expanded = !item.Expanded;
                rows = root.VisibleRows().ToList();
                list.ItemsSource = rows;
                tree.Offset = offset;
            }, hint: (item.Expanded ? "折叠 " : "展开 ") + item.Path);
            expand.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            expand.HorizontalAlignment = HorizontalAlignment.Stretch;
            expand.Padding = new Thickness(depth + 4, 5, 12, 5);
            expand.Content = Col(
                "Auto,*,Auto",
                H(7, Icon(item.Expanded ? "down" : "chev", "SecondaryText", 14), Icon("folder")),
                Pad(label, 8),
                status
            );
            WatchQueue(expand, () =>
            {
                var active = item.Files.Any(f => f.State == Status.Running);
                status.Text = (active ? "进行中   " : "") + FileCounts(item.Files);
                status.Foreground = C(active ? "Accent" : "SecondaryText");
            });
            return Line(expand);
        }

        var title = T(job.Title, 16, "Text", true);
        ToolTip.SetTip(title, job.Title);
        var directory = T(job.Directory, 13, "SecondaryText");
        ToolTip.SetTip(directory, job.Directory);
        var summary = T("", 13, "SecondaryText");
        var locate = B("定位当前", () =>
        {
            if (job.Active is { } active)
                Show(leaves[active]);
        }, "down", "soft");
        var remove = B(
            "取消任务",
            async () =>
            {
                if (job.Finished != null)
                {
                    if (!await ConfirmHistoryRemoval([job]) && !closing && queue.Jobs.Contains(job))
                        Details(job);
                }
                else if (await Tell("确认移除？", "将清除该任务的临时进度，保留已保存的成品文件。", "移除")
                         && job.Finished == null)
                    await queue.Remove(job);
            },
            "",
            "error"
        );
        var bottom = H(10, B("打开目录", () => Open(job.Directory), "folder", "outline"), remove);
        var content = V(
            10,
            title,
            Col("Auto,*", Icon("folder"), Pad(directory, 7)),
            Notice(storageOnly: true),
            Line(Col("*,Auto", summary, locate)),
            tree,
            bottom
        );
        WatchQueue(content, () =>
        {
            summary.Text = FileCounts(job.Files);
            locate.IsVisible = job.Active != null;
            remove.IsVisible = !locate.IsVisible;
            var caption = job.Finished == null ? "取消任务" : "移除记录";
            ((TextBlock)remove.Content!).Text = caption;
            Avalonia.Automation.AutomationProperties.SetName(remove, caption);
        });
        _ = Dialog("文件明细", content, null, "关闭", 720, origin);
        if (initial != null)
            Show(leaves[initial]);
    }

    private Control FileRow(Job job, Entry file)
    {
        var path = file.Output.Path;
        var name = T(Path.GetFileName(path));
        ToolTip.SetTip(name, path);
        var actions = H(4);
        var status = T("", 13);
        var icon = Icon(file.Output.Options.Media != null ? "video" : "file");
        var info = V(4, Col("Auto,*,Auto", icon, Pad(name, 8), status));
        var row = Col("*,Auto", info, actions);
        Status? previous = null;
        WatchQueue(row, () =>
        {
            if (previous == file.State)
                return;
            previous = file.State;
            while (info.Children.Count > 1)
                info.Children.RemoveAt(1);
            actions.Children.Clear();
            var running = file.State == Status.Running;
            var blocked = file.State is Status.Failed or Status.Login or Status.Restart;
            status.Foreground = C(running ? "Accent" : blocked ? "Error" : "SecondaryText");
            status.Text = file.State switch
            {
                Status.Completed => File.Exists(path) ? $"已完成   {Bytes(file.Length)}" : "文件已移走",
                Status.Skipped => "已跳过",
                Status.Paused => "已暂停",
                Status.Waiting => "等待中",
                Status.Login => "需要登录",
                Status.Restart => "需重新下载",
                Status.Failed => "下载失败",
                _ => "正在准备",
            };
            if (running || file.State == Status.Paused && file.Progress is { } paused &&
                (paused.Received > 0 || paused.Recovery == Recovery.Segment && paused.Stage.Length > 0))
                info.Children.Add(FileProgress(file, status));
            if ((blocked || file.State == Status.Paused) && file.Error.Length > 0)
                info.Children.Add(Wrap(file.Error, "Error", 13));
            if (file.State is Status.Failed or Status.Paused)
                actions.Children.Add(B("重试", () =>
                {
                    queue.RetryFile(job.Id, file.Id);
                }, "", "soft"));
            if (!file.Done && !running)
                actions.Children.Add(B("跳过", async () =>
                {
                    if (await Tell("跳过这个文件？", "已完成文件会保留，此文件的临时进度将清除。", "跳过"))
                        await queue.Skip(job, file);
                }, "", "muted"));
            if (running || file.State == Status.Completed)
                actions.Children.Add(
                    B("", () => Open(Path.GetDirectoryName(path)!), "folder", "muted", "打开所在目录")
                );
        });
        return row;
    }

    private Control FileProgress(Entry file, TextBlock status)
    {
        var running = file.State == Status.Running;
        var bar = ProgressStrip(running ? "Progress" : "Paused");
        var percent = T("", 13, running ? "Accent" : "SecondaryText", true);
        var size = T("", 12, "SecondaryText");
        var speed = T("", 12, "SecondaryText");
        var metrics = Col("*,Auto", size, speed);
        var view = V(3, Col("*,Auto", bar, Pad(percent, 8)), metrics);
        Transfer? last = null;
        TransferPhase? previousPhase = null;
        void Refresh(object? sender, EventArgs args)
        {
            var phase = file.Phase;
            if (file.Progress is not { } p || (p == last && phase == previousPhase))
                return;
            last = p;
            previousPhase = phase;
            if (running)
            {
                status.Text = PhaseName(phase);
                ToolTip.SetTip(status, phase == TransferPhase.WaitingForConnection ? null : p.Stage);
            }
            var known = p.Total is > 0;
            bar.IsIndeterminate = running && !known && phase != TransferPhase.WaitingForConnection;
            bar.IsVisible = known || bar.IsIndeterminate;
            var fraction = known ? Math.Clamp((double)p.Received / p.Total!.Value, 0, 1) : 0;
            bar.Value = fraction;
            // 分段来源可提供计数说明。只展示原文，不解析文案或用分片数推算字节速度。
            percent.Text = known ? $"{fraction:P1}" : p.Recovery == Recovery.Segment ? p.Stage : "";
            size.Text = known ? $"{Bytes(p.Received)} / {Bytes(p.Total!.Value)}"
                : p.Received > 0 ? $"已接收 {Bytes(p.Received)}" : "";
            speed.Text = running && phase == TransferPhase.Downloading && p.Speed > 0
                ? Bytes(p.Speed) + "/s" + (Remaining(p) is { } eta ? "     " + eta : "")
                : "";
            metrics.IsVisible = size.Text != "" || speed.Text != "";
        }
        Refresh(null, EventArgs.Empty);
        if (running)
        {
            if (!reduceMotion) Motion.Smooth(bar);
            view.AttachedToVisualTree += (_, _) => timer.Tick += Refresh;
            view.DetachedFromVisualTree += (_, _) => timer.Tick -= Refresh;
        }
        return view;
    }
}
