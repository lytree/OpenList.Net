using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenList.Plugin.Hosting;

/// <summary>Detached evidence preflight only. No host filesystem, extraction,
/// plugin load, dispatch or restoration. The external digest and known-history
/// anchor must come from outside the candidate; neither proves history completeness
/// or the existence of a consistent, frozen host snapshot.</summary>
public static class PluginOfflineBackupPreflight
{
    public const int Version = 1;
    public const int MaxArchiveBytes = 64 * 1024 * 1024;
    public const int MaxManifestBytes = 2 * 1024 * 1024;
    public const int MaxEntryBytes = 32 * 1024 * 1024;
    public const int MaxSecretEnvelopeBytes = 16 * 1024 * 1024;
    public const int MaxEntries = 4096;
    public const long MaxExpandedBytes = 128L * 1024 * 1024;
    private const string ManifestName = "manifest.json";
    private const string Format = "detached-evidence-only";
    private const string WindowsMode = "dpapi-current-user";
    private const string UnixMode = "aes-gcm-owner-key";
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    public sealed record Entry(string Path, string Category, string Owner, long Length, string Sha256, string? SecretMode = null);
    public sealed record HistoryClaim(string Kind, string Id, string Path, string Sha256);
    public sealed record Manifest(int SchemaVersion, string Mode, string SourceId, long Sequence,
        IReadOnlyList<Entry> Entries, IReadOnlyList<HistoryClaim> History);
    /// <summary>Separately trusted target evidence, not read or supplied from the ZIP.</summary>
    public sealed record PriorAnchor(string SourceId, long Sequence, IReadOnlyList<HistoryClaim> KnownHistory);
    public sealed record Result(bool EvidenceAccepted, string Code, int VerifiedEntries = 0, long VerifiedBytes = 0,
        int PreservedHistory = 0, int LockedWindowsSecrets = 0, int LockedUnixSecrets = 0)
    {
        public bool IsRecoverable => false;
        public bool IsConsistentSnapshot => false;
        public bool CanImport => false;
        public bool CanExecute => false;
        public bool CanReplay => false;
        public bool SecretsPortable => false;
    }

    /// <summary>Inspect an explicit, bounded, detached byte sequence. A private
    /// copy ensures hashing and parsing use identical bytes. Never return paths,
    /// names, receipts, archive bytes or credentials.</summary>
    public static Result Validate(ReadOnlyMemory<byte> detachedZip, string expectedSha256,
        PriorAnchor prior, CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            Require(detachedZip.Length is > 0 and <= MaxArchiveBytes, "archive_limit");
            Require(Hex(expectedSha256), "seal_invalid");
            Require(prior is not null && HostId(prior.SourceId) && prior.Sequence >= 0 &&
                prior.KnownHistory is not null && prior.KnownHistory.Count <= MaxEntries, "anchor_invalid");
            var priorHistory = prior.KnownHistory.ToArray();
            var bytes = detachedZip.ToArray();
            Require(Sha(bytes) == expectedSha256, "seal_mismatch");
            CheckCentralDirectory(bytes);
            using var stream = new MemoryStream(bytes, writable: false);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            Require(archive.Entries.Count is > 1 and <= MaxEntries + 1, "archive_limit");
            var zipEntries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                Require(SafePath(item.FullName) && RegularFile(item), "archive_path");
                Require(zipEntries.TryAdd(item.FullName, item), "duplicate_path");
                Require(item.Length is >= 0 and <= MaxEntryBytes, "entry_limit");
            }
            // File and directory prefixes must not alias on insensitive targets.
            var prefixes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in zipEntries.Values)
                for (var slash = item.FullName.IndexOf('/'); slash >= 0; slash = item.FullName.IndexOf('/', slash + 1))
                {
                    var prefix = item.FullName[..slash];
                    Require(!zipEntries.ContainsKey(prefix), "path_collision");
                    if (prefixes.TryGetValue(prefix, out var existing))
                        Require(existing == prefix, "path_collision");
                    else prefixes.Add(prefix, prefix);
                }

            Require(zipEntries.TryGetValue(ManifestName, out var manifestEntry) &&
                manifestEntry.FullName == ManifestName && manifestEntry.Length <= MaxManifestBytes, "manifest_missing");
            var manifest = ReadManifest(ReadBounded(manifestEntry!, MaxManifestBytes, ct));
            Require(manifest.SchemaVersion == Version && manifest.Mode == Format, "version_or_mode");
            Require(HostId(manifest.SourceId) && manifest.SourceId == prior.SourceId &&
                manifest.Sequence > prior.Sequence, "history_rollback");
            Require(manifest.Entries is not null && manifest.History is not null &&
                manifest.Entries.Count is > 0 and <= MaxEntries && manifest.History.Count <= MaxEntries &&
                manifest.Entries.Count + 1 == zipEntries.Count, "manifest_count");

            var listed = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            long total = manifestEntry!.Length;
            // Check the full declared uncompressed budget *before* reading payloads.
            foreach (var entry in manifest.Entries)
            {
                ct.ThrowIfCancellationRequested();
                Require(entry is not null && SafePath(entry.Path) && Hex(entry.Sha256) &&
                    entry.Length is >= 0 and <= MaxEntryBytes, "entry_invalid");
                Require(listed.TryAdd(entry.Path, entry), "duplicate_path");
                Require(Ownership(entry), "category_or_owner");
                Require(zipEntries.TryGetValue(entry.Path, out var actual) && actual.FullName == entry.Path &&
                    actual.Length == entry.Length, "entry_missing_or_length");
                total = checked(total + entry.Length);
                Require(total <= MaxExpandedBytes, "expanded_limit");
            }
            Require(listed.TryGetValue("payload/plugins-state.json", out var state) &&
                state.Path == "payload/plugins-state.json", "state_missing");

            int windows = 0, unix = 0;
            foreach (var entry in listed.Values)
            {
                ct.ThrowIfCancellationRequested();
                var actual = zipEntries[entry.Path];
                if (entry.Category is "settings" or "download-source")
                {
                    Require(entry.SecretMode is WindowsMode or UnixMode && entry.Length <= MaxSecretEnvelopeBytes,
                        "secret_not_protected");
                    var ciphertext = ReadBounded(actual, MaxSecretEnvelopeBytes, ct);
                    Require(Sha(ciphertext) == entry.Sha256, "entry_integrity");
                    Require(ProtectedEnvelope(ciphertext, entry.SecretMode), "secret_not_protected");
                    if (entry.SecretMode == WindowsMode) windows++; else unix++;
                }
                else
                {
                    Require(entry.SecretMode is null, "secret_mode");
                    Require(HashEntry(actual, entry.Length, ct) == entry.Sha256, "entry_integrity");
                }
            }

            var current = new Dictionary<string, HistoryClaim>(StringComparer.Ordinal);
            foreach (var claim in manifest.History)
            {
                Require(ClaimValid(claim) && current.TryAdd(claim.Id, claim), "history_invalid");
                Require(listed.TryGetValue(claim.Path, out var entry) &&
                    entry.Path == claim.Path && entry.Category == "history" &&
                    entry.Sha256 == claim.Sha256 && entry.Owner == claim.Id, "history_evidence_missing");
            }
            Require(listed.Values.Count(x => x.Category == "history") == current.Count, "history_unbound");
            var priorIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var known in priorHistory)
            {
                Require(ClaimValid(known) && priorIds.Add(known.Id), "anchor_invalid");
                // An unknown, tombstone or terminal record can never be removed,
                // reclassified or changed. A reconciliation must be a distinct claim.
                Require(current.TryGetValue(known.Id, out var retained) && retained == known, "history_rollback");
            }

            return new Result(true, "detached_evidence_checked", listed.Count, total, priorIds.Count, windows, unix);
        }
        catch (Rejected ex) { return new(false, ex.Code); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or
            ArgumentException or InvalidOperationException or NotSupportedException or OverflowException)
        { return new(false, "invalid_detached_archive"); }
    }

    // Validate the conventional, single-disk central directory before constructing
    // ZipArchive. This bounded v1 evidence format deliberately rejects ZIP64,
    // comments, multi-disk/encrypted records, and overlapping local records.
    private static void CheckCentralDirectory(ReadOnlySpan<byte> bytes)
    {
        Require(bytes.Length >= 22, "archive_directory");
        int end = bytes.Length - 22;
        static ushort U16(ReadOnlySpan<byte> b, int p) => BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(p, 2));
        static uint U32(ReadOnlySpan<byte> b, int p) => BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(p, 4));
        Require(U32(bytes, end) == 0x06054b50 && U16(bytes, end + 4) == 0 && U16(bytes, end + 6) == 0 &&
            U16(bytes, end + 20) == 0, "archive_directory");
        var count = U16(bytes, end + 10);
        Require(count == U16(bytes, end + 8) && count is > 1 and <= MaxEntries + 1, "archive_limit");
        long size = U32(bytes, end + 12), offset = U32(bytes, end + 16);
        Require(offset + size == end, "archive_directory");
        var cursor = (int)offset;
        var localRanges = new List<(long Start, long End)>(count);
        for (int i = 0; i < count; i++)
        {
            Require(cursor <= end - 46 && U32(bytes, cursor) == 0x02014b50, "archive_directory");
            int nameLength = U16(bytes, cursor + 28), extraLength = U16(bytes, cursor + 30), commentLength = U16(bytes, cursor + 32);
            long compressed = U32(bytes, cursor + 20), expanded = U32(bytes, cursor + 24), local = U32(bytes, cursor + 42);
            ushort flags = U16(bytes, cursor + 8);
            Require(nameLength > 0 && cursor + 46L + nameLength + extraLength + commentLength <= end &&
                extraLength == 0 && commentLength == 0 && U16(bytes, cursor + 34) == 0 && (flags & 9) == 0 &&
                compressed <= MaxArchiveBytes && expanded <= MaxEntryBytes &&
                local <= offset - 30, "archive_directory");
            int pos = (int)local;
            Require(U32(bytes, pos) == 0x04034b50 && U16(bytes, pos + 6) == flags && U16(bytes, pos + 8) == U16(bytes, cursor + 10) &&
                U32(bytes, pos + 14) == U32(bytes, cursor + 16) &&
                U32(bytes, pos + 18) == compressed && U32(bytes, pos + 22) == expanded,
                "archive_directory");
            int localName = U16(bytes, pos + 26), localExtra = U16(bytes, pos + 28);
            long dataStart = local + 30 + localName + localExtra;
            Require(localExtra == 0 && localName == nameLength && dataStart + compressed <= offset &&
                bytes.Slice(pos + 30, localName).SequenceEqual(bytes.Slice(cursor + 46, nameLength)), "archive_directory");
            localRanges.Add((local, dataStart + compressed));
            cursor += 46 + nameLength + extraLength + commentLength;
        }
        Require(cursor == end, "archive_directory");
        long previousEnd = 0;
        foreach (var range in localRanges.OrderBy(x => x.Start))
        {
            Require(range.Start >= previousEnd, "archive_directory");
            previousEnd = range.End;
        }
    }

    private static Manifest ReadManifest(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        RejectDuplicateJson(doc.RootElement);
        Require(doc.RootElement.ValueKind == JsonValueKind.Object &&
            new[] { "schemaVersion", "mode", "sourceId", "sequence", "entries", "history" }
                .All(name => doc.RootElement.TryGetProperty(name, out _)), "manifest_fields");
        return JsonSerializer.Deserialize<Manifest>(bytes, Json) ?? throw new Rejected("manifest_invalid");
    }

    private static void RejectDuplicateJson(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                Require(seen.Add(property.Name), "duplicate_json");
                RejectDuplicateJson(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var value in element.EnumerateArray()) RejectDuplicateJson(value);
    }

    private static bool ProtectedEnvelope(byte[] bytes, string mode)
    {
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        RejectDuplicateJson(doc.RootElement);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
        var allowed = new HashSet<string>(["schemaVersion", "mode", "payload", "nonce", "tag"], StringComparer.Ordinal);
        if (doc.RootElement.EnumerateObject().Any(p => !allowed.Contains(p.Name))) return false;
        var root = doc.RootElement;
        if (!root.TryGetProperty("schemaVersion", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var n) || n != 2 ||
            !root.TryGetProperty("mode", out var m) || m.ValueKind != JsonValueKind.String || m.GetString() != mode ||
            !root.TryGetProperty("payload", out var p) || !Base64(p, null)) return false;
        bool Nullable(string name) => !root.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null;
        return mode == WindowsMode
            ? Nullable("nonce") && Nullable("tag")
            : root.TryGetProperty("nonce", out var nonce) && Base64(nonce, 12) &&
              root.TryGetProperty("tag", out var tag) && Base64(tag, 16);
    }

    private static bool Base64(JsonElement property, int? exactLength)
    {
        if (property.ValueKind != JsonValueKind.String) return false;
        try
        {
            var raw = property.GetBytesFromBase64();
            var length = raw.Length;
            CryptographicOperations.ZeroMemory(raw);
            return exactLength is null ? length > 0 : length == exactLength.Value;
        }
        catch (FormatException) { return false; }
    }

    private static bool Ownership(Entry entry)
    {
        var parts = entry.Path.Split('/');
        if (parts.Length < 2 || string.IsNullOrEmpty(entry.Owner)) return false;
        if (parts[0] == "evidence")
            return parts.Length == 3 && HistoryKind(parts[1]) && Hex(Stem(parts[2], ".json")) &&
                entry.Category == "history" && entry.Owner == Stem(parts[2], ".json");
        if (parts[0] != "payload") return false;
        bool ExactHost(string name, string kind) => parts.Length == 2 && parts[1] == name &&
            entry.Category == kind && entry.Owner == "host";
        if (ExactHost("plugins-state.json", "lifecycle-state") || ExactHost("receipts.json", "legacy-receipts") ||
            ExactHost("pending-deletions.txt", "legacy-deletion")) return true;
        if (parts.Length == 2 && parts[1].StartsWith("pending-deletions.legacy.", StringComparison.Ordinal) &&
            HexId(Stem(parts[1]["pending-deletions.legacy.".Length..], ".txt")))
            return entry.Category == "legacy-deletion" && entry.Owner == "host";
        if (parts.Length >= 5 && parts[1] == "packages")
            return entry.Category == "package" && PluginManifestValidator.IsValidPluginId(parts[2]) &&
                PluginSemVer.TryParse(parts[3], out _) && entry.Owner == parts[2] + "@" + parts[3] &&
                !parts.Skip(4).Any(x => x.StartsWith(".staging-", StringComparison.OrdinalIgnoreCase));
        if (parts.Length == 4 && parts[1] == "settings")
            return entry.Category == "settings" && PluginManifestValidator.IsValidPluginId(parts[2]) &&
                Token(Stem(parts[3], ".json")) && entry.Owner == parts[2] + "/" + Stem(parts[3], ".json");
        if (parts.Length == 4 && parts[1] == "workflow-journal" && parts[2] is "operations" or "events")
            return HexId(Stem(parts[3], ".json")) && entry.Owner == Stem(parts[3], ".json") &&
                entry.Category == (parts[2] == "operations" ? "workflow-operation" : "workflow-event");
        if (parts.Length == 3 && parts[1] == "download-candidates")
            return entry.Category switch
            {
                "download-source" => HexId(Stem(parts[2], ".source.json")) && entry.Owner == Stem(parts[2], ".source.json"),
                "download-candidate" => HexId(Stem(parts[2], ".candidate.json")) && entry.Owner == Stem(parts[2], ".candidate.json"),
                _ => false
            };
        return parts.Length == 5 && parts[1] == "download-candidates" && parts[2] == "staging" &&
            entry.Category == "staged-payload" && HexId(parts[3]) && HexId(Stem(parts[4], ".bin")) &&
            entry.Owner == parts[3];
    }

    private static bool ClaimValid([NotNullWhen(true)] HistoryClaim? row) => row is not null && HistoryKind(row.Kind) &&
        Hex(row.Id) && Hex(row.Sha256) && row.Path == "evidence/" + row.Kind + "/" + row.Id + ".json";
    private static bool HistoryKind(string? kind) => kind is "tombstone" or "unknown" or "terminal";
    private static string? Stem(string value, string suffix) =>
        value.EndsWith(suffix, StringComparison.Ordinal) ? value[..^suffix.Length] : null;
    private static bool HostId(string? id) => Guid.TryParseExact(id, "N", out var parsed) && parsed.ToString("N") == id;
    private static bool Hex(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool HexId(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static bool Token(string? value) => value is { Length: > 0 and <= 64 } && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool SafePath([NotNullWhen(true)] string? value) => value is { Length: > 0 and <= 512 } &&
        !value.Contains('\\') && PluginPackageInspector.TryNormalizeEntryName(value, false, out var normal) &&
        normal == value && value.Split('/').All(x => x is { Length: > 0 and <= 120 } &&
            x.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '+') &&
            !x.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) &&
            !x.EndsWith(".key", StringComparison.OrdinalIgnoreCase) &&
            !x.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) &&
            !x.Contains(".tmp-", StringComparison.OrdinalIgnoreCase) &&
            !x.Equals(".settings-keys", StringComparison.OrdinalIgnoreCase));

    private static bool RegularFile(ZipArchiveEntry entry)
    {
        var raw = unchecked((uint)entry.ExternalAttributes);
        var unixType = (raw >> 16) & 0xF000;
        return unixType is 0 or 0x8000 && (raw & 0x450) == 0;
    }

    private static byte[] ReadBounded(ZipArchiveEntry entry, int max, CancellationToken ct)
    {
        Require(entry.Length is >= 0 && entry.Length <= max, "entry_limit");
        using var input = entry.Open();
        using var output = new MemoryStream((int)entry.Length);
        var buffer = new byte[32 * 1024];
        long read = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int count = input.Read(buffer);
            if (count == 0) break;
            read += count;
            Require(read <= entry.Length && read <= max, "expanded_limit");
            output.Write(buffer, 0, count);
        }
        Require(read == entry.Length, "entry_missing_or_length");
        return output.ToArray();
    }

    private static string HashEntry(ZipArchiveEntry entry, long length, CancellationToken ct)
    {
        using var input = entry.Open();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[32 * 1024];
        long read = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int count = input.Read(buffer);
            if (count == 0) break;
            read += count;
            Require(read <= length, "expanded_limit");
            hash.AppendData(buffer, 0, count);
        }
        Require(read == length, "entry_missing_or_length");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static string Sha(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void Require([DoesNotReturnIf(false)] bool condition, string code)
    {
        if (!condition) throw new Rejected(code);
    }
    private sealed class Rejected(string code) : Exception
    {
        public string Code { get; } = code;
    }
}
