namespace VideoDownload.Core;

/// <summary>标识用于保存与匹配，名称只展示。后缀由来源声明，不从显示文字推断。</summary>
public record OutputChoice(string Id, string Label, string Extension);

/// <summary>
/// 同一处理方、类型和配置标识下的文件共用批量设置。来源以不同标识区分能力不同的子集。
/// 固定文件无需声明配置。Formats 是非媒体文件的互斥输出，媒体按模式选择封装或原生音频。
/// </summary>
public record OutputProfile(
    string Id,
    OutputChoice[]? Formats = null,
    MediaProfile? Media = null
)
{
    public Options Defaults => Media != null
        ? new(Media: Media.Defaults)
        : new(Format: Formats?.FirstOrDefault()?.Id ?? "");

    // 只保留影响成品的字段。显式指定但失效的候选仍交给 Supports 报告。
    public Options Effective(Options value) => Media != null
        ? new(Media: value.Media == null ? Media.Defaults : Media.Effective(value.Media))
        : new(Format: value.Format == "" ? Defaults.Format : value.Format);

    internal Options? Preference(Options? candidate, bool sameGroup)
    {
        if (candidate == null || (Media != null) != (candidate.Media != null))
            return null;
        if (!sameGroup && candidate.Media is { } media)
            candidate = candidate with { Media = media.WithoutGroup() };
        var effective = Effective(candidate.ForBatch());
        return Supports(effective) ? effective : null;
    }

    public OutputChoice? Choice(Options value) => Media != null && value.Media != null
        ? Media.Choice(value.Media)
        : Formats?.FirstOrDefault(f => f.Id == value.Format);

    public bool Supports(Options value) => Media != null
        ? value.Media != null && Media.Supports(value.Media)
        : Formats == null || Choice(value) != null;

    public static bool ValidExtension(string ext) =>
        ext.Length is > 0 and <= 32 && ext.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');
}

// 回填历史与单文件覆盖使用同一规则。作用域丢失的旧档位也需确认，不能套用新组的同值档位。
internal sealed record OutputIntent(Options Requested, string? Scope, string? FixedExtension)
{
    public static OutputIntent From(Output output) => new(output.Options, output.OptionScope,
        output.Options == new Options() ? Path.GetExtension(output.Path).ToLowerInvariant() : null);

    public static OutputIntent For(Resource file, Options options, string? verified) => new(options,
        OptionGroup.Scope(file, options), file.Profile == null ? "." + (verified ?? file.Extension) : null);

    public Options ForCurrentGroup(Resource file) =>
        Requested.Media is { RequiresGroup: true } media && (Scope == null || Scope != OptionGroup.Scope(file, Requested))
            ? Requested with { Media = media.WithoutGroup() }
            : Requested;
}

public readonly record struct OptionGroup(string Site, TypeKey Kind, string Profile)
{
    public static OptionGroup For(Resource file) => new(file.Site, file.Kind, file.Profile!.Id);

    internal static string? Scope(Resource file, Options options) =>
        file.Profile != null && options.Media?.RequiresGroup == true ? For(file).PreferenceKey : null;

    public string PreferenceKey => string.Join("/", new[] { Site, Kind.Scope, Kind.Id, Profile }
        .Select(Uri.EscapeDataString));
}
