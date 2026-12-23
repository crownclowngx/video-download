namespace VideoDownload.Core;

public enum MediaMode
{
    VideoAndAudio,
    Video,
    Audio,
}

/// <summary>
/// 提交时冻结的输出意图。QualityLimit 为零表示最佳可用，正值是来源声明的画质上限，像素校验由来源指定。
/// 编码、音频和动态范围的空值表示自动匹配，具体可用组合由处理方复查。
/// </summary>
public record MediaOptions(
    MediaMode Mode = MediaMode.VideoAndAudio,
    [property: System.Text.Json.Serialization.JsonRequired] int QualityLimit = 0,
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
    internal bool RequiresGroup => QualityLimit > 0 || Container != "";
    internal MediaOptions WithoutGroup() => this with { QualityLimit = 0, Container = "" };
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

/// <summary>每种模式独立声明可选容器或原生音频文件。两者都省略时使用固定后缀。</summary>
public record MediaModeProfile(
    MediaMode Mode,
    OutputChoice[]? Containers = null,
    OutputChoice[]? NativeFiles = null,
    bool CanEmbedChapters = false
);

/// <summary>静态候选决定选项的适用范围，动态组合及权限由 Inspect 逐文件复核。</summary>
public sealed class MediaProfile
{
    private readonly Dictionary<MediaMode, MediaModeProfile> profiles;
    public MediaProfile(MediaModeProfile[] modes)
    {
        if (modes.Length == 0 || modes.Any(m => m.NativeFiles is { Length: > 0 }
            && (m.Mode != MediaMode.Audio || m.Containers is { Length: > 0 })))
            throw new ArgumentException("请声明媒体模式，原生音频文件与可选容器互斥。", nameof(modes));
        profiles = modes.ToDictionary(m => m.Mode);
        Modes = modes.Select(m => m.Mode).ToArray();
    }

    public MediaMode[] Modes { get; }
    public MediaQualityChoice[]? QualityLimits { get; init; }
    public MediaModeProfile? For(MediaMode mode) => profiles.GetValueOrDefault(mode);
    public bool CanEmbedChapters(MediaMode mode) => For(mode)?.CanEmbedChapters == true;
    public MediaOptions Defaults => Effective(new(Mode: Modes[0]));

    public MediaOptions ChangeMode(MediaOptions value, MediaMode mode)
    {
        var profile = For(mode);
        var container = profile?.Containers?.Any(c => c.Id == value.Container) == true ? value.Container : "";
        var audio = profile?.NativeFiles is { Length: > 0 } files && !files.Any(f => f.Id == value.Audio)
            ? files[0].Id : value.Audio;
        return Effective(value with { Mode = mode, Container = container, Audio = audio });
    }

    public MediaOptions Effective(MediaOptions value)
    {
        var profile = For(value.Mode);
        var container = profile?.Containers is not { Length: > 0 } containers ? ""
            : value.Container == "" ? containers[0].Id : value.Container;
        var chapters = CanEmbedChapters(value.Mode) && value.EmbedChapters;
        if (value.Mode == MediaMode.Audio)
        {
            var audio = value.Audio == "" && profile?.NativeFiles is { Length: > 0 } files
                && !files.Any(f => f.Id == "") ? files[0].Id : value.Audio;
            return new(Mode: value.Mode, Container: container, Audio: audio, AudioBitrate: value.AudioBitrate,
                AudioTrack: value.AudioTrack, EmbedChapters: chapters);
        }
        var video = value with { Container = container, EmbedChapters = chapters };
        return value.Mode == MediaMode.Video
            ? video with { Audio = "", AudioBitrate = 0, AudioTrack = "" }
            : video;
    }

    public OutputChoice? Choice(MediaOptions value)
    {
        var profile = For(value.Mode);
        return profile?.Containers?.FirstOrDefault(f => f.Id == value.Container)
            ?? profile?.NativeFiles?.FirstOrDefault(f => f.Id == value.Audio);
    }

    public bool Supports(MediaOptions value)
    {
        if (For(value.Mode) is not { } profile)
            return false;
        if (profile.NativeFiles is { Length: > 0 })
            return value.Container == "" && Choice(value) != null;
        return profile.Containers is { Length: > 0 } ? Choice(value) != null : value.Container == "";
    }
}
