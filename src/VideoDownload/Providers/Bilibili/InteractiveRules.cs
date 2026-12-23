using System.Globalization;
using System.Text.RegularExpressions;

namespace VideoDownload.Providers.Bilibili;

internal sealed class InteractiveRules
{
    private static readonly Regex Token = new(
        @"\G\s*(\d+(?:\.\d+)?|[$A-Za-z_][$\w]*|&&|\|\||==|!=|<=|>=|[()+*/%<>!-])",
        RegexOptions.CultureInvariant);
    private static readonly Regex Assignment = new(
        @"^\s*([$A-Za-z_][$\w]*)\s*(=|\+=|-=|\*=|/=|%=)\s*(.+)$",
        RegexOptions.CultureInvariant);
    private static readonly string[][] Operators =
        [["||"], ["&&"], ["==", "!="], ["<", "<=", ">", ">="], ["+", "-"], ["*", "/", "%"]];
    private readonly Dictionary<string, decimal?> values;

    public InteractiveRules() : this([]) { }

    private InteractiveRules(Dictionary<string, decimal?> values) => this.values = values;

    public InteractiveRules Advance(JsonObject? edge, string action = "")
    {
        var next = new InteractiveRules(new(values, StringComparer.Ordinal));
        foreach (var item in edge.Rows("hidden_vars"))
        {
            var id = item.S("id_v2");
            if (id.Length > 0 && (!next.values.ContainsKey(id) || item.N("type") == 2 && !item.Flag("skip_overwrite"))
                && decimal.TryParse(item.S("value"), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                next.values[id] = number;
        }
        foreach (var statement in action.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var match = Assignment.Match(statement);
            if (!match.Success)
            {
                foreach (var name in next.values.Keys.ToArray())
                    next.values[name] = null;
                break;
            }
            var key = match.Groups[1].Value;
            var op = match.Groups[2].Value;
            var value = next.Evaluate(match.Groups[3].Value);
            try
            {
                next.values[key] = op == "=" ? value
                    : Binary(op[..1], next.values.GetValueOrDefault(key), value);
            }
            catch (ArithmeticException) { next.values[key] = null; }
        }
        return next;
    }

    public bool Allows(string condition) => string.IsNullOrWhiteSpace(condition)
        || Evaluate(condition) is decimal result && result != 0;

    private decimal? Evaluate(string expression)
    {
        if (expression.Length > 1024)
            return null;
        var source = expression.Trim();
        var matches = Token.Matches(source);
        if (matches.Count == 0 || matches.Count > 160
            || matches[^1].Index + matches[^1].Length != source.Length)
            return null;
        var tokens = matches.Select(m => m.Groups[1].Value).ToArray();
        var index = 0;
        string Current() => index < tokens.Length ? tokens[index] : "";
        decimal? Parse(int level)
        {
            if (level == Operators.Length)
            {
                var token = Current();
                if (token == "")
                    throw new FormatException();
                index++;
                if (token == "(")
                {
                    var inner = Parse(0);
                    if (Current() != ")")
                        throw new FormatException();
                    index++;
                    return inner;
                }
                return token switch
                {
                    "!" => Parse(level) is decimal n ? Bool(n == 0) : null,
                    "-" => -Parse(level),
                    "+" => Parse(level),
                    "true" => 1,
                    "false" => 0,
                    ")" => throw new FormatException(),
                    _ => decimal.TryParse(token, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
                        out var number) ? number : values.GetValueOrDefault(token),
                };
            }
            var left = Parse(level + 1);
            while (Operators[level].Contains(Current()))
            {
                var op = tokens[index++];
                left = Binary(op, left, Parse(level + 1));
            }
            return left;
        }

        try
        {
            var result = Parse(0);
            return index == tokens.Length ? result : null;
        }
        catch (Exception e) when (e is FormatException or ArithmeticException) { return null; }
    }

    private static decimal Bool(bool value) => value ? 1 : 0;

    private static decimal? Binary(string op, decimal? left, decimal? right)
    {
        if (op == "&&" && (left == 0 || right == 0))
            return 0;
        if (op == "||" && (left is decimal a && a != 0 || right is decimal b && b != 0))
            return 1;
        if (!left.HasValue || !right.HasValue)
            return null;
        return op switch
        {
            "&&" => Bool(left != 0 && right != 0),
            "||" => Bool(left != 0 || right != 0),
            "==" => Bool(left == right),
            "!=" => Bool(left != right),
            "<" => Bool(left < right),
            "<=" => Bool(left <= right),
            ">" => Bool(left > right),
            ">=" => Bool(left >= right),
            "+" => left + right,
            "-" => left - right,
            "*" => left * right,
            "/" => left / right,
            "%" => left % right,
            _ => null,
        };
    }
}
