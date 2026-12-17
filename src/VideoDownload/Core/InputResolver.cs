namespace VideoDownload.Core;

/// <summary>入口处理方在提取时确定。无法识别的原文也保留在失败清单中。</summary>
public readonly record struct SiteInput(string? Site, string Input);
public record InputRequest(SiteInput Source, IReadOnlyList<Output>? History = null);

public abstract record InputResult(InputRequest Request);
public sealed record ResolvedInput(InputRequest Request, Catalog Catalog) : InputResult(Request);
public sealed record InputFailure(InputRequest Request, string Reason, string? LoginSite = null) : InputResult(Request);

/// <summary>输入去重按提取方和原文，站点解析后的规范入口另按 Catalog.Key 去重。</summary>
public sealed class InputResolver(Sites sites)
{
    public InputRequest[] Prepare(string raw, string? sourceSite = null, IEnumerable<Output>? history = null)
    {
        var saved = history?.ToArray();
        if (sourceSite != null)
            return [new(new(sourceSite, raw), saved)];

        return raw.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SelectMany(Route).Distinct().Select(source => new InputRequest(source, saved)).ToArray();
    }

    private IEnumerable<SiteInput> Route(string line)
    {
        // 完整地址沿用直接匹配的优先级。分享文案提取出来的局部编号不再二次匹配。
        var direct = sites.All.Values.FirstOrDefault(site => site.Matches(line));
        if (direct != null)
            return [new(direct.Id, line)];
        return sites.All.Values
            .SelectMany(site => site.ExtractInputs(line).Select(input => new SiteInput(site.Id, input)))
            .DefaultIfEmpty(new SiteInput(null, line));
    }

    public async Task<InputResult> Resolve(InputRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = request.Source;
        try
        {
            var handler = source.Site == null ? sites.Match(source.Input) : sites.All[source.Site];
            var catalog = await handler.Resolve(source.Input, token);
            token.ThrowIfCancellationRequested();
            return new ResolvedInput(request, catalog);
        }
        catch (LoginRequired e) when (!token.IsCancellationRequested)
        {
            return new InputFailure(request, e.Message, e.Site ?? source.Site);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            return new InputFailure(request, LocalData.Reason(e));
        }
    }
}
