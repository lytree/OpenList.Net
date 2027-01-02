using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenList.Media.Domain;

namespace OpenList.Media.Endpoints;

// P3-S1a private, test-host-only HTTP wire. This is not a provider binding
// or a portable authorization. Request values are selectors only.
internal sealed record StandaloneProviderAdminInteractionRuntime(bool IsolatedEnabled = false, long AdminUserId = 0);
internal sealed record StandaloneProviderAdminSyntheticSupplier(IStandaloneProviderAdminSyntheticSource? Source = null);
internal interface IStandaloneProviderAdminSyntheticSource
{
    StandaloneProviderHostStamp? Current(string source);
    bool Configured(StandaloneProviderTextRequest request);
    Task<IReadOnlyList<StandaloneProviderTextRow>?> SearchAsync(StandaloneProviderTextRequest request, StandaloneProviderTextQuery query, CancellationToken ct);
    Task<StandaloneProviderTextRow?> DetailAsync(StandaloneProviderTextRequest request, string syntheticId, MediaLibraryType type, string language, CancellationToken ct);
}
internal sealed record StandaloneProviderAdminScope(long LibraryId, long ItemId, long ItemRevision, long PolicyRevision)
{
    internal StandaloneProviderTextRequest Request(string source) => new(LibraryId, ItemId, ItemRevision, PolicyRevision, source);
}
internal sealed record StandaloneProviderAdminInput(StandaloneProviderAdminScope Scope, string Source, Guid SearchId, Guid CandidateId);
internal sealed record StandaloneProviderAdminValues(string Title, [property: JsonPropertyName("original_title")] string? OriginalTitle, int? Year, string? Overview)
{
    internal static StandaloneProviderAdminValues From(StandaloneWorkResult work) => new(work.Title, work.OriginalTitle, work.Year, work.Overview);
    internal static StandaloneProviderAdminValues From(StandaloneWorkInput input) => new(input.Title!, input.OriginalTitle, input.Year, input.Overview);
}
internal sealed record StandaloneProviderAdminCandidate(Guid CandidateId, string Title,
    [property: JsonPropertyName("original_title")] string? OriginalTitle, int? Year, string? Overview);
internal sealed record StandaloneProviderAdminHistoryRow(long HistoryRevision, long ItemRevision, string Kind, string? Source,
    IReadOnlyList<string> ChangedFields, DateTimeOffset RecordedAt);

internal static class StandaloneProviderAdminInteractionContracts
{
    private const int JsonLimit = 1024;
    private const long JsMax = 9_007_199_254_740_991;
    internal static bool Positive(long v) => v is > 0 and <= JsMax;
    internal static bool Source(string? v) => v is "tmdb" or "code";
    private static bool CanonicalLong(string? raw, out long n)
    {
        n = 0;
        return raw != null && long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out n) &&
            raw == n.ToString(CultureInfo.InvariantCulture) && n is >= 0 and <= JsMax;
    }
    private static bool CanonicalGuid(JsonElement value, out Guid guid)
    {
        guid = Guid.Empty;
        return value.ValueKind == JsonValueKind.String && Guid.TryParseExact(value.GetString(), "D", out guid) &&
            guid != Guid.Empty && value.GetString() == guid.ToString("D");
    }
    private static bool CanonicalNumber(JsonElement value, out long n)
    {
        n = 0;
        return value.ValueKind == JsonValueKind.Number && CanonicalLong(value.GetRawText(), out n);
    }
    internal static StandaloneProviderAdminScope? Query(HttpContext http, long libraryId, long itemId, bool history, out long after)
    {
        after = 0;
        if (!Positive(libraryId) || !Positive(itemId)) return null;
        var query = http.Request.Query;
        if (query.Count != 2 && !(history && query.Count == 3) ||
            query.Keys.Any(k => k is not ("itemRevision" or "policyRevision") && !(history && k == "afterRevision")) ||
            query.Any(q => q.Value.Count != 1) ||
            !CanonicalLong(query["itemRevision"], out var itemRevision) || !Positive(itemRevision) ||
            !CanonicalLong(query["policyRevision"], out var policyRevision) || !Positive(policyRevision)) return null;
        if (query.ContainsKey("afterRevision") && !CanonicalLong(query["afterRevision"], out after)) return null;
        return new(libraryId, itemId, itemRevision, policyRevision);
    }
    internal static async Task<StandaloneProviderAdminInput?> BodyAsync(HttpContext http, long libraryId, long itemId, bool preview)
    {
        if (!Positive(libraryId) || !Positive(itemId) || http.Request.Query.Count != 0 ||
            http.Request.ContentLength is <= 0 or > JsonLimit || http.Request.Headers.ContainsKey("Content-Encoding") ||
            !Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var type) ||
            !string.Equals(type.MediaType.Value, "application/json", StringComparison.OrdinalIgnoreCase)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var buffer = new byte[JsonLimit + 1]; int length = 0;
        try
        {
            while (length < buffer.Length)
            {
                var n = await http.Request.Body.ReadAsync(buffer.AsMemory(length), timeout.Token);
                if (n == 0) break;
                length += n;
            }
            if (length is <= 0 or > JsonLimit || http.Request.ContentLength is long declared && declared != length) return null;
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 2 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            long revision = 0, policy = 0; string? source = null; Guid search = Guid.Empty, candidate = Guid.Empty;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (!keys.Add(p.Name)) return null;
                switch (p.Name)
                {
                    case "expectedItemRevision" when CanonicalNumber(p.Value, out revision): break;
                    case "expectedPolicyRevision" when CanonicalNumber(p.Value, out policy): break;
                    case "source" when p.Value.ValueKind == JsonValueKind.String: source = p.Value.GetString(); break;
                    case "searchId" when preview && CanonicalGuid(p.Value, out search): break;
                    case "candidateId" when preview && CanonicalGuid(p.Value, out candidate): break;
                    default: return null;
                }
            }
            return keys.Count == (preview ? 5 : 3) && Positive(revision) && Positive(policy) && Source(source) &&
                (!preview || search != Guid.Empty && candidate != Guid.Empty)
                ? new(new(libraryId, itemId, revision, policy), source!, search, candidate) : null;
        }
        catch (Exception ex) when (ex is JsonException or OperationCanceledException or IOException or InvalidOperationException)
        { return null; }
    }
    // Do not expose even a path or ticket in a nominally textual field.
    private static bool Safe(string? text, int max, bool multiline = false) => text == null || text.Length <= max &&
        !text.Any(c => char.IsControl(c) && (!multiline || c is not ('\r' or '\n' or '\t'))) &&
        !text.Contains("://", StringComparison.Ordinal) && !text.Contains('\\') && !text.TrimStart().StartsWith('/') &&
        !text.Contains("data:", StringComparison.OrdinalIgnoreCase) && !text.Contains("blob:", StringComparison.OrdinalIgnoreCase) &&
        !text.Contains("file:", StringComparison.OrdinalIgnoreCase);
    internal static bool Safe(StandaloneProviderAdminValues v) => !string.IsNullOrWhiteSpace(v.Title) && Safe(v.Title,200) &&
        Safe(v.OriginalTitle,200) && Safe(v.Overview,4000,true) && v.Year is null or >= 1800 and <= 2100;
}
