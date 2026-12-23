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
            .SelectMany(sites.Routes.ForLine).Distinct().Select(source => new InputRequest(source, saved)).ToArray();
    }

    public async Task<InputResult> Resolve(InputRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = request.Source;
        try
        {
            if (source.Site == null)
                return new InputFailure(request, "暂不支持或无法唯一识别该地址，请检查链接或分行输入。");
            var handler = sites.Require(source.Site);
            var catalog = await handler.Resolve(source.Input, token);
            token.ThrowIfCancellationRequested();
            // 允许规范化来源地址及委托其他文件处理方，但收藏与历史必须沿用认领入口。
            if (catalog.Site != source.Site)
                return new InputFailure(request, "解析结果与原入口不一致，请检查来源适配器。");
            NodeIds.Bind(catalog.Root);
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
