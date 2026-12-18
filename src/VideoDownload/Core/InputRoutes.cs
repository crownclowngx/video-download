namespace VideoDownload.Core;

/// <summary>仅在组装时声明。未列出的站点保持原有自研入口优先级。</summary>
public sealed record InputRouting(
    Func<string, IEnumerable<(int Offset, string Input)>> Candidates,
    string? Fallback = null, params string[] Specialized);

/// <summary>本地识别不联网。兜底永远看不到分享原文，也不参与专属整行匹配。</summary>
internal sealed class InputRoutes
{
    private readonly InputRouting? routing;
    private readonly ISite[][] tiers;
    private readonly ISite? fallback;

    public InputRoutes(Dictionary<string, ISite> sites, InputRouting? routing)
    {
        this.routing = routing;
        var specialized = routing?.Specialized ?? [];
        var assigned = specialized.ToHashSet();
        if (assigned.Count != specialized.Length || routing?.Fallback is { } id && !assigned.Add(id)
            || assigned.Any(key => !sites.ContainsKey(key)))
            throw new InvalidOperationException("入口配置重复或未注册。");
        fallback = routing?.Fallback is { } last ? sites[last] : null;
        tiers = [sites.Values.Where(s => !assigned.Contains(s.Id)).ToArray(),
            specialized.Select(key => sites[key]).ToArray()];
    }

    public string? Unique(string source)
    {
        var inputs = ForLine(source).Distinct().Take(2).ToArray();
        return inputs.Length == 1 ? inputs[0].Site : null;
    }

    // 同级直接匹配冲突时不能按容器枚举顺序猜测旧收藏归属。
    private SiteInput? Claim(string value, HashSet<SiteInput>? extracted = null, HashSet<SiteInput>? mapped = null)
    {
        SiteInput? owner = null;
        foreach (var tier in tiers)
        {
            SiteInput? match = null;
            foreach (var site in tier)
            {
                // 分享提取的局部编号绑定原站点，不能交给别的站点二次识别。
                var input = extracted == null ? null : site.ExtractInputs(value)
                    .FirstOrDefault(x => extracted.Contains(new(site.Id, x)));
                if (input != null)
                    mapped!.Add(new(site.Id, input));
                else if (!site.Matches(value))
                    continue;
                match = match == null ? new(site.Id, input ?? value) : new(null, value);
            }
            owner ??= match;
            if (owner != null && extracted == null)
                break;
        }
        return owner;
    }

    public IEnumerable<SiteInput> ForLine(string line)
    {
        if (Claim(line) is { } whole)
            return [whole];

        var extracted = tiers.SelectMany(t => t).SelectMany(s => s.ExtractInputs(line)
            .Select(value => new SiteInput(s.Id, value))).Distinct().ToArray();
        if (fallback == null && tiers[1].Length == 0)
            return extracted.DefaultIfEmpty(new SiteInput(null, line));

        var results = new List<(int Offset, SiteInput Input)>();
        var unclaimed = new List<(int Offset, string Input)>();
        var known = extracted.ToHashSet();
        var mapped = new HashSet<SiteInput>();
        foreach (var (offset, candidate) in routing!.Candidates(line))
        {
            if (Claim(candidate, known, mapped) is { } owner)
                results.Add((offset, owner));
            else if (fallback != null)
                unclaimed.Add((offset, candidate));
        }

        var uncertain = false;
        foreach (var item in extracted.Where(x => !mapped.Contains(x)))
        {
            int offset = line.IndexOf(item.Input, StringComparison.Ordinal);
            results.Add((offset, item));
            // 仅能结合上下文识别的编号可能来自某个剩余输入，不能再次外发。
            uncertain |= offset < 0 || unclaimed.Any(x => offset >= x.Offset && offset < x.Offset + x.Input.Length);
        }
        foreach (var (offset, value) in unclaimed)
        {
            var site = !uncertain && fallback!.Matches(value) ? fallback.Id : null;
            results.Add((offset, new(site, value)));
        }
        return results.OrderBy(r => r.Offset).Select(r => r.Input).DefaultIfEmpty(new SiteInput(null, line));
    }
}
