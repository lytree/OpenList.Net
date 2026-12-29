namespace OpenList.Infrastructure.Services;

public static class SearchTerms
{
    private static bool Han(char c) => c is >= '㐀' and <= '鿿';
    public static IEnumerable<string> Index(string text)
    {
        var lower = text.ToLowerInvariant();
        for (var i = 0; i < lower.Length; i++)
        {
            if (Han(lower[i]))
            {
                yield return lower[i].ToString();
                if (i + 1 < lower.Length && Han(lower[i+1])) yield return lower.Substring(i,2);
            }
            else if (char.IsAsciiLetterOrDigit(lower[i]))
            {
                var start = i;
                while (i + 1 < lower.Length && (char.IsAsciiLetterOrDigit(lower[i+1]) || lower[i+1] is '-' or '_')) i++;
                if (i - start < 64) yield return lower[start..(i+1)];
            }
        }
    }

    public static string[] Split(string query) => query.ToLowerInvariant()
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .Distinct(StringComparer.Ordinal).ToArray();
}
