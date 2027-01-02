using System.Globalization;
using System.Text.Json;

namespace OpenList.Media.Endpoints;

// S2a-0 isolated contract only. No HTTP map, actual authority or writer.
// A command is a selector, never a candidate, durable proof or permission.
internal sealed record StandaloneProviderAdminConfirmRuntime(bool IsolatedEnabled = false, long AdminUserId = 0);
internal sealed record StandaloneProviderAdminConfirmCommand(StandaloneProviderAdminScope Scope, string Source,
    Guid OperationId, Guid RequestId, IReadOnlyList<string> SelectedFields);
internal static class StandaloneProviderAdminConfirmContracts
{
    private const int Limit = 1024;
    internal static readonly IReadOnlyList<string> Fields = Array.AsReadOnly(new[] { "original_title", "year", "overview" });
    internal static bool Scope(StandaloneProviderAdminScope? scope) => scope != null &&
        StandaloneProviderAdminInteractionContracts.Positive(scope.LibraryId) &&
        StandaloneProviderAdminInteractionContracts.Positive(scope.ItemId) &&
        StandaloneProviderAdminInteractionContracts.Positive(scope.ItemRevision) &&
        StandaloneProviderAdminInteractionContracts.Positive(scope.PolicyRevision);
    internal static bool OrderedFields(IReadOnlyList<string>? fields) => fields is { Count: >= 1 and <= 3 } &&
        fields.SequenceEqual(Fields.Where(fields.Contains), StringComparer.Ordinal);
    internal static bool Valid(StandaloneProviderAdminConfirmCommand? value) => value != null && Scope(value.Scope) &&
        StandaloneProviderAdminInteractionContracts.Source(value.Source) && value.OperationId != Guid.Empty &&
        value.RequestId != Guid.Empty && value.OperationId != value.RequestId && OrderedFields(value.SelectedFields);
    internal static bool Same(StandaloneProviderAdminConfirmCommand a, StandaloneProviderAdminConfirmCommand b) =>
        a.Scope == b.Scope && a.Source == b.Source && a.OperationId == b.OperationId && a.RequestId == b.RequestId &&
        a.SelectedFields.SequenceEqual(b.SelectedFields, StringComparer.Ordinal);
    private static bool Number(string? raw, out long number)
    {
        number = 0;
        return raw != null && long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
            raw == number.ToString(CultureInfo.InvariantCulture) && StandaloneProviderAdminInteractionContracts.Positive(number);
    }
    private static bool Number(JsonElement element, out long value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Number && Number(element.GetRawText(), out value);
    }
    private static bool Id(string? raw, out Guid id)
    {
        id = Guid.Empty;
        return raw != null && Guid.TryParseExact(raw,"D",out id) && id != Guid.Empty && raw == id.ToString("D");
    }
    private static bool Id(JsonElement element, out Guid id)
    {
        id = Guid.Empty; return element.ValueKind == JsonValueKind.String && Id(element.GetString(),out id);
    }
    private static string[]? Selection(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() is < 1 or > 3) return null;
        var fields = new List<string>();
        foreach (var value in e.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not {} field) return null;
            fields.Add(field);
        }
        return OrderedFields(fields) ? fields.ToArray() : null;
    }
    private static StandaloneProviderAdminConfirmCommand? Create(long library, long item, long revision, long policy,
        string? source, Guid operation, Guid request, string[]? selected)
    {
        if (source == null || selected == null) return null;
        var command = new StandaloneProviderAdminConfirmCommand(new(library,item,revision,policy), source, operation,request,
            Array.AsReadOnly(selected));
        return Valid(command) ? command : null;
    }
    internal static async Task<StandaloneProviderAdminConfirmCommand?> ConfirmBodyAsync(HttpContext http, long library, long item)
    {
        if (!HttpMethods.IsPost(http.Request.Method) || http.Request.QueryString.HasValue ||
            http.Request.ContentLength is not long length || length is <= 0 or > Limit ||
            http.Request.Headers.ContainsKey("Content-Encoding") || http.Request.Headers.ContainsKey("Transfer-Encoding") ||
            !Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(http.Request.ContentType,out var media) ||
            !string.Equals(media.MediaType.Value,"application/json",StringComparison.OrdinalIgnoreCase)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var buffer = new byte[Limit+1]; var count = 0;
        try
        {
            while (count < buffer.Length)
            {
                var n = await http.Request.Body.ReadAsync(buffer.AsMemory(count),timeout.Token);
                if (n == 0) break; count += n;
            }
            if (count != length || count > Limit) return null;
            using var doc = JsonDocument.Parse(buffer.AsMemory(0,count),new JsonDocumentOptions { MaxDepth = 3 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            long revision = 0,policy = 0; string? source = null; Guid operation = Guid.Empty,request = Guid.Empty; string[]? selected = null;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (!keys.Add(p.Name)) return null;
                switch (p.Name)
                {
                    case "expectedItemRevision" when Number(p.Value,out revision): break;
                    case "expectedPolicyRevision" when Number(p.Value,out policy): break;
                    case "source" when p.Value.ValueKind == JsonValueKind.String: source = p.Value.GetString(); break;
                    case "operationId" when Id(p.Value,out operation): break;
                    case "requestId" when Id(p.Value,out request): break;
                    case "selectedFields": selected = Selection(p.Value); break;
                    default: return null;
                }
            }
            return keys.Count == 6 ? Create(library,item,revision,policy,source,operation,request,selected) : null;
        }
        catch (Exception ex) when (ex is JsonException or OperationCanceledException or IOException or InvalidOperationException)
        { return null; }
    }

    // A separate GET query grammar. No body, no result input and no replay.
    // List encoding is a single selectedFields=original_title,year value.
    internal static StandaloneProviderAdminConfirmCommand? ReadbackQuery(HttpContext http,long library,long item)
    {
        if (!HttpMethods.IsGet(http.Request.Method) || http.Request.ContentLength is > 0 ||
            http.Request.Headers.ContainsKey("Transfer-Encoding") || http.Request.Headers.ContainsKey("Content-Encoding") ||
            http.Request.QueryString.Value is not { Length: > 0 and <= Limit }) return null;
        var q = http.Request.Query;
        if (q.Count != 6 || q.Any(v=>v.Value.Count != 1) ||
            q.Keys.Any(k=>k is not ("itemRevision" or "policyRevision" or "source" or "operationId" or "requestId" or "selectedFields")) ||
            !Number(q["itemRevision"],out var revision) || !Number(q["policyRevision"],out var policy) ||
            !Id(q["operationId"],out var operation) || !Id(q["requestId"],out var request)) return null;
        return Create(library,item,revision,policy,q["source"],operation,request,
            q["selectedFields"].ToString().Split(',',StringSplitOptions.None));
    }
}
