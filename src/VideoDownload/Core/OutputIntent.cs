namespace VideoDownload.Core;

// 同一个候选标识在不同配置定义下可能指向不同成品。自动音频保留动态后缀。
internal sealed record OutputIntent(Options Requested, string? Scope, string? Extension)
{
    private static bool KeepExtension(Options options) => options.Media == null || options.Media.Container != "";

    public static OutputIntent From(Output output) => new(output.Options, output.OptionScope,
        KeepExtension(output.Options) ? Path.GetExtension(output.Path).ToLowerInvariant() : null);

    public static OutputIntent For(Resource file, Options options, string? verified) => new(options,
        OptionGroup.Scope(file, options), KeepExtension(options)
            ? "." + (verified ?? file.Profile?.Choice(options)?.Extension ?? file.Extension) : null);

    private bool SameGroup(Resource file) => !Requested.RequiresGroup
        || Scope != null && Scope == OptionGroup.Scope(file, Requested);

    public Options ForCurrentGroup(Resource file) => SameGroup(file) ? Requested : Requested.WithoutGroup();

    public bool Matches(Resource file, Output proposed) => SameGroup(file) && Requested == proposed.Options
        && (string.IsNullOrEmpty(Extension)
            || Extension.Equals(Path.GetExtension(proposed.Path), StringComparison.OrdinalIgnoreCase));
}
