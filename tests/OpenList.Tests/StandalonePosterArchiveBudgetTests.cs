using System.Text;
using System.Text.Json;
using OpenList.Infrastructure.Backup;
using OpenList.Media.Domain;

namespace OpenList.Tests;

public sealed class StandalonePosterArchiveBudgetTests
{
    private static Task Scan(StandalonePosterArchiveBudget guard, string json)
        => guard.ScanAsync(new MemoryStream(Encoding.UTF8.GetBytes(json), writable: false), default);

    [Test]
    public async Task Bounded_incremental_tokens_allow_split_canonical_base64_and_reject_bad_structure()
    {
        var guard = new StandalonePosterArchiveBudget(true);
        var bytes = new byte[100_001];
        bytes[0] = 255; bytes[^1] = 17;
        string encoded = Convert.ToBase64String(bytes);
        await Scan(guard, "[{\"LibraryId\":1,\"ByteLength\":100001,\"Bytes\":\"" + encoded + "\"}]");
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(encoded));
        var decoded = guard.DecodeBytes(json.RootElement);
        await Assert.That(decoded.AsSpan().SequenceEqual(bytes)).IsTrue();
        guard.AcceptDecodedRow(new() { ["LibraryId"] = 1L, ["ByteLength"] = bytes.Length, ["Bytes"] = decoded });
        await Scan(new StandalonePosterArchiveBudget(false), "[{\"ActorId\":1,\"SourceAlias\":\"tmdb\"}]");
        foreach (string bad in new[]
        {
            "[{\"Bytes\":\"AA==\",\"Bytes\":\"AA==\"}]",
            "[{\"Bytes\":null}]", "[{\"Bytes\":\"\\u0041A==\"}]",
            "[{\"Bytes\":\"AA==\",\"Nested\":{}}]", "[{}]", "[{\"Bytes\":\"AA==\"}]{}"
        })
            await Assert.ThrowsAsync<BackupException>(() => Scan(new StandalonePosterArchiveBudget(true), bad));
        string tooMuchMetadata = "[{\"Value\":\"" + new string('a', StandalonePosterArchiveBudget.MaxMetadataTokenBytes + 1) + "\"}]";
        await Assert.ThrowsAsync<BackupException>(() => Scan(new StandalonePosterArchiveBudget(false), tooMuchMetadata));
    }

    [Test]
    public async Task Encoded_object_boundary_and_actual_length_mismatch_fail_without_aggregate_fixture()
    {
        var guard = new StandalonePosterArchiveBudget(true);
        // This is a size-only byte token, not PNG or historical authority.
        // One over-limit encoded row tests the input ceiling, not large DB
        // quotas or parallel writes (those are explicitly paused).
        string over = "[{\"Bytes\":\"" + new string('A', StandalonePosterArchiveBudget.MaxEncodedBytes + 4) + "\"}]";
        await Assert.ThrowsAsync<BackupException>(() => Scan(guard, over));
        string manySmallTokens = "[{\"Bytes\":\"" + new string('A', StandalonePosterArchiveBudget.MaxEncodedBytes) + "\"" +
            string.Concat(Enumerable.Range(0, 24).Select(i => ",\"M" + i + "\":\"" +
                new string('a', StandalonePosterArchiveBudget.MaxMetadataTokenBytes) + "\"")) + "}]";
        await Assert.ThrowsAsync<BackupException>(() => Scan(new StandalonePosterArchiveBudget(true), manySmallTokens));
        using var tooLarge = JsonDocument.Parse(JsonSerializer.Serialize(new string('A', StandalonePosterArchiveBudget.MaxEncodedBytes)));
        await Assert.ThrowsAsync<BackupException>(() => Task.Run(() => guard.DecodeBytes(tooLarge.RootElement)));
        var bytes = new byte[57];
        await Assert.ThrowsAsync<BackupException>(() => Task.Run(() => guard.AcceptDecodedRow(
            new() { ["LibraryId"] = 1L, ["ByteLength"] = 58, ["Bytes"] = bytes })));
        string nonCanonical = Convert.ToBase64String(new byte[58]);
        // 58 mod 3 == 1, two padding characters; set unused low bits in the final sextet.
        nonCanonical = nonCanonical[..^3] + "B==";
        using var bad = JsonDocument.Parse(JsonSerializer.Serialize(nonCanonical));
        await Assert.ThrowsAsync<BackupException>(() => Task.Run(() => guard.DecodeBytes(bad.RootElement)));
        using var good = JsonDocument.Parse(JsonSerializer.Serialize(Convert.ToBase64String(bytes)));
        await Assert.That(guard.DecodeBytes(good.RootElement).Length).IsEqualTo(57);
        await Assert.That(StandalonePosterArchiveBudget.MaxEncodedBytes).IsEqualTo(
            ((StandalonePosterEvidenceRules.MaxObjectBytes + 2) / 3) * 4);
    }
}