namespace VideoDownload.Core;

/// <summary>标识用于保存与匹配，名称只展示。后缀由来源声明，不从显示文字推断。</summary>
public record OutputChoice(string Id, string Label, string Extension);

/// <summary>
/// 同一处理方、类型和配置标识下的文件共用批量设置。来源以不同标识区分能力不同的子集。
/// 固定文件无需声明配置。Formats 是非媒体文件的互斥输出，媒体按模式选择封装或原生音频。
/// </summary>
public record OutputProfile(
    string Id,
    MediaMode[]? Modes = null,
    OutputChoice[]? Containers = null,
    OutputChoice[]? AudioFiles = null,
    OutputChoice[]? Formats = null,
    bool Chapters = false
)
{
    public Options Defaults => new(
        Mode: Modes?.FirstOrDefault() ?? MediaMode.VideoAndAudio,
        Container: Containers?.FirstOrDefault()?.Id ?? "",
        Audio: Modes?.FirstOrDefault() == MediaMode.Audio ? AudioFiles?.FirstOrDefault()?.Id ?? "" : "",
        Format: Formats?.FirstOrDefault()?.Id ?? ""
    );

    // 只保留会影响当前成品的参数。不能用新默认值覆盖用户明确指定但已不可用的选项。
    public Options Effective(Options value)
    {
        if (Formats is { Length: > 0 })
            return new(Container: "", Format: value.Format == "" ? Formats[0].Id : value.Format);
        if (value.Container == "" && value.Mode != MediaMode.Audio)
            value = value with { Container = Defaults.Container };
        return value.Mode switch
        {
            MediaMode.Audio => new(Mode: value.Mode, Audio: value.Audio, AudioBitrate: value.AudioBitrate,
                AudioTrack: value.AudioTrack),
            MediaMode.Video => value with { Audio = "", AudioBitrate = 0, AudioTrack = "", Format = "",
                EmbedChapters = Chapters && value.EmbedChapters },
            _ => value with { Format = "", EmbedChapters = Chapters && value.EmbedChapters },
        };
    }

    public OutputChoice? Choice(Options value) =>
        Formats != null ? Formats.FirstOrDefault(f => f.Id == value.Format)
        : value.Mode == MediaMode.Audio
            ? AudioFiles?.FirstOrDefault(f => f.Id == value.Audio)
        : Containers?.FirstOrDefault(f => f.Id == value.Container);

    public bool Supports(Options value)
    {
        if (Formats != null)
            return Choice(value) != null;
        if (Modes?.Contains(value.Mode) != true)
            return false;
        var choices = value.Mode == MediaMode.Audio ? AudioFiles : Containers;
        return choices == null || Choice(value) != null;
    }

    public static bool ValidExtension(string ext) =>
        ext.Length is > 0 and <= 32 && ext.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');
}

public readonly record struct OptionGroup(string Site, TypeKey Kind, string Profile)
{
    public static OptionGroup For(Resource file) => new(file.Site, file.Kind, file.Profile!.Id);

    public string PreferenceKey => string.Join("/", new[] { Site, Kind.Scope, Kind.Id, Profile }
        .Select(Uri.EscapeDataString));
}
