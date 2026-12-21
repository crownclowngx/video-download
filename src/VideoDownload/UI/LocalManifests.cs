using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VideoDownload.Manifests;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    private readonly ManifestLibrary manifests;
    private readonly DispatcherTimer draftTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private ShelfEntry? openedManifest;
    private ManifestEditor? editor;
    private bool preview, mainland, showDetail, pendingSave;
    private string? libraryError;
    private string readerQuery = "";
    private Vector readingOffset;
    private TextBox? manifestSearch;
    private TextBlock? draftStatus;
    private static readonly FilePickerFileType JsonFile = new("清单 JSON") { Patterns = ["*.json"] };

    private void LoadManifests()
    {
        draftTimer.Tick += (_, _) => SaveDraft();
        try { manifests.Load(); }
        catch (Exception ex) when (ManifestLibrary.FileProblem(ex)) { libraryError = "无法加载本地清单目录。"; }
    }

    private void FillManifests()
    {
        var list = items!.Children;
        if (libraryError != null || manifests.Unreadable > 0)
            list.Add(Pad(T(libraryError ?? $"有 {manifests.Unreadable} 份清单记录无法读取，原记录已保留。", 14, "Error"), 0, 12));
        foreach (var group in manifests.Entries.Where(entry =>
            entry.Document.Matches(searchText) ||
            entry.Document.Author?.Contains(searchText, StringComparison.OrdinalIgnoreCase) == true ||
            entry.Document.Outline().Any(p => p.Node.Matches(searchText))).GroupBy(e => e.IsDraft).OrderByDescending(g => g.Key))
        {
            list.Add(Pad(T(group.Key ? "我的草稿" : "本地清单", 14, "SecondaryText", true), 0, 15));
            foreach (var entry in group)
            {
                var doc = entry.Document;
                var actions = H(5);
                if (entry.IsDraft)
                    actions.Children.Add(B("继续编辑", () => EditManifest(entry), "arrow", "soft"));
                else
                {
                    actions.Children.Add(B("阅读", () => ReadManifest(entry), "lib", "soft"));
                    actions.Children.Add(B("刷新", () => { manifests.Refresh(entry); UpdateList(); }, "retry", "muted"));
                    actions.Children.Add(B("重新定位", () => _ = OpenManifest(entry), "folder", "muted"));
                }
                actions.Children.Add(B("", async () =>
                {
                    if (!await Tell(entry.IsDraft ? "删除草稿？" : "移除关联？",
                        entry.IsDraft ? "本地草稿将被删除，已导出的文件将保留。" : "保留磁盘上的 JSON 文件和独立草稿。", "移除")) return;
                    try { manifests.Remove(entry); UpdateList(); }
                    catch (Exception ex) when (ManifestLibrary.FileProblem(ex)) { await Tell("无法移除", LocalData.Reason(ex)); }
                }, "close", "muted", entry.IsDraft ? "删除草稿" : "移除关联"));
                var info = V(6, T(string.IsNullOrWhiteSpace(doc.Title) ? "未命名清单" : doc.Title, 17, "Text", true),
                    T($"{doc.Outline().Count()} 个条目   ·   " + (entry.Source ??
                        (entry.Changed ? "有尚未导出的修改" : "已导出")), 13, "SecondaryText"));
                if (entry.Error != null) info.Children.Add(T(entry.Error, 13, "Error"));
                list.Add(Line(Pad(Col("*,Auto", info, actions), 0, 16)));
            }
        }
        if (list.Count > 0 && workspaceRef.Library.Items.Count > 0)
            list.Add(Pad(T("我的收藏", 14, "SecondaryText", true), 0, 15));
    }

    private async Task OpenManifest(ShelfEntry? relocate = null)
    {
        try
        {
            var picked = await StorageProvider.OpenFilePickerAsync(new()
            {
                Title = relocate == null ? "打开本地清单或恢复草稿" : "重新定位本地清单",
                FileTypeFilter = [JsonFile]
            });
            if (picked.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
            var entry = manifests.Open(path, relocate);
            if (entry.IsDraft) EditManifest(entry);
            else ReadManifest(entry, false);
        }
        catch (Exception ex) when (ManifestLibrary.FileProblem(ex))
        {
            await Tell("无法打开清单", ex is JsonException json
                ? $"请检查 JSON 格式和必填字段。错误位置在第 {json.LineNumber + 1} 行附近。" : LocalData.Reason(ex));
        }
    }

    private void ReadManifest(ShelfEntry entry, bool refresh = true)
    {
        if (refresh) manifests.Refresh(entry);
        openedManifest = entry;
        readerExpanded.Clear();
        searchCollapsed.Clear();
        message = "";
        parseErrors.Clear();
        readingOffset = default;
        readerQuery = entry.Document.Matches(searchText) ||
            entry.Document.Author?.Contains(searchText, StringComparison.OrdinalIgnoreCase) == true ? "" : searchText;
        mainland = false;
        Draw();
    }

    private void EditManifest(ShelfEntry entry)
    {
        openedManifest = entry;
        editor = new(entry);
        lastField = null;
        detailScroll = null;
        showDetail = entry.Focus != null;
        pendingSave = true;
        SaveDraft();
        Draw();
    }

    private void ScheduleSave()
    {
        pendingSave = true;
        draftTimer.Stop();
        draftTimer.Start();
        if (draftStatus != null && editor?.Draft.Error == null) draftStatus.Text = "正在保存草稿…";
    }

    private bool SaveDraft()
    {
        draftTimer.Stop();
        if (!pendingSave || editor == null) return true;
        try
        {
            manifests.Save(editor.Draft);
            pendingSave = false;
            editor.Draft.Error = null;
        }
        catch (Exception ex) when (ManifestLibrary.FileProblem(ex))
        {
            editor.Draft.Error = "草稿保存失败，修改仍保留在窗口中。请重试或另存草稿。";
        }
        if (draftStatus != null)
        {
            draftStatus.Text = SaveLabel(editor.Draft);
            draftStatus.Foreground = C(pendingSave ? "Error" : "SecondaryText");
        }
        return !pendingSave;
    }

    private static string SaveLabel(ShelfEntry entry) => entry.Error ?? (entry.IsDraft
        ? "草稿已保存   ·   " + (entry.Changed ? "尚未导出" : "已导出")
        : "本地文件   ·   " + entry.Source);

    private Control ManifestFooter()
    {
        draftStatus = T(SaveLabel(openedManifest!), 13, openedManifest!.Error == null ? "SecondaryText" : "Error");
        return Line(Pad(Col("*,Auto", draftStatus, editor == null ? T("只读", 13, "SecondaryText") :
            H(5, B("保存草稿", () => { pendingSave = true; SaveDraft(); }, "", "muted"),
                B("另存草稿", () => _ = ExportManifest(true), "", "muted"))), 32), true);
    }

    private bool LeaveManifest()
    {
        if (openedManifest == null) return true;
        if (!SaveDraft())
        {
            _ = Tell("草稿尚未保存", openedManifest.Error!);
            return false;
        }
        openedManifest = null;
        nativePath = null;
        parseErrors.Clear();
        message = "";
        editor = null;
        detailScroll = null;
        preview = mainland = showDetail = false;
        manifestSearch = null;
        return true;
    }

    private void ManifestBack()
    {
        if (preview) preview = false;
        else if (editor != null && narrow && showDetail) showDetail = false;
        else if (!LeaveManifest()) return;
        Draw();
    }

    private async Task ExportManifest(bool backup = false)
    {
        if (editor is not { } session) return;
        var draft = session.Draft;
        try
        {
            if (!backup && ManifestFormat.Issues(draft.Document).Any())
            {
                ShowProblems(session);
                return;
            }
            var name = string.Concat(draft.Document.Title.Where(c => !Path.GetInvalidFileNameChars().Contains(c)).Take(80));
            var selected = await StorageProvider.SaveFilePickerAsync(new()
            {
                Title = backup ? "另存本地草稿" : "导出清单文件", DefaultExtension = "json",
                SuggestedFileName = (name.Length == 0 ? "清单" : name) + (backup ? ".draft.json" : ".json"),
                FileTypeChoices = [JsonFile]
            });
            if (selected?.TryGetLocalPath() is not { } path || session != editor) return;
            if (backup)
            {
                manifests.Backup(draft, path);
                draftTimer.Stop();
                pendingSave = false;
                draft.Error = "已另存恢复文件，可通过“打开清单”恢复。";
                Draw();
                return;
            }
            var old = manifests.ExistingHash(path);
            if (ManifestLibrary.HasConflict(draft, path, old))
            {
                if (await Tell("清单已在外部更改", old == null ? "原文件已移走。请另选保存位置。" :
                    "磁盘内容与打开或上次导出时不同。保留磁盘版本，将当前草稿另存为新文件。", "另存副本"))
                    await ExportManifest();
                return;
            }
            if (old != null && !await Tell("确认覆盖清单？", $"将替换 {path}。若需保留旧版，请取消并另存。", "确认覆盖")) return;
            manifests.Export(draft, path, old);
            pendingSave = true;
            SaveDraft();
            Draw();
            if (await Dialog("已导出清单", Wrap(path), "在资源库中打开", "完成") && LeaveManifest())
                ReadManifest(manifests.Open(path), false);
        }
        catch (Exception ex) when (ManifestLibrary.FileProblem(ex))
        {
            await Tell("无法保存清单", LocalData.Reason(ex));
        }
    }
}
