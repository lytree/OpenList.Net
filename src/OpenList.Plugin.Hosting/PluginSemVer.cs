using System.Globalization;

namespace OpenList.Plugin.Hosting;

/// <summary>SemVer 2.0 版本值（忽略构建元数据）。</summary>
public readonly record struct PluginSemVer(int Major, int Minor, int Patch, string? PreRelease = null)
    : IComparable<PluginSemVer>
{
    public static bool TryParse(string? text, out PluginSemVer version)
    {
        version = default;
        // Version is also a directory name. Never accept paths, whitespace,
        // empty identifiers or non-SemVer characters in either suffix.
        if (string.IsNullOrWhiteSpace(text) || text.Length > 128 || text != text.Trim()) return false;
        var s = text;
        var plus = s.IndexOf('+');
        if (plus >= 0)
        {
            if (!ValidIdentifiers(s[(plus + 1)..], rejectLeadingNumericZero: false)) return false;
            s = s[..plus];
        }
        string? pre = null;
        var dash = s.IndexOf('-');
        if (dash >= 0)
        {
            pre = s[(dash + 1)..];
            s = s[..dash];
            if (!ValidIdentifiers(pre, rejectLeadingNumericZero: true)) return false;
        }
        var parts = s.Split('.');
        if (parts.Length != 3 || parts.Any(p => !IsNumeric(p) || p.Length > 1 && p[0] == '0')) return false;
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor) ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
            return false;
        if (major < 0 || minor < 0 || patch < 0) return false;
        version = new PluginSemVer(major, minor, patch, pre);
        return true;
    }

    private static bool IsNumeric(string value) =>
        value.Length > 0 && value.All(c => c is >= '0' and <= '9');

    private static bool ValidIdentifiers(string value, bool rejectLeadingNumericZero) =>
        value.Split('.').All(p => p.Length > 0 &&
            p.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '-') &&
            (!rejectLeadingNumericZero || !IsNumeric(p) || p.Length == 1 || p[0] != '0'));

    public static PluginSemVer Parse(string text)
        => TryParse(text, out var v) ? v : throw new FormatException($"Invalid semantic version '{text}'.");

    public override string ToString()
        => PreRelease is null ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{PreRelease}";

    public int CompareTo(PluginSemVer other)
    {
        var c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;
        // 无预发布标签的版本高于同号带预发布标签的版本。
        if (PreRelease is null && other.PreRelease is null) return 0;
        if (PreRelease is null) return 1;
        if (other.PreRelease is null) return -1;
        return ComparePreRelease(PreRelease, other.PreRelease);
    }

    private static int ComparePreRelease(string a, string b)
    {
        var pa = a.Split('.');
        var pb = b.Split('.');
        for (var i = 0; i < Math.Min(pa.Length, pb.Length); i++)
        {
            var x = pa[i];
            var y = pb[i];
            var xn = IsNumeric(x);
            var yn = IsNumeric(y);
            int c;
            // Valid numeric identifiers have no leading zeroes, so arbitrary
            // length numbers can be compared without integer overflow.
            if (xn && yn) c = x.Length != y.Length ? x.Length.CompareTo(y.Length) : string.CompareOrdinal(x, y);
            else if (xn) c = -1;          // 数字标识符优先级低于字母标识符
            else if (yn) c = 1;
            else c = string.CompareOrdinal(x, y);
            if (c != 0) return c;
        }
        return pa.Length.CompareTo(pb.Length);
    }

    public static bool operator <(PluginSemVer a, PluginSemVer b) => a.CompareTo(b) < 0;
    public static bool operator >(PluginSemVer a, PluginSemVer b) => a.CompareTo(b) > 0;
    public static bool operator <=(PluginSemVer a, PluginSemVer b) => a.CompareTo(b) <= 0;
    public static bool operator >=(PluginSemVer a, PluginSemVer b) => a.CompareTo(b) >= 0;
}

/// <summary>
/// 兼容范围：支持 <c>&gt;=1.0.0 &lt;2.0.0</c>、空白或逗号分隔的 AND、<c>||</c> 分隔的 OR，
/// 以及 <c>^</c>、<c>~</c>、<c>*</c>、<c>x</c> 通配写法。
/// </summary>
public sealed class PluginSdkRange
{
    private enum Op { Any, Eq, Gt, Ge, Lt, Le }

    private readonly record struct Comparator(Op Op, PluginSemVer Version)
    {
        public bool Matches(PluginSemVer v) => Op switch
        {
            Op.Any => true,
            Op.Eq => v.CompareTo(Version) == 0,
            Op.Gt => v.CompareTo(Version) > 0,
            Op.Ge => v.CompareTo(Version) >= 0,
            Op.Lt => v.CompareTo(Version) < 0,
            Op.Le => v.CompareTo(Version) <= 0,
            _ => false,
        };
    }

    private readonly IReadOnlyList<IReadOnlyList<Comparator>> _orGroups;

    private PluginSdkRange(IReadOnlyList<IReadOnlyList<Comparator>> orGroups) => _orGroups = orGroups;

    public string Original { get; private init; } = string.Empty;

    public static bool TryParse(string? text, out PluginSdkRange range)
    {
        range = null!;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var groups = new List<IReadOnlyList<Comparator>>();
        foreach (var orPart in text.Split("||", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var comparators = new List<Comparator>();
            foreach (var token in Tokenize(orPart))
            {
                if (!TryExpand(token, comparators)) return false;
            }
            if (comparators.Count == 0) comparators.Add(new Comparator(Op.Any, default));
            groups.Add(comparators);
        }
        if (groups.Count == 0) return false;
        range = new PluginSdkRange(groups) { Original = text.Trim() };
        return true;
    }

    public static PluginSdkRange Parse(string text)
        => TryParse(text, out var r) ? r : throw new FormatException($"Invalid SDK range '{text}'.");

    public bool IsSatisfiedBy(PluginSemVer version)
    {
        foreach (var group in _orGroups)
        {
            var all = true;
            foreach (var c in group)
            {
                if (!c.Matches(version)) { all = false; break; }
            }
            if (all) return true;
        }
        return false;
    }

    public bool IsSatisfiedBy(string version)
        => PluginSemVer.TryParse(version, out var v) && IsSatisfiedBy(v);

    private static IEnumerable<string> Tokenize(string text)
    {
        // 先按空白/逗号切分，再把形如 ">= 1.0.0" 的运算符与版本合并。
        var raw = text.Split([' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < raw.Length; i++)
        {
            var token = raw[i];
            if (IsOperatorOnly(token) && i + 1 < raw.Length)
                yield return token + raw[++i];
            else
                yield return token;
        }
    }

    private static bool IsOperatorOnly(string s) => s is ">=" or "<=" or ">" or "<" or "=" or "^" or "~";

    private static bool TryExpand(string token, List<Comparator> output)
    {
        if (token is "*" or "x" or "X")
        {
            output.Add(new Comparator(Op.Any, default));
            return true;
        }

        string? op = null;
        foreach (var candidate in new[] { ">=", "<=", ">", "<", "=", "^", "~" })
        {
            if (token.StartsWith(candidate, StringComparison.Ordinal))
            {
                op = candidate;
                token = token[candidate.Length..].Trim();
                break;
            }
        }

        // 通配写法：1.x / 1.2.x / 1.* / 1.2.*
        if ((op is null or "=") && token.Any(c => c is 'x' or 'X' or '*'))
            return TryExpandWildcard(token, output);

        if (!PluginSemVer.TryParse(token, out var version)) return false;
        switch (op)
        {
            case null or "=":
                output.Add(new Comparator(Op.Eq, version));
                return true;
            case ">":
                // >1.2.3 语义保持严格大于
                output.Add(new Comparator(Op.Gt, version));
                return true;
            case ">=":
                output.Add(new Comparator(Op.Ge, version));
                return true;
            case "<":
                output.Add(new Comparator(Op.Lt, version));
                return true;
            case "<=":
                output.Add(new Comparator(Op.Le, version));
                return true;
            case "^":
                {
                    var upper = version.Major > 0
                        ? new PluginSemVer(version.Major + 1, 0, 0)
                        : version.Minor > 0
                            ? new PluginSemVer(0, version.Minor + 1, 0)
                            : new PluginSemVer(0, 0, version.Patch + 1);
                    output.Add(new Comparator(Op.Ge, version));
                    output.Add(new Comparator(Op.Lt, upper));
                    return true;
                }
            case "~":
                {
                    var upper = new PluginSemVer(version.Major, version.Minor + 1, 0);
                    output.Add(new Comparator(Op.Ge, version));
                    output.Add(new Comparator(Op.Lt, upper));
                    return true;
                }
            default:
                return false;
        }
    }

    private static bool TryExpandWildcard(string token, List<Comparator> output)
    {
        var parts = token.Split('.');
        if (parts.Length is < 1 or > 3) return false;
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)) return false;

        var hasMinor = parts.Length >= 2 && !IsWild(parts[1]);
        var hasPatch = parts.Length >= 3 && !IsWild(parts[2]);
        if (parts.Length >= 3 && !hasMinor && hasPatch) return false;
        var minor = 0;
        var patch = 0;
        if (hasMinor && !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minor)) return false;
        if (hasPatch && !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out patch)) return false;

        output.Add(new Comparator(Op.Ge, new PluginSemVer(major, minor, patch)));
        if (!hasMinor)
            output.Add(new Comparator(Op.Lt, new PluginSemVer(major + 1, 0, 0)));
        else if (!hasPatch)
            output.Add(new Comparator(Op.Lt, new PluginSemVer(major, minor + 1, 0)));
        else
            output.Add(new Comparator(Op.Lt, new PluginSemVer(major, minor, patch + 1)));
        return true;
    }

    private static bool IsWild(string s) => s is "x" or "X" or "*";
}
