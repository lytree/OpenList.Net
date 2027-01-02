using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Backup;

// B1.2d0 only. Format/size guard for the two new flat evidence tables. It
// does not validate historical authority or allow any object to be read.
internal sealed class StandalonePosterArchiveBudget(bool objects)
{
    internal const int MaxEvents = 10_000;
    internal const int MaxObjects = MaxEvents / 2;
    internal const int MaxObjectRowBytes = 3 * 1024 * 1024;
    internal const int MaxMetadataTokenBytes = 16 * 1024;
    internal const int MaxEncodedBytes = ((StandalonePosterEvidenceRules.MaxObjectBytes + 2) / 3) * 4;
    internal long MaxTableBytes => objects ? 128L * 1024 * 1024 : 64L * 1024 * 1024;
    internal int MaxRows => objects ? MaxObjects : MaxEvents;
    private int MaxRow => objects ? MaxObjectRowBytes : MaxMetadataTokenBytes;
    private readonly Dictionary<long, long> _libraries = new();
    private long _total;
    private int _decodedRows;

    private static BackupException Refused() => new("Standalone poster archive exceeds its bounded format or byte budget.", 409);

    // Exact EF CLR mapping, independent of arbitrary table-name prefixes.
    // The manifest never selects this security classification.
    internal static StandalonePosterArchiveBudget? ForTable(BackupTable schema) =>
        schema.EntityClrType == typeof(StandalonePosterEvent) ? new(false) :
        schema.EntityClrType == typeof(StandalonePosterObject) ? new(true) : null;
    // Never feed arbitrarily large tokens or rows to JsonElement or GetString.
    // The spool is already bounded in bytes; scan with one fixed reusable
    // buffer, retaining only an incomplete token. Utf8JsonReader validates
    // JSON syntax and depth; this first pass adds raw row/token constraints.
    internal async Task ScanAsync(Stream source, CancellationToken ct)
    {
        var scan = new ScanState(objects, MaxRow, MaxRows);
        byte[] buffer = new byte[(objects ? MaxEncodedBytes : MaxMetadataTokenBytes) + 16];
        int buffered = 0;
        long prefix = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (buffered == buffer.Length) throw Refused();
            int n = await source.ReadAsync(buffer.AsMemory(buffered, Math.Min(64 * 1024, buffer.Length - buffered)), ct);
            buffered += n;
            if (prefix + buffered > MaxTableBytes) throw Refused();
            int consumed = scan.Consume(buffer.AsSpan(0, buffered), prefix, n == 0);
            if (consumed < 0 || consumed > buffered) throw Refused();
            prefix += consumed;
            buffered -= consumed;
            if (n == 0)
            {
                if (buffered != 0 || !scan.Complete) throw Refused();
                break;
            }
            if (buffered != 0) buffer.AsSpan(consumed, buffered).CopyTo(buffer);
            // A still-incomplete token must fit its absolute cap; no grow.
            if (buffered > scan.NextTokenLimit + 2 || scan.RowStart >= 0 && prefix + buffered - scan.RowStart > MaxRow)
                throw Refused();
        }
    }

    private sealed class ScanState(bool objects, int maxRow, int maxRows)
    {
        private JsonReaderState _state = new(new JsonReaderOptions { MaxDepth = 3 });
        private bool _array, _end;
        private int _rows;
        private bool _bytesProperty;
        private readonly HashSet<string> _properties = new(StringComparer.Ordinal);
        internal long RowStart { get; private set; } = -1;
        internal bool Complete => _array && _end && RowStart < 0;
        internal int NextTokenLimit => _bytesProperty ? MaxEncodedBytes : MaxMetadataTokenBytes;

        internal int Consume(ReadOnlySpan<byte> input, long prefix, bool final)
        {
            var reader = new Utf8JsonReader(input, final, _state);
            try
            {
                while (reader.Read())
                {
                    if (_end) throw Refused();
                    long start = prefix + reader.TokenStartIndex;
                    long end = prefix + reader.BytesConsumed;
                    if (RowStart >= 0 && end - RowStart > maxRow) throw Refused();
                    switch (reader.TokenType)
                    {
                        case JsonTokenType.StartArray when !_array && reader.CurrentDepth == 0:
                            _array = true; break;
                        case JsonTokenType.EndArray when _array && RowStart < 0 && reader.CurrentDepth == 0:
                            _end = true; break;
                        case JsonTokenType.StartObject when _array && reader.CurrentDepth == 1 && RowStart < 0:
                            if (++_rows > maxRows) throw Refused();
                            RowStart = start; _properties.Clear(); _bytesProperty = false; break;
                        case JsonTokenType.EndObject when RowStart >= 0 && reader.CurrentDepth == 1:
                            if (objects && !_properties.Contains("Bytes")) throw Refused();
                            RowStart = -1; _bytesProperty = false; break;
                        case JsonTokenType.PropertyName when RowStart >= 0 && reader.CurrentDepth == 2:
                            if (reader.ValueSpan.Length > 128 || reader.ValueIsEscaped ||
                                !_properties.Add(reader.GetString() ?? throw Refused()) || _properties.Count > 40) throw Refused();
                            _bytesProperty = objects && reader.ValueTextEquals("Bytes"u8); break;
                        case JsonTokenType.String when RowStart >= 0 && reader.CurrentDepth == 2:
                            if (reader.ValueSpan.Length > NextTokenLimit || _bytesProperty && reader.ValueIsEscaped) throw Refused();
                            _bytesProperty = false; break;
                        case JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False or JsonTokenType.Null
                            when RowStart >= 0 && reader.CurrentDepth == 2:
                            if (_bytesProperty || reader.ValueSpan.Length > MaxMetadataTokenBytes) throw Refused();
                            break;
                        default: throw Refused(); // new tables contain only flat scalar fields
                    }
                }
                _state = reader.CurrentState;
                return checked((int)reader.BytesConsumed);
            }
            catch (JsonException) { throw Refused(); }
        }
    }

    internal byte[] DecodeBytes(JsonElement value, long? library = null, int? declared = null)
    {
        if (!objects || value.ValueKind != JsonValueKind.String) throw Refused();
        var encoded = value.GetString() ?? throw Refused();
        if (encoded.Length is < 4 or > MaxEncodedBytes || encoded.Length % 4 != 0) throw Refused();
        int padding = encoded.EndsWith("==", StringComparison.Ordinal) ? 2 : encoded.EndsWith('=') ? 1 : 0;
        int actualLength = checked(encoded.Length / 4 * 3 - padding);
        if (actualLength is < 57 or > StandalonePosterEvidenceRules.MaxObjectBytes) throw Refused();
        // The exact canonical b64 length can be checked against the declared
        // row and remaining aggregate allowance before allocating output.
        // The decoded actual bytes are checked and accounted independently.
        if (library.HasValue || declared.HasValue)
        {
            if (library is not > 0 || declared != actualLength) throw Refused();
            CheckAddition(library.Value, actualLength);
        }
        var bytes = new byte[actualLength];
        if (!Convert.TryFromBase64String(encoded, bytes, out int written) || written != bytes.Length ||
            !string.Equals(Convert.ToBase64String(bytes), encoded, StringComparison.Ordinal)) throw Refused();
        return bytes;
    }

    internal void AcceptDecodedRow(Dictionary<string, object?> row)
    {
        if (++_decodedRows > MaxRows) throw Refused();
        if (!objects) return;
        if (row.GetValueOrDefault("LibraryId") is not long library || library <= 0 ||
            row.GetValueOrDefault("ByteLength") is not int declared ||
            row.GetValueOrDefault("Bytes") is not byte[] bytes || bytes.Length != declared ||
            bytes.Length is < 57 or > StandalonePosterEvidenceRules.MaxObjectBytes) throw Refused();
        CheckAddition(library, bytes.Length);
        _total += bytes.Length;
        _libraries[library] = _libraries.GetValueOrDefault(library) + bytes.Length;
    }

    private void CheckAddition(long library, int length)
    {
        var local = _libraries.GetValueOrDefault(library);
        if (_total > StandalonePosterEvidenceRules.MaxGlobalBytes - length ||
            local > StandalonePosterEvidenceRules.MaxLibraryBytes - length) throw Refused();

    }

    // Relational lengths, not caller-reported sizes. Do not materialize a
    // BLOB in the pre-safety-export/current/transaction post-import checks.
    internal static async Task VerifyDatabaseBudgetAsync(OpenListDbContext db, CancellationToken ct)
    {
        var rows = db.Set<StandalonePosterObject>().AsNoTracking();
        if (await db.Set<StandalonePosterEvent>().CountAsync(ct) > MaxEvents || await rows.CountAsync(ct) > MaxObjects ||
            await rows.AnyAsync(o => o.LibraryId <= 0 || o.ByteLength < 57 ||
                o.ByteLength > StandalonePosterEvidenceRules.MaxObjectBytes || o.Bytes.Length != o.ByteLength, ct))
            throw Refused();
        var global = await rows.SumAsync(o => (long?)o.Bytes.Length, ct) ?? 0;
        if (global < 0 || global > StandalonePosterEvidenceRules.MaxGlobalBytes) throw Refused();
        var byLibrary = await rows.GroupBy(o => o.LibraryId)
            .Select(g => new { Library = g.Key, Bytes = g.Sum(o => (long)o.Bytes.Length) }).ToListAsync(ct);
        if (byLibrary.Any(g => g.Bytes < 0 || g.Bytes > StandalonePosterEvidenceRules.MaxLibraryBytes) ||
            byLibrary.Sum(g => g.Bytes) != global) throw Refused();
    }
}