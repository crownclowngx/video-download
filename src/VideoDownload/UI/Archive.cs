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
    /// 历史页和资源库共用搜索与滚动列表，持久化的数据各自独立。
    /// </summary>
    private Control Archive()
    {
        var tools = H(
            9,
            searchOpen ? SearchBox() : new Border(),
            B("", Search, searchOpen ? "close" : "search", "muted", "搜索")
        );
        if (page == 2)
        {
            tools.Children.Add(B("添加资源", () => _ = AddResource(), "link", "muted"));
            tools.Children.Add(B("打开清单", () => _ = OpenManifest(), "folder", "outline"));
            tools.Children.Add(B("新建清单", () => EditManifest(manifests.Create()), "plus", "primary"));
        }
        var heading = T(titles[page], 24, "Text", true);
        var header = Col("*,Auto", heading, tools);
        var list = NewList();
        UpdateList();
        if (page == 2 && recommendations != null)
        {
            var links = H(8, B("推荐课程库", () => _ = ShowRecommendations(), "lib", "soft"));
            if (subscriptions != null)
            {
                links.Children.Add(B("我的订阅", ShowSubscriptions, "grid", "outline"));
                links.Children.Add(B("添加订阅", () => _ = AddSubscription(), "plus", "outline"));
            }
            return Rows("78,58,Auto,*", Line(header), links, Notice(), list);
        }
        return Rows("90,Auto,*", Line(header), Notice(), list);
    }

    /// <summary>
    /// 先通过对应站点验证入口，再将稳定源地址加入本地资源库。重新打开时重新解析，不长期保存播放地址。
    /// </summary>
    private async Task AddResource()
    {
        var link = new TextBox { PlaceholderText = "链接或分享文案" };
        if (
            !await Dialog(
                "添加到资源库",
                V(12, Wrap("保存资源入口，下次可直接选择要下载的内容。"), link),
                "解析并保存",
                "取消"
            )
        )
            return;
        var requests = inputs.Prepare(link.Text?.Trim() ?? "");
        if (requests.Length != 1)
        {
            await Tell("请提供一个资源入口", "每次可收藏一条链接或包含一个入口的分享文案。");
            return;
        }
        var request = requests[0];
        var attempted = new HashSet<string>();
        while (!closing)
        {
            InputResult? result = null;
            await Run("正在解析资源…", async ct => result = await inputs.Resolve(request, ct));
            if (result is InputFailure failure)
            {
                if (failure.LoginSite is { } site && sites.Accounts.ContainsKey(site) && attempted.Add(site))
                {
                    if (await Login(site))
                        continue;
                    return;
                }
                await Tell("无法添加资源", failure.Reason);
                return;
            }
            if (result is not ResolvedInput ready || closing)
                return;
            var catalog = ready.Catalog;
            if (workspaceRef.Library.Contains(catalog.Key))
            {
                await Tell("资源库中已有此链接", catalog.Title);
                return;
            }
            if (!workspaceRef.Library.Set(catalog, true))
                await Tell("保存失败", workspaceRef.StorageError!);
            Draw();
            return;
        }
    }

    /// <summary>
    /// 历史按本地完成日期倒序分组，资源库按保存顺序显示。再次下载和资源库都回到同一选择流程。
    /// </summary>
    private void FillArchive()
    {
        var list = items!.Children;
        if (page == 1)
        {
            var completed = queue
                .Jobs.Where(j => j.Finished != null && Matches(j))
                .OrderByDescending(j => j.Finished);
            foreach (var group in completed.GroupBy(j => j.Finished!.Value.Date))
            {
                list.Add(
                    Pad(
                        T(group.Key.ToString("yyyy 年 M 月 d 日"), 14, "SecondaryText", true),
                        0,
                        15
                    )
                );
                foreach (var j in group)
                {
                    var info = V(
                        6,
                        T(j.Title, 16, "Text", true),
                        T(
                            $"{j.Files.Count(f => f.State == Status.Completed)} 个文件  ·  {Bytes(j.Files.Sum(f => f.Length))}  ·  {j.Finished:HH:mm}",
                            13,
                            "SecondaryText"
                        )
                    );
                    info.VerticalAlignment = VerticalAlignment.Center;
                    list.Add(
                        Line(
                            Pad(
                                Col(
                                    "Auto,*,Auto",
                                    Cover(j.Cover, 104),
                                    Pad(info, 18),
                                    H(
                                        8,
                                        B("打开目录", () => Open(j.Directory), "folder", "outline"),
                                        B(
                                            "再次下载",
                                            () =>
                                                _ = Parse(
                                                    j.Source,
                                                    j.Files.Select(f => f.Output), sourceSite: j.Site
                                                ),
                                            "retry",
                                            "muted"
                                        ),
                                        B("", () => Details(j), "more", "muted", "查看记录")
                                    )
                                ),
                                0,
                                16
                            )
                        )
                    );
                }
            }
        }
        else
        {
            FillManifests();
            foreach (
                var b in workspaceRef.Library.Items.Where(b =>
                    (b.Title + b.Source).Contains(searchText, StringComparison.OrdinalIgnoreCase)
                )
            )
            {
                var text = V(8, T(b.Title, 17, "Text", true), T(b.Source, 13, "SecondaryText"));
                text.VerticalAlignment = VerticalAlignment.Center;
                list.Add(
                    Line(
                        Pad(
                            Col(
                                "Auto,*,Auto",
                                Cover(b.Cover, 142),
                                Pad(text, 20),
                                H(
                                    8,
                                    B("选择下载内容", () => _ = Parse(b.Source, sourceSite: b.Site), "queue", "soft"),
                                    B(
                                        "",
                                        async () =>
                                        {
                                            if (
                                                await Tell(
                                                    "移除资源？",
                                                    "已创建的任务和本地文件将保留。",
                                                    "移除"
                                                )
                                            )
                                            {
                                                if (!workspaceRef.Library.Remove(b))
                                                    await Tell("保存失败", workspaceRef.StorageError!);
                                                UpdateList();
                                            }
                                        },
                                        "close",
                                        "muted",
                                        "移除资源"
                                    )
                                )
                            ),
                            0,
                            18
                        )
                    )
                );
            }
        }
        if (list.Count == 0)
        {
            var empty = V(
                16,
                Icon(icons[page], "Paused", 38),
                T(
                    searchText != "" ? "没有匹配的记录"
                        : page == 1 ? "还没有完成的下载"
                        : "保存常用的课程或视频链接",
                    18,
                    "Text",
                    true
                ),
                page == 1
                    ? B("前往下载队列", () => Navigate(0), "queue", "accent")
                    : B("添加资源", () => _ = AddResource(), "plus", "accent")
            );
            foreach (var c in empty.Children)
                c.HorizontalAlignment = HorizontalAlignment.Center;
            list.Add(Pad(empty, 0, 110));
        }
    }

    private void Open(string path)
    {
        if (!Directory.Exists(path))
        {
            _ = Tell("找不到目录", "原目录已移动或删除。");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            _ = Tell("无法打开目录", LocalData.Reason(e));
        }
    }
}
