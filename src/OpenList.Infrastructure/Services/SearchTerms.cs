namespace OpenList.Infrastructure.Services;

public static class SearchTerms
{
    public static string[] Split(string query) => query.ToLowerInvariant()
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .Distinct(StringComparer.Ordinal).ToArray();
}
