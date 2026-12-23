using Avalonia.Controls;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    // 切换模式时只在当前编辑范围记住容器，不把隐藏的容器写入任务或偏好。
    private readonly Dictionary<(OptionGroup Group, string? Node, ResourceRef? File, MediaMode Mode), string> containersByMode = [];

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
        var intent = target != null ? s.For(target) : s.Batch(file);
        samples.TryGetValue(key, out var cached);
        var info = cached.Node == sample.Id ? cached.Info : null;
        var current = cached.Node == sample.Id && cached.Options == profile.Effective(intent);
        void Inspect(Options value) =>
            _ = Run("正在核对可用选项…", ct => InspectSample(s, sample, profile.Effective(value), ct));
        void Change(Options value)
        {
            if (target == null)
                s.SetBatch(file, value);
            else
                s.Override(target, value);
            message = "";
            if (sample.File!.InspectOnDownload) Draw();
            else Inspect(value);
        }
        void ChangeMedia(MediaOptions media) => Change(new(Media: media));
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
                Formats(formats, intent.Format, id => Change(intent with { Format = id }))));
        else if (profile.Media is { Modes: { Length: > 0 } modes } media && intent.Media is { } currentMedia)
        {
            static string Name(MediaMode m) => m switch
            {
                MediaMode.Audio => "仅音频",
                MediaMode.Video => "仅视频",
                _ => "视频 + 音频",
            };
            void SwitchMode(MediaMode mode)
            {
                var id = target?.Id;
                var reference = target?.File?.Reference;
                if (currentMedia.Container != "")
                    containersByMode[(key, id, reference, currentMedia.Mode)] = currentMedia.Container;
                // 首次进入某模式时，只复用目标模式也声明支持的容器。
                var container = containersByMode.GetValueOrDefault((key, id, reference, mode))
                    ?? modes.Select(m => containersByMode.GetValueOrDefault((key, id, reference, m)))
                        .FirstOrDefault(c => c != null && media.For(mode)?.Containers?.Any(f => f.Id == c) == true)
                    ?? "";
                ChangeMedia(media.ChangeMode(currentMedia with { Container = container }, mode));
            }
            rows.Add(Col("*,Auto", title, modes.Length == 1 && modes.Contains(currentMedia.Mode)
                ? T(Name(currentMedia.Mode), 13, "SecondaryText")
                : Pick(modes, currentMedia.Mode, Name, SwitchMode)));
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
                        if (probe.File!.InspectOnDownload) Draw();
                        else _ = Run("正在核对可用选项…", ct => InspectSample(s, probe, value, ct));
                    }));
            if (target == null)
            {
                var counts = nodes.Select(n => checkedOptions.GetValueOrDefault((n.Id, s.For(n)))).ToArray();
                var supports = counts.Count(v => v?.Access is Access.Allowed or Access.Suggested);
                var unverified = counts.Count(v => v == null || v.Access == Access.Unknown);
                rows.Add(Col("*,Auto", Wrap($"支持 {supports} / {nodes.Length} · 待确认 {unverified}", "SecondaryText", 12),
                    B("逐项核对", () => _ = Run("正在核对所选规格…", async ct =>
                    {
                        await Inspection.Run(sites, file.Site, settings.InspectionParallel, nodes.Length,
                            i => InspectNode(s, nodes[i], s.For(nodes[i]), ct), ct);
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
                if (sample.File!.InspectOnDownload) Draw();
                else Inspect(s.Batch(file));
            }, "", "accent"));

        if (profile.Media is { } capabilities && intent.Media is { } o)
        {
            var choices = info?.Media;
            if (o.Mode != MediaMode.Audio)
            {
                var qualities = choices?.Qualities ?? capabilities.QualityLimits ?? [];
                if (qualities.Length > 0 || o.QualityLimit > 0)
                    Row("视频清晰度", Pick(qualities.Select(q => q.Limit).Prepend(0), o.QualityLimit,
                        limit => limit == 0 ? "最佳可用"
                            : qualities.FirstOrDefault(q => q.Limit == limit)?.Label ?? $"上限 {limit}",
                        limit => ChangeMedia(o with { QualityLimit = limit })));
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
                var modeProfile = capabilities.For(o.Mode);
                if (modeProfile?.Containers is { Length: > 0 } containers)
                    Row("输出容器", Formats(containers, o.Container, v => ChangeMedia(o with { Container = v })));
                if (o.Mode != MediaMode.Audio)
                {
                    Spec("视频编码", choices?.Codecs, o.Codec, v => ChangeMedia(o with { Codec = v }));
                    Spec("动态范围", choices?.Ranges, o.Range, v => ChangeMedia(o with { Range = v }));
                    if (choices?.FrameRates is { Length: > 0 } || o.FrameRate > 0)
                        Row("帧率", Pick((choices?.FrameRates ?? []).Prepend(0), o.FrameRate,
                            v => v == 0 ? "自动" : $"{v:0.###} fps", v => ChangeMedia(o with { FrameRate = v })));
                }
                if (capabilities.CanEmbedChapters(o.Mode))
                    rows.Add(Check("写入章节", o.EmbedChapters, value => ChangeMedia(o with { EmbedChapters = value })));
                if (o.Mode != MediaMode.Video)
                {
                    if (modeProfile?.NativeFiles is { Length: > 0 } audio)
                    {
                        var available = audio.Where(f => f.Id == "" || choices?.Audio == null
                            || choices.Audio.Contains(f.Id)).ToArray();
                        Row("音频编码", Formats(available, o.Audio, v => ChangeMedia(o with { Audio = v })));
                    }
                    else
                        Spec("音频编码", choices?.Audio, o.Audio, v => ChangeMedia(o with { Audio = v }));
                    if (choices?.AudioBitrates is { Length: > 0 } || o.AudioBitrate > 0)
                        Row("音频码率", Pick((choices?.AudioBitrates ?? []).Prepend(0), o.AudioBitrate,
                            v => v == 0 ? "自动" : $"{v / 1000m:0.#} kb/s",
                            v => ChangeMedia(o with { AudioBitrate = v })));
                    if ((target != null || nodes.Length == 1)
                        && (choices?.AudioTracks is { Length: > 1 } || o.AudioTrack != ""))
                    {
                        var tracks = choices?.AudioTracks ?? [];
                        Row("音轨", Pick(tracks.Select(t => t.Id).Prepend(""), o.AudioTrack,
                            v => v == "" ? "自动" : tracks.FirstOrDefault(t => t.Id == v)?.Label ?? v,
                            v =>
                            {
                                var value = new Options(Media: o with { AudioTrack = v });
                                s.Override(sample, value);
                                message = "";
                                Inspect(value);
                            }));
                    }
                }
            }
        }
        if (sample.File!.InspectOnDownload)
            rows.Add(Wrap("排到该文件时再核对权限、实际规格和所需空间。", "SecondaryText", 12));
        if (!current || info?.Access == Access.Unknown)
            rows.Add(B("核对可用选项", () => Inspect(intent), "", "accent"));
        if (!current || info == null)
            return;
        if (info.Bytes is long bytes)
            rows.Add(T((info.Estimated ? "样本约 " : "样本 ") + Bytes(bytes), 12, "SecondaryText"));
        if (info.Access is Access.Required or Access.Suggested && info.LoginSite is { } loginSite
            && sites.Accounts.ContainsKey(loginSite))
            rows.Add(Col("*,Auto", Wrap(info.Message, "SecondaryText", 12),
                B("登录", () => _ = Login(loginSite), "", "accent")));
        else if (info.Access is Access.Unknown or Access.Denied or Access.Required)
            rows.Add(Wrap(info.Message, "Error"));
    }
}
