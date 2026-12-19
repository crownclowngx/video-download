using Avalonia;
using Avalonia.Controls;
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
        var flags = s.Effective();
        var hints = s.Nodes.Where(n => flags[n.Id] && n.HasMore).SelectMany(n => n.OptionalTypes)
            .Concat(s.DeferredTypes);
        var files = s.Nodes.Where(n => n.File != null && !s.IsSubmitted(n))
            .Select(n => n.File!).ToLookup(f => f.Kind);
        var types = files.Select(g => new TypeHint(g.Key, g.First().Type, g.First().Default))
            .Concat(hints).DistinctBy(t => t.Key).ToList();
        foreach (var type in types)
        {
            var key = type.Key;
            var enabled = s.Enabled(key, type.Enabled);
            var label = types.Count(t => t.Label == type.Label) > 1
                ? $"{type.Label} · {sites.All.GetValueOrDefault(key.Scope)?.Name ?? key.Scope}" : type.Label;
            var check = Check(label, enabled, on =>
            {
                s.Enable(key, on);
                message = "";
                Draw();
            });
            var chosen = plan.Where(p => p.Node.File!.Kind == key).ToList();
            var groups = chosen.Where(p => p.Node.File!.Profile != null)
                .GroupBy(p => OptionGroup.For(p.Node.File!)).ToArray();
            var count = files[key].Count();
            if (groups.Length != 1)
                rows.Add(Col("*,Auto", check, T(count == 0 ? "待查询" : $"{chosen.Count} / {count}", 13, "SecondaryText")));
            foreach (var group in groups)
            {
                Control title = groups.Length == 1 ? check : T(sites.All[group.Key.Site].Name);
                AddOptions(panel, s, title, group.Select(p => p.Node).ToArray());
            }
        }
        if (needsLogin is { } login && sites.Accounts.ContainsKey(login))
            rows.Add(Col("*,Auto", Wrap("部分内容需要登录", "SecondaryText", 12),
                B("登录", () => _ = Login(login), "", "accent")));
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
                                    Wrap(SaveList(s, plan))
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

    private static string Describe(Options options)
    {
        if (options.Media is not { } m)
            return options.Format == "" ? "固定格式" : options.Format;
        var mode = m.Mode switch
        {
            MediaMode.Audio => "仅音频",
            MediaMode.Video => "仅视频",
            _ => "视频 + 音频",
        };
        string[] parts = [mode, m.Container, m.Codec, m.Audio, m.Range,
            m.QualityLimit > 0 ? $"画质上限 {m.QualityLimit}" : "",
            m.FrameRate > 0 ? $"{m.FrameRate} fps" : "",
            m.AudioBitrate > 0 ? $"{m.AudioBitrate / 1000m} kb/s" : "",
            m.AudioTrack == "" ? "" : "指定音轨", m.EmbedChapters ? "写入章节" : ""];
        return string.Join(" · ", parts.Where(p => p.Length > 0));
    }

    /// <summary>
    /// 提交分两个阶段。若仍有未知分支，先补全目录并返回给用户复核。
    /// 清单确定后才预检权限、磁盘与冲突，并以最终确认结果生成任务。
    /// </summary>
    private async Task Submit(Selection s)
    {
        Preflight? report = null;
        if (s.HasPendingResolution())
        {
            await Run("正在核对目录和附件…", async ct =>
            {
                var failures = await s.ResolveBranches(ct);
                if (failures.Count == 0)
                {
                    await Probe(s, ct);
                    return;
                }
                report = await Preflight.Check(s, saveTo, sites, workspaceRef, ct);
                needsLogin = report.LoginSites.FirstOrDefault();
            });
        }
        else
        {
            var bar = ProgressStrip("Progress");
            var count = T("");
            var fileName = T("", 13, "SecondaryText");
            var watch = Stopwatch.StartNew();
            var elapsed = T("已用时 00:00", 13, "SecondaryText");
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) => elapsed.Text = $"已用时 {(int)watch.Elapsed.TotalMinutes:D2}:{watch.Elapsed.Seconds:D2}";
            timer.Start();
            try
            {
                await Run("正在核对权限、媒体规格与保存路径…",
                    async ct => report = await Preflight.Check(s, saveTo, sites, workspaceRef, ct,
                        (done, total, name) =>
                        {
                            bar.Value = (double)done / Math.Max(1, total);
                            count.Text = $"已核对 {done} / {total} 个文件";
                            fileName.Text = name;
                        }),
                    V(6, Col("*,Auto", count, elapsed), fileName), bar);
            }
            finally { timer.Stop(); }
        }
        if (report == null || selection != s || closing)
            return;
        if (report.ChangedPaths.Count > 0)
        {
            await Tell("输出路径已更新，请重新确认", string.Join("\n", report.ChangedPaths));
            Draw();
            return;
        }
        var readyFiles = report.Ready;
        var problems = report.Problems;
        var skipped = report.Downloaded + report.Queued;
        var summary = $"已跳过 {skipped} 个文件（已下载 {report.Downloaded}，队列中 {report.Queued}）";
        if (skipped > 0 && readyFiles.Count == 0 && problems.Count == 0)
        {
            if (report.Queued > 0)
            {
                if (await Tell("没有新增文件", summary + "。可在下载队列查看进度或继续已暂停的任务。", "查看下载队列"))
                {
                    filter = 0;
                    Navigate(0);
                }
            }
            else await Tell("已下载所选视频", summary + "。如需重新下载，可在设置中关闭跳过已下载视频。");
            return;
        }
        // 部分文件受限时，用户可以先提交其余文件。登录按钮回到原会话，重新确认后才会入队。
        if (problems.Count > 0)
        {
            var blocked = V(
                12,
                Wrap(
                    (skipped > 0 ? summary + "\n" : "") + string.Join("\n", problems.Take(8))
                        + (problems.Count > 8 ? $"\n另有 {problems.Count - 8} 个文件" : "")
                ),
                T($"可执行 {readyFiles.Count} 份 · {DownloadSize(report.KnownBytes, report.UnknownSizes, report.Estimated)}",
                    12, "SecondaryText")
            );
            if (report.Changes.Count > 0)
            {
                foreach (var change in report.Changes)
                {
                    var currentLabel = change.Node.File?.Profile?.Choice(change.Proposed)?.Label
                        ?? Describe(change.Proposed);
                    var difference = change.Requested == change.Proposed
                        ? $"无法核对原选项的含义，请确认当前选项「{currentLabel}」"
                        : $"{Describe(change.Requested)} → {Describe(change.Proposed)}";
                    if (change.PreviousExtension is { Length: > 0 } ext
                        && !ext.Equals(change.CurrentExtension, StringComparison.OrdinalIgnoreCase))
                    {
                        var suffix = $"{ext} → {change.CurrentExtension}";
                        difference = change.Requested == change.Proposed ? suffix : $"{difference}（{suffix}）";
                    }
                    blocked.Children.Add(Wrap($"{change.Node.Title} · {difference}"));
                }
                blocked.Children.Add(B("采用当前规格并返回核对", () =>
                {
                    dismiss?.Invoke();
                    foreach (var change in report.Changes)
                        s.Override(change.Node, change.Proposed);
                    Draw();
                }, "", "accent"));
            }
            foreach (var site in report.LoginSites.Where(sites.Accounts.ContainsKey))
                blocked.Children.Add(
                    B("登录 " + sites.Accounts[site].Name, () => _ = Login(site), "link", "accent")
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
            readyFiles.All(pair => !string.IsNullOrEmpty(pair.Node.File!.CountId))
            && readyFiles.Select(pair => pair.Node.File!.CountKey).Distinct().Count() == 1
            && readyFiles[0].Node.Title != title
        )
            title += " · " + readyFiles[0].Node.Title;
        var job = new Job
        {
            Title = title,
            Source = catalog.Source,
            Site = catalog.Site,
            Cover = catalog.Cover,
            Directory = saveTo,
            Files = readyFiles.Select(p => new Entry(p.Output)).ToList(),
        };
        queue.Jobs.Add(job);
        var previous = new Dictionary<string, Options>(settings.ProfilePreferences);
        s.Remember(readyFiles.Select(p => p.Node));
        queue.Save();
        if (queue.StorageError != null)
        {
            queue.Jobs.Remove(job);
            settings.ProfilePreferences = previous;
            await Tell("保存失败", queue.StorageError);
            return;
        }
        // 只有持久化成功才锁定本次提交的节点。再次提交时只处理剩余文件。
        foreach (var entry in readyFiles)
            s.MarkSubmitted(entry.Node);
        if (problems.Count > 0)
        {
            message = "已加入可用文件，请调整剩余选择。";
            Draw();
            return;
        }
        if (pending.Count > 0)
        {
            await Run("正在读取下一条链接…", ct => StartPicker(pending.Dequeue(), ct));
            return;
        }
        if (page == 0)
            input = remainingInput;
        filter = 0;
        Navigate(0);
        if (skipped > 0) { message = summary; Draw(); }
    }

    /// <summary>
    /// 按页面当前的计划和逐项检查结果展示真实目标路径、冲突及体积。
    /// 未查询的文件单独计数，加载未完成时提示提交前还要补全目录。
    /// </summary>
    private string SaveList(Selection s, List<(Node Node, Output Output)> plan)
    {
        var lines = new List<string>();
        var history = new OutputHistory(settings, sites);
        long known = 0;
        int unknown = 0;
        bool estimated = false;
        foreach (var (node, output) in plan)
        {
            var match = history.Match(output);
            if (match != OutputHistory.MatchKind.None && s.ChangedIntent(node, output) == null)
            {
                lines.Add(output.Path + (match == OutputHistory.MatchKind.Saved ? "\n已下载，将跳过" : "\n已在队列，将跳过"));
                continue;
            }
            var info = checkedOptions.GetValueOrDefault((node.Id, s.For(node)));
            if (info?.Bytes is >= 0 and var size)
                known = Math.Min(long.MaxValue - size, known) + size;
            else
                unknown++;
            estimated |= info?.Estimated == true;
            var status = info?.Access is Access.Denied or Access.Required or Access.Unknown ? info.Message
                : workspaceRef.Conflict(output) is { } conflict ? conflict + "，提交时将确认另存"
                : info?.Bytes is long bytes ? (info.Estimated ? "约 " : "") + Bytes(bytes)
                : "";
            lines.Add(output.Path + (status.Length == 0 ? "" : "\n" + status));
        }
        lines.AddRange(s.SelectionIssues());
        var incomplete = s.HasPendingResolution();
        return $"{plan.Count} 份文件 · {DownloadSize(known, unknown, estimated)}"
            + (incomplete ? "\n所选目录还有待加载项，提交前会先补全清单。" : "")
            + "\n\n" + string.Join("\n\n", lines);
    }

    private static string DownloadSize(long known, int unknown, bool estimated)
    {
        if (known == 0 && unknown > 0)
            return $"{unknown} 份体积待确认";
        return (estimated ? "已知约 " : "已知 ") + Bytes(known)
            + (unknown > 0 ? $"，另有 {unknown} 份体积待确认" : "");
    }
}
