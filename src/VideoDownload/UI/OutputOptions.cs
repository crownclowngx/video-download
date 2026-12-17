using Avalonia.Controls;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    // 按候选序号回传值。文案可以重复或翻译，不从显示字符串反推配置。
    private static ComboBox Pick<TValue>(
        IEnumerable<TValue> source, TValue current, Func<TValue, string> label, Action<TValue> change)
    {
        var values = source.Append(current).Distinct().ToList();
        var index = values.IndexOf(current);
        var labels = values.Select(label).ToArray();
        return ChooseIndex(labels, index, i => change(values[i]));
    }

    /// <summary>
    /// 为同一输出能力组绘制统一设置、单文件覆盖和样本能力。用户主动逐项核对时，
    /// 按每份文件当前生效的选项检查支持情况，未返回或暂时不可查的结果记为待确认。
    /// </summary>
    private void AddOptions(StackPanel panel, Selection s, Control title, Node[] nodes)
    {
        var rows = panel.Children;
        var first = nodes[0];
        var file = first.File!;
        var profile = file.Profile!;
        var key = OptionGroup.For(file);
        var target = nodes.FirstOrDefault(n => n.Id == editing.GetValueOrDefault(key));
        if (nodes.Length == 1 && s.HasOverride(first))
            target = first;
        var sample = target ?? nodes.FirstOrDefault(n => !s.HasOverride(n)) ?? first;
        var o = target != null ? s.For(target) : s.Batch(file);
        samples.TryGetValue(key, out var cached);
        var info = target == null || cached.Node == sample.Id ? cached.Info : null;
        var current = cached.Node == sample.Id && cached.Options == profile.Effective(o);
        void Inspect(Options value) =>
            _ = Run("正在核对可用选项…", ct => InspectSample(s, sample, profile.Effective(value), ct));
        void Change(Options value)
        {
            if (target == null)
                s.SetBatch(file, value);
            else
                s.Override(target, value);
            message = "";
            Inspect(value);
        }
        void Row(string label, Control value) => rows.Add(Col("*,Auto", T(label), value));
        ComboBox Formats(OutputChoice[] choices, string value, Action<string> apply) =>
            Pick(choices.Select(f => f.Id), value,
                id => choices.FirstOrDefault(f => f.Id == id)?.Label ?? id, apply);
        void Spec(string name, string[]? values, string value, Action<string> apply)
        {
            if (values is { Length: > 0 } || value.Length > 0)
                Row(name, Pick(["", .. values ?? []], value, v => v == "" ? "自动" : v, apply));
        }

        if (profile.Formats is { Length: > 0 } formats)
            rows.Add(Col("*,Auto", title,
                Formats(formats, o.Format, id => Change(o with { Format = id }))));
        else if (profile.Modes is { Length: > 0 } modes)
        {
            static string Name(MediaMode m) => m switch
            {
                MediaMode.Audio => "仅音频",
                MediaMode.Video => "仅视频",
                _ => "视频 + 音频",
            };
            rows.Add(Col("*,Auto", title, modes.Length == 1 && modes.Contains(o.Mode)
                ? T(Name(o.Mode), 13, "SecondaryText")
                : Pick(modes, o.Mode, Name, mode => Change(o with
                {
                    Mode = mode,
                    Container = o.Container == "" ? profile.Defaults.Container : o.Container,
                    Codec = mode == MediaMode.Audio ? "" : o.Codec,
                    Range = mode == MediaMode.Audio ? "" : o.Range,
                    FrameRate = mode == MediaMode.Audio ? 0 : o.FrameRate,
                    Audio = mode == MediaMode.Video ? ""
                        : mode == MediaMode.Audio && o.Audio == "" ? profile.AudioFiles?.FirstOrDefault()?.Id ?? ""
                        : o.Audio,
                    AudioTrack = mode == MediaMode.Video ? "" : o.AudioTrack,
                    AudioBitrate = mode == MediaMode.Video ? 0 : o.AudioBitrate,
                    EmbedChapters = mode != MediaMode.Audio && o.EmbedChapters,
                }))));
        }
        if (nodes.Length > 1)
        {
            var changed = nodes.Count(s.HasOverride);
            var labels = nodes.Select((n, index) => (n.Id, Label: $"{index + 1} · {n.Title}"))
                .ToDictionary(p => p.Id, p => p.Label);
            Row(changed == 0 ? "设置范围" : $"单独设置 {changed} 项",
                Pick(nodes.Select(n => n.Id).Prepend(""), target?.Id ?? "",
                    id => id == "" ? $"统一设置 · {nodes.Length} 项"
                        : labels[id],
                    id =>
                    {
                        editing[key] = id;
                        var next = nodes.FirstOrDefault(n => n.Id == id);
                        var probe = next ?? nodes.FirstOrDefault(n => !s.HasOverride(n)) ?? first;
                        var value = next == null ? profile.Effective(s.Batch(file)) : s.For(next);
                        _ = Run("正在核对可用选项…", ct => InspectSample(s, probe, value, ct));
                    }));
            if (profile.Modes != null && target == null)
            {
                var counts = nodes.Select(n => checkedOptions.GetValueOrDefault((n.Id, s.For(n)))).ToArray();
                var supports = counts.Count(v => v?.Access is Access.Allowed or Access.Suggested);
                var unverified = counts.Count(v => v == null || v.Access == Access.Unknown);
                rows.Add(Col("*,Auto", Wrap($"支持 {supports} / {nodes.Length} · 待确认 {unverified}", "SecondaryText", 12),
                    B("逐项核对", () => _ = Run("正在核对所选规格…", async ct =>
                    {
                        foreach (var n in nodes)
                            await InspectNode(s, n, s.For(n), ct);
                        var value = s.For(sample);
                        if (selection == s && checkedOptions.TryGetValue((sample.Id, value), out var result))
                            samples[key] = (sample.Id, value, result);
                    }), "", "accent")));
            }
        }
        if (target != null && s.HasOverride(target))
            rows.Add(B("恢复统一设置", () =>
            {
                s.Override(target, null);
                Inspect(s.Batch(file));
            }, "", "accent"));

        if (profile.Modes != null)
        {
            if (o.Mode != MediaMode.Audio)
            {
                var heights = (info?.Heights ?? []).Where(h => h > 0).Distinct().OrderDescending();
                if (heights.Any() || o.MaxHeight > 0)
                    Row("视频清晰度", Pick(heights.Prepend(0), o.MaxHeight,
                        h => h == 0 ? "最佳可用" : $"最高 {h}p", h => Change(o with { MaxHeight = h })));
            }
            var expanded = advanced.Contains(key);
            rows.Add(B("更多媒体选项", () =>
            {
                if (!advanced.Remove(key))
                    advanced.Add(key);
                Draw();
            }, expanded ? "down" : "chev", "muted"));
            if (expanded)
            {
                if (o.Mode != MediaMode.Audio)
                {
                    if (profile.Containers is { Length: > 0 } containers)
                        Row("输出容器", Formats(containers, o.Container, v => Change(o with { Container = v })));
                    Spec("视频编码", info?.Codecs, o.Codec, v => Change(o with { Codec = v }));
                    Spec("动态范围", info?.Ranges, o.Range, v => Change(o with { Range = v }));
                    if (info?.FrameRates is { Length: > 0 } || o.FrameRate > 0)
                        Row("帧率", Pick((info?.FrameRates ?? []).Prepend(0), o.FrameRate,
                            v => v == 0 ? "自动" : $"{v:0.###} fps", v => Change(o with { FrameRate = v })));
                    if (profile.Chapters)
                        rows.Add(Check("写入章节", o.EmbedChapters, value => Change(o with { EmbedChapters = value })));
                }
                if (o.Mode != MediaMode.Video)
                {
                    if (o.Mode == MediaMode.Audio && profile.AudioFiles is { } audio)
                    {
                        var available = audio.Where(f => f.Id == "" || info?.Audio == null
                            || info.Audio.Contains(f.Id)).ToArray();
                        Row("音频编码", Formats(available, o.Audio, v => Change(o with { Audio = v })));
                    }
                    else
                        Spec("音频编码", info?.Audio, o.Audio, v => Change(o with { Audio = v }));
                    if (info?.AudioBitrates is { Length: > 0 } || o.AudioBitrate > 0)
                        Row("音频码率", Pick((info?.AudioBitrates ?? []).Prepend(0), o.AudioBitrate,
                            v => v == 0 ? "自动" : $"{v / 1000m:0.#} kb/s",
                            v => Change(o with { AudioBitrate = v })));
                    if (info?.AudioTracks is { Length: > 1 } || o.AudioTrack != "")
                    {
                        var tracks = info?.AudioTracks ?? [];
                        Row("音轨", Pick(tracks.Select(t => t.Id).Prepend(""), o.AudioTrack,
                            v => v == "" ? "自动" : tracks.FirstOrDefault(t => t.Id == v)?.Label ?? v,
                            v => Change(o with { AudioTrack = v })));
                    }
                }
            }
        }
        if (!current || info?.Access == Access.Unknown)
            rows.Add(B("核对可用选项", () => Inspect(o), "", "accent"));
        if (!current || info == null)
            return;
        if (info.Bytes is long bytes)
            rows.Add(T((info.Estimated ? "样本约 " : "样本 ") + Bytes(bytes), 12, "SecondaryText"));
        if (info.Access is Access.Required or Access.Suggested && sites.Accounts.ContainsKey(file.Site))
            rows.Add(Col("*,Auto", Wrap(info.Message, "SecondaryText", 12),
                B("登录", () => _ = Login(file.Site), "", "accent")));
        else if (info.Access is Access.Unknown or Access.Denied or Access.Required)
            rows.Add(Wrap(info.Message, "Error"));
    }
}
