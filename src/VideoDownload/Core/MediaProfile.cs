namespace VideoDownload.Core;

public enum MediaMode
{
    VideoAndAudio,
    Video,
    Audio,
}

/// <summary>
/// 提交时冻结的输出意图。MaxHeight 为零表示最佳可用，正值是来源声明的画质上限，像素校验由来源指定。
/// 编码、音频和动态范围的空值表示自动匹配，具体可用组合由处理方复查。
/// </summary>
public record MediaOptions(
    MediaMode Mode = MediaMode.VideoAndAudio,
    int MaxHeight = 0,
    string Codec = "",
    string Container = "",
    string Audio = "",
    string Range = "",
    decimal FrameRate = 0,
    long AudioBitrate = 0,
    string AudioTrack = "",
    bool EmbedChapters = false
)
{
    // 音轨标识只在当前资源内稳定，不能随整个配置组传播。
    internal MediaOptions ForBatch() => this with { AudioTrack = "" };
}

/// <summary>当前身份下的动态候选，既不参与任务判重，也不写入工作区。</summary>
public record MediaAvailability(
    MediaQualityChoice[]? Qualities = null,
    string[]? Codecs = null,
    string[]? Audio = null,
    string[]? Ranges = null,
    decimal[]? FrameRates = null,
    long[]? AudioBitrates = null,
    MediaTrackChoice[]? AudioTracks = null
);

/// <summary>Limit 是同一配置组内稳定的正数上限，Label 由来源提供，不参与偏好与判重。</summary>
public record MediaQualityChoice(int Limit, string Label);

/// <summary>可显式选择的音轨。Id 用于再次定位，Label 只用于描述语言、编码或码率。</summary>
public record MediaTrackChoice(string Id, string Label);

/// <summary>来源声明的静态媒体能力。动态组合及权限由 Inspect 逐文件复核。</summary>
public record MediaProfile(
    MediaMode[] Modes,
    OutputChoice[]? Containers = null,
    OutputChoice[]? AudioFiles = null,
    MediaMode[]? ChapterModes = null
)
{
    public bool CanEmbedChapters(MediaMode mode) => Modes.Contains(mode) && ChapterModes?.Contains(mode) == true;

    public MediaOptions Defaults => Effective(new(Mode: Modes.First(),
        Audio: Modes[0] == MediaMode.Audio ? AudioFiles?.FirstOrDefault()?.Id ?? "" : ""));

    // 切到纯音频时保留会话中的容器偏好，生成任务时再剔除不适用的字段。
    public MediaOptions ChangeMode(MediaOptions value, MediaMode mode)
    {
        var next = Effective(value with
        {
            Mode = mode,
            Audio = mode == MediaMode.Audio && value.Audio == ""
                ? AudioFiles?.FirstOrDefault()?.Id ?? "" : value.Audio,
        });
        return mode == MediaMode.Audio ? next with { Container = value.Container } : next;
    }

    public MediaOptions Effective(MediaOptions value)
    {
        var chapters = CanEmbedChapters(value.Mode) && value.EmbedChapters;
        if (value.Mode == MediaMode.Audio)
            return new(Mode: value.Mode, Audio: value.Audio, AudioBitrate: value.AudioBitrate,
                AudioTrack: value.AudioTrack, EmbedChapters: chapters);

        var video = value with
        {
            Container = Containers is not { Length: > 0 } ? ""
                : value.Container == "" ? Containers[0].Id : value.Container,
            EmbedChapters = chapters,
        };
        return value.Mode == MediaMode.Video
            ? video with { Audio = "", AudioBitrate = 0, AudioTrack = "" }
            : video;
    }

    public OutputChoice? Choice(MediaOptions value) => value.Mode == MediaMode.Audio
        ? AudioFiles?.FirstOrDefault(f => f.Id == value.Audio)
        : Containers?.FirstOrDefault(f => f.Id == value.Container);

    public bool Supports(MediaOptions value)
    {
        if (!Modes.Contains(value.Mode))
            return false;
        if (value.Mode == MediaMode.Audio)
            return AudioFiles is not { Length: > 0 } || Choice(value) != null;
        return Containers is { Length: > 0 } ? Choice(value) != null : value.Container == "";
    }
}
