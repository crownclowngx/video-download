using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VideoDownload.Optimization;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    private sealed class ClipDraft(Scan scan, string title, Recipe options)
    {
        public Scan Source { get; } = scan;
        public string Title { get; } = title;
        public Recipe Options = options;
        public HashSet<Clip> Selection = [];
        public HashSet<string> Closed = [];
        public bool Find, Advanced;
        public string Query = "";
        public Vector TreeOffset, OptionsOffset;
        public TrialSample? Sample;
        public Clip? Trial;
        public double Start;
    }

    private ClipDraft? clipDraft;
    private void CloseClipDraft()
    {
        clipDraft = null;
        message = "";
        Draw();
    }

    private async Task PickClips(bool folder)
    {
        try
        {
            string[] paths = folder
                ? (await StorageProvider.OpenFolderPickerAsync(new() { Title = "选择课程目录" }))
                    .Select(x => x.TryGetLocalPath()).OfType<string>().ToArray()
                : (await StorageProvider.OpenFilePickerAsync(new()
                {
                    Title = "选择视频",
                    AllowMultiple = true,
                    FileTypeFilter = [new("视频")
                    { Patterns=["*.mp4","*.mkv","*.mov","*.webm","*.m4v","*.flv","*.ts","*.avi","*.wmv","*.mpg","*.mpeg"] }]
                }))
                    .Select(x => x.TryGetLocalPath()).OfType<string>().ToArray();
            if (paths.Length > 0) await LoadClips(paths);
        }
        catch (Exception ex) { if (!closing) await Tell("无法选择视频", LocalData.Reason(ex)); }
    }

    private async Task LoadClips(string[] paths)
    {
        if (optimizations == null || busy != null || closing) return;
        if (paths.Length > 1 && paths.Any(Directory.Exists))
        {
            await Tell("请单独添加一个文件夹", "多选时请仅选择视频文件。");
            return;
        }
        var status = T("读取本地媒体信息…", 13, "SecondaryText");
        await Run("正在扫描视频", async ct =>
        {
            var scan = await optimizations.Processor.Scan(paths, new Progress<string>(s => status.Text = s), ct);
            ct.ThrowIfCancellationRequested();
            if (scan.Files.Count == 0) throw new InvalidDataException("未找到可读取的视频，请检查视频格式、旋转方向或目录权限。");
            var previous = optimizations.Batches.LastOrDefault()?.Settings ?? new Recipe();
            if (previous.Location == Destination.Custom) previous = previous with { Location = Destination.Original, Folder = "" };
            previous = previous with { Device = -1, Hardware = false };
            var known = optimizations.Batches.SelectMany(b => b.Files).Select(f => f.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool folder = Directory.Exists(paths[0]);
            string name = folder ? Path.GetFileName(scan.Root) : scan.Files.Count == 1 ? scan.Files[0].Name : $"{scan.Files[0].Name} 等 {scan.Files.Count} 个视频";
            var draft = new ClipDraft(scan, name == "" ? scan.Root : name, previous);
            foreach (var file in scan.Files)
            {
                if (folder && (known.Contains(file.Source) || System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileNameWithoutExtension(file.Name), @"-优化( \(\d+\))?$")))
                    scan.Issues.Add("疑似优化成品，默认不勾选 · " + file.Relative);
                else draft.Selection.Add(file);
            }
            clipDraft = draft;
        }, status);
        if (message != "" && !closing) await Tell("扫描未完成", message);
    }

    private sealed record ClipRow(string Folder, Clip? File, int Depth, List<Clip> Children);

    private Control ClipPicker(ClipDraft d)
    {
        var back = H(8, B("", CloseClipDraft, "back", "muted", "返回优化队列"), B("视频优化", CloseClipDraft, "", "muted"),
            T("/", 13, "SecondaryText"), T("新建优化任务", 13, "Text", true));
        back.Height = compact ? 43 : 54;
        var source = d.Source;
        var actions = H(8);
        if (source.Issues.Count > 0) actions.Children.Add(B($"扫描提示 {source.Issues.Count}", () => _ = Tell("扫描提示", string.Join("\n", source.Issues)), "alert", "muted"));
        actions.Children.Add(B("重新选择", async () =>
        {
            if (await Tell("重新选择来源", "成功读取新目录后将放弃当前草稿。", "选择目录")) await PickClips(true);
        }, "folder", "outline"));
        var summary = V(5, T(d.Title, compact ? 21 : 24, "Text", true),
            T($"{source.Root}   ·   {source.Files.Count} 个视频   ·   {ClipDuration(source.Files.Sum(f => f.Seconds))}", 13, "SecondaryText"));
        summary.VerticalAlignment = VerticalAlignment.Center;
        var intro = Col("Auto,*,Auto", ClipCover(source.Files[0], 92), Pad(summary, 14), actions);
        intro.Margin = new Thickness(0, 0, 0, compact ? 10 : 20);
        var count = T("", 14, "Text", true);
        var sample = Wrap("", "SecondaryText", 13);
        var previewButton = B("试优化 10 秒", () => _ = Trial(d), "video", "soft");
        var submit = B("加入优化队列", () => _ = SubmitClips(d), "", "primary");
        var footer = Col("*,Auto", count, H(10, previewButton, B("取消", CloseClipDraft, "", "outline"), submit));
        footer.MinHeight = compact ? 62 : 68;
        var nodes = new ItemsControl();
        var tree = Scroll(nodes);
        var toolbar = H(4);
        var folders = new Dictionary<string, List<Clip>>();
        foreach (var f in source.Files)
        {
            for (var dir = Path.GetDirectoryName(f.Relative); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
            {
                if (!folders.TryGetValue(dir, out var list)) folders[dir] = list = [];
                list.Add(f);
            }
        }
        void Update()
        {
            var selected = d.Selection;
            count.Text = $"已选 {selected.Count} 个视频   ·   {ClipDuration(selected.Sum(f => f.Seconds))}   ·   {Bytes(selected.Sum(f => f.Bytes))}";
            previewButton.IsEnabled = selected.Count > 0;
            var first = source.Files.FirstOrDefault(selected.Contains);
            try
            {
                var path = first == null ? "" : d.Options.Target(first, source.Root);
                sample.Text = first == null ? "请先勾选视频" : $"输出示例   {first.Height}p → {first.Height * d.Options.Scale}p\n{Path.GetFileName(path)}";
                if (first != null)
                {
                    var estimate = selected.Sum(f => Capacity.Estimate(f, d.Options, d.Sample?.EngineKey ?? "", d.Sample));
                    sample.Text += $"\n预计成品共 {Bytes(estimate)}";
                    if (d.Sample is { Speed: > 0 } trial && selected.All(f => trial.Matches(f, d.Options, trial.EngineKey)))
                        sample.Text += " · 约 " + EstimatedTime(selected.Sum(f => f.Weight) / trial.Speed);
                    if (selected.Any(f => Capacity.Large(f, d.Options))) sample.Text += "\n超过 4K，建议先试片检查显存";
                }
                ToolTip.SetTip(sample, path);
                submit.IsEnabled = first != null && d.Options.Valid;
                sample.Foreground = C("SecondaryText");
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException)
            {
                sample.Text = ex.Message; sample.Foreground = C("Error"); submit.IsEnabled = false;
            }
        }
        void Populate()
        {
            var rows = new List<ClipRow>();
            var shown = new HashSet<string>();
            foreach (var f in source.Files.Where(x => x.Relative.Contains(d.Query, StringComparison.OrdinalIgnoreCase)))
            {
                string dir = "";
                int depth = 0;
                bool hidden = false;
                foreach (var part in f.Relative.Split(Path.DirectorySeparatorChar).SkipLast(1))
                {
                    dir = Path.Combine(dir, part);
                    if (shown.Add(dir)) rows.Add(new(dir, null, depth, folders[dir]));
                    if (d.Query == "" && d.Closed.Contains(dir)) { hidden = true; break; }
                    depth++;
                }
                if (!hidden) rows.Add(new(dir, f, depth, []));
            }
            var old = tree.Offset;
            nodes.ItemsSource = rows;
            if (rows.Count == 0) nodes.ItemsSource = null;
            Dispatcher.UIThread.Post(() => tree.Offset = old, DispatcherPriority.Loaded);
            Update();
        }
        void Select(IEnumerable<Clip> files, bool value)
        {
            if (value) d.Selection.UnionWith(files); else d.Selection.ExceptWith(files);
            Populate();
        }
        Control Row(ClipRow row)
        {
            Control line;
            if (row.File is { } f)
            {
                var check = Check("", d.Selection.Contains(f), v => Select([f], v));
                var name = B(f.Name, () => Select([f], !d.Selection.Contains(f)));
                name.Padding = new Thickness(4, 0);
                name.HorizontalContentAlignment = HorizontalAlignment.Left;
                ToolTip.SetTip(name, f.Source);
                line = Col("Auto,22,*,58,68", check, Icon("video", "SecondaryText", 16), name, T(f.Height + "p", 13, "SecondaryText"), T(ClipDuration(f.Seconds), 13, "SecondaryText"));
                line.MinHeight = compact ? 38 : 43;
            }
            else
            {
                var n = row.Children.Count(d.Selection.Contains);
                bool? chosen = n == 0 ? false : n == row.Children.Count ? true : null;
                var arrow = B("", () =>
                {
                    if (!d.Closed.Add(row.Folder)) d.Closed.Remove(row.Folder);
                    Populate();
                }, d.Closed.Contains(row.Folder) && d.Query == "" ? "chev" : "down", "muted", "展开或收起 " + row.Folder);
                arrow.IsEnabled = d.Query == "";
                var name = B(Path.GetFileName(row.Folder), () => Select(row.Children, chosen != true), "folder");
                name.HorizontalContentAlignment = HorizontalAlignment.Left;
                name.Padding = new Thickness(0);
                ToolTip.SetTip(name, row.Folder);
                line = Line(Col("Auto,Auto,*,70", arrow, Check("", chosen, v => Select(row.Children, v)), name,
                    T($"{n} / {row.Children.Count}", 13, "SecondaryText")), true);
                line.MinHeight = compact ? 42 : 49;
            }
            line.Margin = new Thickness(Math.Min(120, row.Depth * (narrow ? 14 : 23) + (row.File == null ? 0 : 12)), 0, 0, 0);
            return line;
        }
        Virtualize<ClipRow>(nodes, Row);
        if (d.Find)
        {
            var search = new TextBox { Text = d.Query, PlaceholderText = "搜索视频", Width = 215 };
            search.TextChanged += (_, _) => { d.Query = search.Text ?? ""; Populate(); };
            toolbar.Children.Add(search);
            Dispatcher.UIThread.Post(() => search.Focus());
        }
        else
        {
            toolbar.Children.AddRange([
                B("全部选择",()=>Select(source.Files,true),"","soft"),
                B("仅低清视频",()=>{d.Selection.Clear();Select(source.Files.Where(f=>f.Height<720),true);},"","flat","仅选择低于 720p 的视频"),
                B("清空",()=>Select(source.Files,false),"","muted")
            ]);
        }
        var tools = Col("*,Auto", toolbar, B("", ToggleClipSearch, d.Find ? "close" : "search", "muted", "搜索视频"));
        tools.Height = compact ? 48 : 62;
        var left = Rows("Auto,*", tools, tree);
        left.Margin = new Thickness(0, 0, 18, 0);
        var panel = RecipePanel(d, sample, Update);
        panel.Margin = new Thickness(0, 0, 12, 12);
        var right = Scroll(panel);
        var sheet = Col(narrow ? "*,310" : "*,340", left, new Border
        {
            Padding = new Thickness(18, compact ? 10 : 20, 0, 0),
            BorderBrush = C("Divider"),
            BorderThickness = new Thickness(1, 0, 0, 0),
            Child = right
        });
        var pos = d.TreeOffset;
        var opt = d.OptionsOffset;
        Populate();
        tree.ScrollChanged += (_, _) => d.TreeOffset = tree.Offset;
        right.ScrollChanged += (_, _) => d.OptionsOffset = right.Offset;
        Dispatcher.UIThread.Post(() => { tree.Offset = pos; right.Offset = opt; }, DispatcherPriority.Loaded);
        return Rows("Auto,Auto,*,Auto", back, intro, Line(Line(sheet, true)), footer);
    }

    private Control RecipePanel(ClipDraft d, TextBlock sample, Action update)
    {
        int width = narrow ? 164 : 185;
        Control Field(string title, Control input) => Col("*,Auto", T(title), input);
        var opt = d.Options;
        var scale = new ContentControl();
        void Scale()
        {
            bool fixedScale = d.Options.Mode == Preset.Camera;
            scale.Content = ChooseIndex(fixedScale ? ["4 倍"] : ["2 倍", "3 倍", "4 倍"], fixedScale ? 0 : d.Options.Scale - 2,
                i => { d.Options = d.Options with { Scale = fixedScale ? 4 : i + 2 }; update(); }, width);
        }
        Scale();
        var mode = ChooseIndex(ClipModes, (int)opt.Mode, i =>
        {
            d.Options = d.Options with { Mode = (Preset)i, Scale = i == 2 ? 4 : 2 };
            Scale(); update();
        }, width);
        var quality = ChooseIndex(ClipQuality, opt.Quality, i => { d.Options = d.Options with { Quality = i }; update(); }, width);
        var cards = engine?.Devices ?? [];
        string[] devices = ["自动选择 · 优先独显", .. cards.Select(c => c.Label)];
        var device = ChooseIndex(devices, Array.FindIndex(cards, c => c.Id == opt.Device) + 1,
            i => { d.Options = d.Options with { Device = i == 0 ? -1 : cards[i - 1].Id }; update(); }, width);
        var codec = ChooseIndex(["H.264", "H.265"], opt.Hevc ? 1 : 0,
            i => { d.Options = d.Options with { Hevc = i == 1 }; update(); }, width);
        var encoder = ChooseIndex(["软件编码", "硬件编码 · 先试片"], opt.Hardware ? 1 : 0,
            i => { d.Options = d.Options with { Hardware = i == 1 }; update(); }, width);
        var advanced = V(7, Field("处理设备", device), Field("视频编码", codec), Field("编码方式", encoder),
            Wrap("MP4 · 保持帧率，优先保留原始音频", size: 13));
        advanced.IsVisible = d.Advanced;
        var toggle = B("更多优化参数", () => { d.Advanced = !d.Advanced; advanced.IsVisible = d.Advanced; }, "down", "muted");
        toggle.HorizontalAlignment = HorizontalAlignment.Left;
        var suffix = new TextBox { Text = opt.Suffix, MaxLength = 32, Width = width };
        suffix.TextChanged += (_, _) => { d.Options = d.Options with { Suffix = suffix.Text ?? "" }; update(); };
        var folder = B("选择输出目录", async () =>
        {
            try
            {
                var result = await StorageProvider.OpenFolderPickerAsync(new() { Title = "选择优化输出目录" });
                if (result.FirstOrDefault()?.TryGetLocalPath() is { } dir)
                {
                    d.Options = d.Options with { Folder = dir }; update();
                }
            }
            catch (Exception ex) { await Tell("无法选择目录", LocalData.Reason(ex)); }
        }, "folder", "outline");
        folder.IsVisible = opt.Location == Destination.Custom;
        var location = ChooseIndex(["与原视频相同", "独立优化目录", "自定义目录"], (int)opt.Location, i =>
        {
            d.Options = d.Options with { Location = (Destination)i };
            folder.IsVisible = i == 2; update();
        }, width);
        return V(compact ? 6 : 11, T("优化设置", 16, "Text", true), Field("优化方案", mode), Field("放大倍率", scale),
            Field("输出画质", quality), toggle, advanced, Line(Pad(T("保存设置", 16, "Text", true), 0, 8), true),
            Field("保存位置", location), folder, Field("文件名后缀", suffix),
            new Border { Child = sample, Padding = new Thickness(10), Background = C("Bar"), CornerRadius = new CornerRadius(7) });
    }

    private async Task<Binding> CheckBinding(Recipe recipe, CancellationToken ct)
    {
        var current = await optimizations!.Processor.Prepare(recipe, ct);
        var previous = engine;
        engine = current.Engine;
        if (previous != null && previous.Pick(recipe).Identity != current.Device.Identity)
            throw new EnvironmentFailure("显卡或驱动已变化，请重新核对处理设备。");
        return current;
    }

    private async Task SubmitClips(ClipDraft d)
    {
        var service = optimizations!;
        var options = d.Options;
        var chosen = d.Source.Files.Where(d.Selection.Contains).ToList();
        Binding? binding = null;
        List<WorkItem> plan = [];
        int conflicts = 0;
        var occupied = service.Occupied();
        bool verified = false;
        await Run("正在核对视频和设备", async ct =>
        {
            binding = await CheckBinding(options, ct);
            if (options.Hardware && (d.Sample == null || d.Sample.EngineKey != binding.Key))
                throw new EnvironmentFailure("请先用当前显卡和硬件编码参数试优化 10 秒，或改用软件编码。");
            plan = await Task.Run(() => Planning.Prepare(d.Source.Root, chosen, options, service.Storage, occupied, false, out conflicts), ct);
            foreach (var f in plan) f.EstimatedBytes = Capacity.Estimate(f.Input, options, binding.Key, d.Sample);
            ct.ThrowIfCancellationRequested();
            verified = true;
        });
        if (closing || clipDraft != d) return;
        if (message != "") { await Tell("无法加入队列", message); return; }
        if (!verified || binding == null || plan.Count == 0) return;
        var estimate = Wrap("", "SecondaryText", 13);
        var skip = Check("跳过重名文件", false, _ => { });
        skip.IsVisible = conflicts > 0;
        var paths = Wrap("", size: 13);
        var lines = Scroll(paths);
        lines.MaxHeight = compact ? 130 : 215;
        List<WorkItem> confirmed = plan;
        void Review()
        {
            confirmed = skip.IsChecked == true ? plan.Where(f => f.Target == options.Target(f.Input, d.Source.Root)).ToList() : plan;
            var high = confirmed.Count(f => Capacity.Large(f.Input, options));
            var time = d.Sample is { Speed: > 0 } trial && confirmed.All(f => trial.Matches(f.Input, options, binding.Key))
                ? " · 约 " + EstimatedTime(confirmed.Sum(f => f.Input.Weight) / trial.Speed) : "";
            string volumes;
            try
            {
                volumes = string.Join("  ", service.Volumes(confirmed).Select(v =>
                    $"{v.Root} 需 {Bytes(v.Required)}，可用 {Bytes(v.Available)}"));
            }
            catch (Exception ex) { volumes = LocalData.Reason(ex); }
            estimate.Text = $"{binding.Device.Label} · {binding.Encoder}\n预计成品 {Bytes(confirmed.Sum(f => f.EstimatedBytes))}{time} · 含队列、暂存及余量\n{volumes}" +
                (high > 0 ? $"\n{high} 个视频超过 4K，显存不足可能失败，建议减小倍率或先试片。" : "");
            paths.Text = string.Join("\n", confirmed.Select(f => $"{f.Input.Width * options.Scale} × {f.Input.Height * options.Scale} · " + f.Target + (f.Input.ConvertAudio ? " · 音轨转为 AAC" : "") + (f.Input.Subtitles ? " · 不输出内嵌字幕" : "")));
        }
        skip.Click += (_, _) => Review();
        Review();
        var warning = conflicts > 0 ? $"{conflicts} 个路径重名，默认追加序号。" : "保留原文件。";
        if (!await Dialog("核对优化清单", V(9, Wrap($"{plan.Count} 个视频 · {options.Scale} 倍放大。{warning}"), estimate, skip, lines),
            "确认加入", "返回修改", 680) || closing) return;
        try
        {
            if (confirmed.Count == 0) { await Tell("已跳过全部文件", "没有新增优化任务。"); return; }
            foreach (var dir in confirmed.Select(f => Path.GetDirectoryName(f.Target)!).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                service.Storage.Check(dir);
                Directory.CreateDirectory(dir);
                using var check = new FileStream(Path.Combine(dir, Path.GetRandomFileName()), FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            var batch = new Batch(d.Title, options, binding.Key, confirmed);
            service.Add(batch);
            revealBatch = batch.Id;
            clipFilter = 0; clipQuery = ""; clipSearch = false;
            CloseClipDraft();
        }
        catch (Exception ex) { await Tell("提交失败", LocalData.Reason(ex)); }
    }
}
