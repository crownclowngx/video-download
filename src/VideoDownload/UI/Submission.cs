using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    /// <summary>
    /// 按已发现的实际文件类型生成右栏。总开关暂时隐藏类型，保留用户在树内逐个取消的例外。
    /// 只有选中媒体时才显示编码和封装选项，切换仅音频时清除不再适用的视频限制。
    /// </summary>
    private Control OptionsPanel(Selection s, List<(Node Node, Output Output)> plan)
    {
        var panel = V(9, T("下载内容", 16, "Text", true));
        // 为滚动条留出点击空间，窄窗口下也不遮挡下拉框。
        panel.Margin = new Thickness(0, 14, 12, 16);
        var rows = panel.Children;
        var o = s.Options;
        void Change(Options value)
        {
            s.Options = value;
            message = "";
            Draw();
        }
        var media = plan.Any(p => p.Output.File.Media);
        var groups = s.Nodes.Where(n => n.File != null).GroupBy(n => n.File!.Type).ToArray();
        foreach (var group in groups)
        {
            var key = group.Key;
            var enabled = !s.HiddenTypes.Contains(key);
            var check = Check(
                key,
                enabled,
                on =>
                {
                    if (on)
                    {
                        s.HiddenTypes.Remove(key);
                    }
                    else
                        s.HiddenTypes.Add(key);
                    Draw();
                }
            );
            string[] modes = ["视频 + 音频", "仅视频", "仅音频"];
            Control value =
                group.First().File!.Media && enabled
                    ? Choose(
                        modes,
                        modes[(int)o.Mode],
                        m =>
                        {
                            var mode = (MediaMode)Array.IndexOf(modes, m);
                            Change(
                                o with
                                {
                                    Mode = mode,
                                    Codec = mode == MediaMode.Audio ? "" : o.Codec,
                                    Range = mode == MediaMode.Audio ? "" : o.Range,
                                    Audio = mode == MediaMode.Video ? "" : o.Audio,
                                }
                            );
                        }
                    )
                    : T(
                        $"{plan.Count(p => p.Output.File.Type == key)} / {group.Count()}",
                        13,
                        "SecondaryText"
                    );
            rows.Add(Col("*,Auto", check, value));
        }
        var flags = s.Effective();
        foreach (
            var type in s
                .Nodes.Where(n => flags[n.Id] && n.Load != null && n.OptionalType != null)
                .Select(n => n.OptionalType!)
                .Distinct()
                .Except(groups.Select(g => g.Key))
        )
        {
            rows.Add(
                Col(
                    "*,Auto",
                    Check(
                        type,
                        !s.HiddenTypes.Contains(type),
                        on =>
                        {
                            if (on)
                                s.HiddenTypes.Remove(type);
                            else
                                s.HiddenTypes.Add(type);
                            message = "";
                            Draw();
                        }
                    ),
                    T("待查询", 13, "SecondaryText")
                )
            );
        }
        void Combo(string label, string[] values, string current, Action<string> change) =>
            rows.Add(
                Col(
                    "*,Auto",
                    T(label),
                    Choose(values.Append(current).Distinct().ToArray(), current, change)
                )
            );
        void Spec(string label, string[]? values, string current, Action<string> change)
        {
            if (values is not { Length: > 0 } && current == "")
                return;
            Combo(
                label,
                ["自动", .. values ?? []],
                current == "" ? "自动" : current,
                v => change(v == "自动" ? "" : v)
            );
        }
        if (media)
        {
            if (o.Mode != MediaMode.Audio)
            {
                // 只展示样本实际返回的分辨率。已保存的上限由 Combo 保留，
                // 切换资源时不会在用户不知情的情况下把上限改成“最佳可用”。
                var heights = (capability?.Heights ?? [])
                    .Where(h => h > 0)
                    .Distinct()
                    .OrderDescending();
                Combo(
                    "视频清晰度",
                    ["最佳可用", .. heights.Select(h => $"最高 {h}p")],
                    o.MaxHeight == 0 ? "最佳可用" : $"最高 {o.MaxHeight}p",
                    v => Change(o with { MaxHeight = v == "最佳可用" ? 0 : int.Parse(v[3..^1]) })
                );
            }
            rows.Add(
                B(
                    "更多媒体选项",
                    () =>
                    {
                        advanced = !advanced;
                        Draw();
                    },
                    advanced ? "down" : "chev",
                    "muted"
                )
            );
            if (advanced)
            {
                if (o.Mode != MediaMode.Audio)
                {
                    Combo(
                        "输出容器",
                        ["MP4", "MKV"],
                        o.Container,
                        v => Change(o with { Container = v })
                    );
                    Spec(
                        "视频编码",
                        capability?.Codecs,
                        o.Codec,
                        v => Change(o with { Codec = v })
                    );
                    Spec(
                        "动态范围",
                        capability?.Ranges,
                        o.Range,
                        v => Change(o with { Range = v })
                    );
                }
                if (o.Mode != MediaMode.Video)
                    Spec("音频编码", capability?.Audio, o.Audio, v => Change(o with { Audio = v }));
            }
        }
        if (
            needsLogin != null
            || media && o.Mode != MediaMode.Audio && capability?.Access == Access.Suggested
        )
        {
            var hint = needsLogin != null ? "部分内容需要登录" : "访客可下载，登录后可重新检查画质";
            rows.Add(
                Col(
                    "*,Auto",
                    Wrap(hint, "SecondaryText", 12),
                    B("登录", () => _ = Login(needsLogin ?? s.Catalog.Site), "", "accent")
                )
            );
        }
        else if (media && capability?.Access == Access.Denied)
            rows.Add(Wrap(capability.Message, "Error"));
        rows.Add(Line(Pad(T("文件整理", 16, "Text", true), 0, 12), true));
        foreach (var folder in s.Catalog.Folders)
            rows.Add(
                Check(
                    folder.Label,
                    s.Folders.Contains(folder.Id),
                    on =>
                    {
                        if (on)
                            s.Folders.Add(folder.Id);
                        else
                            s.Folders.Remove(folder.Id);
                        Draw();
                    }
                )
            );
        rows.Add(
            Check(
                "文件名前加序号",
                s.Numbered,
                on =>
                {
                    s.Numbered = on;
                    Draw();
                }
            )
        );
        rows.Add(
            Line(
                Col(
                    "*,Auto",
                    T("保存预览", 14, "SecondaryText"),
                    B(
                        "全部文件",
                        () =>
                            _ = Dialog(
                                "保存清单",
                                Wrap(string.Join("\n\n", plan.Select(p => p.Output.Path)))
                            ),
                        "",
                        "accent"
                    )
                ),
                true
            )
        );
        if (plan.Count > 0)
        {
            var preview = V(7);
            int depth = 0;
            foreach (
                var item in Path.GetRelativePath(saveTo, plan[0].Output.Path)
                    .Split(Path.DirectorySeparatorChar)
            )
            {
                var row = Col("Auto,*", Icon("chev", "SecondaryText", 12), Pad(T(item, 13), 5));
                row.Margin = new Thickness(depth++ * 13, 0, 0, 0);
                preview.Children.Add(row);
            }
            rows.Add(
                new Border
                {
                    Background = C("Surface"),
                    Padding = new Thickness(12),
                    CornerRadius = new CornerRadius(8),
                    Child = preview,
                }
            );
        }
        return panel;
    }

    /// <summary>
    /// 提交分两个阶段。若仍有未知分支，先补全目录并返回给用户复核。
    /// 清单确定后才预检权限、磁盘与冲突，并以最终确认结果生成任务。
    /// </summary>
    private async Task Submit(Selection s)
    {
        var flags = s.Effective();
        if (s.Nodes.Any(n => flags[n.Id] && s.NeedsLoad(n)))
        {
            await Run(
                "正在核对目录和附件…",
                async ct =>
                {
                    try
                    {
                        await s.ResolveSelected(ct);
                        await Probe(s, ct);
                    }
                    catch (LoginRequired)
                    {
                        needsLogin = s.Catalog.Site;
                        throw;
                    }
                }
            );
            return;
        }
        Preflight? report = null;
        await Run(
            "正在核对权限、媒体规格与保存路径…",
            async ct => report = await Preflight.Check(s, saveTo, sites, workspaceRef, ct)
        );
        if (report == null || selection != s || closing)
            return;
        var readyFiles = report.Ready;
        var problems = report.Problems;
        // 部分文件受限时，用户可以先提交其余文件。登录按钮回到原会话，重新确认后才会入队。
        if (problems.Count > 0)
        {
            var blocked = V(
                12,
                Wrap(
                    string.Join("\n", problems.Take(8))
                        + (problems.Count > 8 ? $"\n另有 {problems.Count - 8} 个文件" : "")
                )
            );
            foreach (var site in report.LoginSites)
                blocked.Children.Add(
                    B("登录 " + sites.All[site].Name, () => _ = Login(site), "link", "accent")
                );
            if (
                !await Dialog(
                    "部分文件需要处理",
                    blocked,
                    readyFiles.Count > 0 ? $"先下载 {readyFiles.Count} 个文件" : null,
                    "返回修改"
                )
            )
                return;
        }
        if (
            report.Renamed.Count > 0
            && !await Tell(
                "同名文件将另存",
                $"保留原文件，为 {report.Renamed.Count} 个文件追加序号。\n\n"
                    + string.Join(
                        "\n",
                        report.Renamed.Select(path => Path.GetRelativePath(saveTo, path))
                    ),
                "确认另存"
            )
        )
            return;
        if (readyFiles.Count == 0)
            return;
        var catalog = s.Catalog;
        var title = catalog.Title;
        if (
            readyFiles.Select(pair => pair.Output.File.CountId).Distinct().Count() == 1
            && readyFiles[0].Node.Title != title
        )
            title += " · " + readyFiles[0].Node.Title;
        var job = new Job
        {
            Title = title,
            Source = catalog.Source,
            Cover = catalog.Cover,
            Directory = saveTo,
            Files = readyFiles.Select(p => new Entry(p.Output)).ToList(),
        };
        queue.Jobs.Add(job);
        settings.Preferences[catalog.Site] = s.Options;
        queue.Save();
        if (queue.StorageError != null)
        {
            queue.Jobs.Remove(job);
            await Tell("保存失败", queue.StorageError);
            return;
        }
        // 只有持久化成功才锁定本次提交的节点。再次提交时只处理剩余文件。
        foreach (var entry in readyFiles)
            s.Submitted.Add(entry.Node.Id);
        if (problems.Count > 0)
        {
            message = "已加入可用文件，请调整剩余选择。";
            Draw();
            return;
        }
        if (pending.Count > 0)
        {
            await Run("正在读取下一条链接…", ct => StartPicker(pending.Dequeue(), null, ct));
            return;
        }
        if (page == 0)
            input = remainingInput;
        filter = 0;
        Navigate(0);
    }
}
