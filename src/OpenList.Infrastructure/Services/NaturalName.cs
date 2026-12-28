using System.Globalization;
using System.Text.RegularExpressions;

namespace OpenList.Infrastructure.Services;

// 与 frontend/src/utils/naturalName.ts 一致。LINQ 在分页前为每项生成一次排序键。
internal readonly partial struct NaturalName(string name) : IComparable<NaturalName>
{
    private static readonly StringComparer Numeric = StringComparer.Create(
        CultureInfo.GetCultureInfo("zh-CN"), CompareOptions.NumericOrdering);
    private readonly string _original = name;
    private readonly string _key = Numerals().Replace(name, match =>
    {
        var end = match.Index + match.Length;
        if (end < name.Length && (match.Index == 0 || name[match.Index - 1] != '第') &&
            char.IsLetter(name[end]) && !"章回集季期卷部篇话話节節册冊页頁幕讲講课課段曲首年日月号號".Contains(name[end]))
            return match.Value;
        return DecimalText(match.Value);
    });

    public int CompareTo(NaturalName other)
    {
        var diff = Numeric.Compare(_key, other._key);
        return diff != 0 ? diff : string.CompareOrdinal(_original, other._original);
    }

    [GeneratedRegex("[零〇一二两兩三四五六七八九十百千万萬亿億]+")]
    private static partial Regex Numerals();

    private static string DecimalText(string text)
    {
        var digits = string.Create(text.Length, text, static (buffer, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var ch = source[i];
                var digit = ch switch { '〇' => 0, '两' or '兩' => 2, _ => "零一二三四五六七八九".IndexOf(ch) };
                buffer[i] = digit < 0 ? ch : (char)('0' + digit);
            }
        });
        if (digits.All(char.IsAsciiDigit)) return digits;

        long total = 0;
        int section = 0, digit = 0, lastSmall = 10000, lastLarge = int.MaxValue;
        foreach (var ch in digits)
        {
            var unit = ch switch
            {
                '十' => 10, '百' => 100, '千' => 1000,
                '万' or '萬' => 10000, '亿' or '億' => 100000000, _ => 0,
            };
            if (unit == 0)
            {
                if (digit != 0) return text;
                digit = ch - '0';
            }
            else if (unit < 10000)
            {
                if (unit >= lastSmall || (digit == 0 && (unit != 10 || section != 0))) return text;
                section += Math.Max(1, digit) * unit;
                lastSmall = unit;
                digit = 0;
            }
            else
            {
                if (unit >= lastLarge || section + digit == 0) return text;
                total += (long)(section + digit) * unit;
                lastLarge = unit;
                lastSmall = 10000;
                section = digit = 0;
            }
        }
        return (total + section + digit).ToString(CultureInfo.InvariantCulture);
    }
}
