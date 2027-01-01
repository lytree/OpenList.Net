using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenList.Plugin.Hosting;
using B = OpenList.Plugin.Hosting.PluginOfflineBackupPreflight;

namespace OpenList.Tests;

public sealed class PluginOfflineBackupPreflightTests
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private const string Source = "0123456789abcdef0123456789abcdef";
    private static string Id(char c) => new(c,64);
    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);
    private sealed record Blob(B.Entry Entry, byte[] Bytes, int? Attributes = null);

    private static Blob Make(string path, string category, string owner, string content, string? mode = null)
    {
        var bytes = Utf8(content);
        return new(new B.Entry(path, category, owner, bytes.Length, Sha(bytes), mode), bytes);
    }
    private static Blob History(string kind, char key, string content) =>
        Make("evidence/" + kind + "/" + Id(key) + ".json", "history", Id(key), content);
    private static B.HistoryClaim Claim(Blob blob) =>
        new(blob.Entry.Path.Split('/')[1], blob.Entry.Owner, blob.Entry.Path, blob.Entry.Sha256);
    private static string Secret(string mode) => JsonSerializer.Serialize(new
    {
        schemaVersion = 2, mode, payload = "AQID",
        nonce = mode == "aes-gcm-owner-key" ? Convert.ToBase64String(new byte[12]) : null,
        tag = mode == "aes-gcm-owner-key" ? Convert.ToBase64String(new byte[16]) : null
    });

    private static Blob[] Valid() =>
    [
        Make("payload/plugins-state.json", "lifecycle-state", "host", "synthetic state"),
        Make("payload/receipts.json", "legacy-receipts", "host", "synthetic receipt"),
        Make("payload/packages/synthetic/1.0.0/plugin.json", "package", "synthetic@1.0.0", "fixture descriptor"),
        Make("payload/packages/synthetic/1.0.0/entry.dll", "package", "synthetic@1.0.0", "not executable"),
        Make("payload/settings/synthetic/default.json", "settings", "synthetic/default", Secret("dpapi-current-user"), "dpapi-current-user"),
        Make("payload/workflow-journal/operations/" + Id('A') + ".json", "workflow-operation", Id('A'), "synthetic unknown"),
        Make("payload/workflow-journal/events/" + Id('B') + ".json", "workflow-event", Id('B'), "synthetic event"),
        Make("payload/download-candidates/" + Id('C') + ".source.json", "download-source", Id('C'), Secret("aes-gcm-owner-key"), "aes-gcm-owner-key"),
        Make("payload/download-candidates/" + Id('C') + ".candidate.json", "download-candidate", Id('C'), "synthetic manifest"),
        Make("payload/download-candidates/staging/" + Id('C') + "/" + Id('D') + ".bin", "staged-payload", Id('C'), "synthetic candidate"),
        History("tombstone", 'e', "retained revocation"),
        History("unknown", 'f', "retained uncertain receipt"),
        History("terminal", '1', "retained completion")
    ];
    private static B.Manifest Manifest(IEnumerable<Blob> blobs, long sequence = 2) =>
        new(B.Version, "detached-evidence-only", Source, sequence, blobs.Select(x=>x.Entry).ToArray(),
            blobs.Where(x=>x.Entry.Category=="history").Select(Claim).ToArray());
    private static B.PriorAnchor Anchor(IEnumerable<Blob> blobs) => new(Source,1,
        blobs.Where(x=>x.Entry.Category=="history").Select(Claim).ToArray());

    private static byte[] Zip(B.Manifest manifest, IEnumerable<Blob> blobs, string? rawManifest = null)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen:true))
        {
            void Write(string path, byte[] bytes, int? attributes = null)
            {
                var entry = archive.CreateEntry(path, CompressionLevel.Fastest);
                if(attributes is not null) entry.ExternalAttributes=attributes.Value;
                using var output=entry.Open();
                output.Write(bytes);
            }
            Write("manifest.json", Utf8(rawManifest ?? JsonSerializer.Serialize(manifest, Json)));
            foreach(var blob in blobs) Write(blob.Entry.Path, blob.Bytes, blob.Attributes);
        }
        return memory.ToArray();
    }
    private static B.Result Check(byte[] bytes, B.PriorAnchor anchor) => B.Validate(bytes, Sha(bytes), anchor);

    [Test]
    public async Task Valid_Detached_Bytes_And_Known_History_Are_Checked_But_Never_Executable()
    {
        var blobs=Valid();var archive=Zip(Manifest(blobs),blobs);var result=Check(archive, Anchor(blobs));
        await Assert.That(result.EvidenceAccepted).IsTrue();
        await Assert.That(result.Code).IsEqualTo("detached_evidence_checked");
        await Assert.That(result.VerifiedEntries).IsEqualTo(blobs.Length);
        await Assert.That(result.PreservedHistory).IsEqualTo(3);
        await Assert.That(result.LockedWindowsSecrets).IsEqualTo(1);
        await Assert.That(result.LockedUnixSecrets).IsEqualTo(1);
        await Assert.That(result.CanExecute||result.CanReplay||result.CanImport||result.IsRecoverable||
            result.IsConsistentSnapshot||result.SecretsPortable).IsFalse();
        var json=JsonSerializer.Serialize(result);
        await Assert.That(json.Contains("synthetic", StringComparison.Ordinal)).IsFalse();
        await Assert.That(json.Contains("retained uncertain", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task Independent_Seal_And_Per_Entry_Digest_Must_Both_Match()
    {
        var blobs=Valid();var raw=Zip(Manifest(blobs),blobs);var prior=Anchor(blobs);
        await Assert.That(B.Validate(raw, Id('0'), prior).Code).IsEqualTo("seal_mismatch");
        var changed=blobs.ToArray();
        changed[0]=changed[0] with { Bytes=Utf8("synthetic statE") };
        await Assert.That(Check(Zip(Manifest(blobs),changed), prior).Code).IsEqualTo("entry_integrity");
        var shortEntry=blobs.ToArray();
        shortEntry[0]=shortEntry[0] with { Bytes=Utf8("x") };
        await Assert.That(Check(Zip(Manifest(blobs),shortEntry), prior).Code).IsEqualTo("entry_missing_or_length");
    }

    [Test]
    public async Task Strict_Version_Category_Owner_And_Complete_State_Required()
    {
        var blobs=Valid();var prior=Anchor(blobs);var manifest=Manifest(blobs);
        await Assert.That(Check(Zip(manifest with { SchemaVersion=99 },blobs),prior).Code).IsEqualTo("version_or_mode");
        await Assert.That(Check(Zip(manifest with { Mode="recoverable" },blobs),prior).Code).IsEqualTo("version_or_mode");
        var changed=blobs.ToArray();changed[2]=changed[2] with { Entry=changed[2].Entry with { Owner="other@1.0.0" } };
        await Assert.That(Check(Zip(Manifest(changed),changed),prior).Code).IsEqualTo("category_or_owner");
        changed=blobs.Skip(1).ToArray();
        await Assert.That(Check(Zip(Manifest(changed),changed),prior).Code).IsEqualTo("state_missing");
        await Assert.That(Check(Zip(manifest,blobs.Skip(1)),prior).Code).IsEqualTo("manifest_count");
    }

    [Test]
    public async Task Old_Foreign_Missing_Or_Altered_History_Is_Refused()
    {
        var blobs=Valid();var prior=Anchor(blobs);
        await Assert.That(Check(Zip(Manifest(blobs, 1),blobs),prior).Code).IsEqualTo("history_rollback");
        await Assert.That(Check(Zip(Manifest(blobs) with { SourceId=Guid.NewGuid().ToString("N") },blobs),prior).Code)
            .IsEqualTo("history_rollback");
        var missing=blobs.Where(x=>x.Entry.Owner!=Id('f')).ToArray();
        await Assert.That(Check(Zip(Manifest(missing),missing),prior).Code).IsEqualTo("history_rollback");
        var changed=missing.Append(History("unknown",'f',"not the same evidence")).ToArray();
        await Assert.That(Check(Zip(Manifest(changed),changed),prior).Code).IsEqualTo("history_rollback");
        var reclassified=missing.Append(History("terminal",'f',"retained uncertain receipt")).ToArray();
        await Assert.That(Check(Zip(Manifest(reclassified),reclassified),prior).Code).IsEqualTo("history_rollback");
        var unbound=Manifest(blobs) with { History=Array.Empty<B.HistoryClaim>() };
        await Assert.That(Check(Zip(unbound,blobs),prior).Code).IsEqualTo("history_unbound");
    }

    [Test]
    public async Task Traversal_Duplicate_Case_Alias_Key_And_Link_Entries_Are_Refused()
    {
        var blobs=Valid();var prior=Anchor(blobs);
        foreach(var path in new[]{"payload/../private","/payload/private","payload\\private",
                     "payload/packages/synthetic/1.0.0/NUL.txt","payload/settings/synthetic/settings-v2.key",
                     ".settings-keys/settings-v2.key"})
        {
            var unsafeBlob=Make(path,"package","synthetic@1.0.0","fixture");
            var extended=blobs.Append(unsafeBlob).ToArray();
            await Assert.That(Check(Zip(Manifest(extended),extended),prior).EvidenceAccepted).IsFalse();
        }
        var aliased=blobs.Append(blobs[0] with { Entry=blobs[0].Entry with { Path="payload/PLUGINS-STATE.JSON" } }).ToArray();
        await Assert.That(Check(Zip(Manifest(aliased),aliased),prior).Code).IsEqualTo("duplicate_path");
        var prefix=blobs.Append(Make("payload/packages/synthetic/1.0.0","package","synthetic@1.0.0","fixture")).ToArray();
        await Assert.That(Check(Zip(Manifest(prefix),prefix),prior).Code).IsEqualTo("path_collision");
        var directoryAlias=blobs.Append(Make("payload/packages/synthetic/1.0.0/Some/one.dll","package","synthetic@1.0.0","fixture"))
            .Append(Make("payload/packages/synthetic/1.0.0/some/two.dll","package","synthetic@1.0.0","fixture")).ToArray();
        await Assert.That(Check(Zip(Manifest(directoryAlias),directoryAlias),prior).Code).IsEqualTo("path_collision");
        var linked=blobs.ToArray();linked[2]=linked[2] with { Attributes=unchecked((int)0xA0000000) };
        await Assert.That(Check(Zip(Manifest(linked),linked),prior).Code).IsEqualTo("archive_path");
        linked[2]=linked[2] with { Attributes=0x400 };
        await Assert.That(Check(Zip(Manifest(linked),linked),prior).Code).IsEqualTo("archive_path");
    }

    [Test]
    public async Task Secret_Envelope_Is_Structurally_Protected_But_Never_Decrypted_Or_Portable()
    {
        var blobs=Valid();var prior=Anchor(blobs);
        foreach(var content in new[]{"{\"revision\":1,\"values\":{\"fixture\":\"x\"}}",
                     "{\"schemaVersion\":2,\"mode\":\"dpapi-current-user\",\"payload\":\"not-base64!\"}",
                     "{\"schemaVersion\":2,\"mode\":\"dpapi-current-user\",\"payload\":\"AQID\",\"key\":\"fixture\"}",
                     Secret("aes-gcm-owner-key")})
        {
            var changed=blobs.ToArray();
            changed[4]=Make(blobs[4].Entry.Path,"settings","synthetic/default",content,"dpapi-current-user");
            await Assert.That(Check(Zip(Manifest(changed),changed),prior).Code).IsEqualTo("secret_not_protected");
        }
        var plaintext=blobs.ToArray();plaintext[4]=plaintext[4] with { Entry=plaintext[4].Entry with { SecretMode=null } };
        await Assert.That(Check(Zip(Manifest(plaintext),plaintext),prior).Code).IsEqualTo("secret_not_protected");
    }

    [Test]
    public async Task Aggregate_Expanded_Budget_Rejects_Declared_Bomb_Without_Allocating_Payloads()
    {
        var blobs=Valid();var prior=Anchor(blobs);
        var bombs=Enumerable.Range(0,5).Select(i=>
        {
            var blob=Make("payload/packages/synthetic/1.0.0/bomb"+i+".dll","package","synthetic@1.0.0","tiny");
            return blob with { Entry=blob.Entry with { Length=B.MaxEntryBytes } };
        }).ToArray();
        var all=blobs.Concat(bombs).ToArray();var zip=Zip(Manifest(all),all);
        int central=checked((int)BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(zip.Length-6,4)));
        int end=zip.Length-22;
        while(central<end)
        {
            int nameLength=BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(central+28,2));
            int extra=BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(central+30,2));
            int comment=BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(central+32,2));
            string name=Encoding.UTF8.GetString(zip,central+46,nameLength);
            if(name.Contains("/bomb",StringComparison.Ordinal))
            {
                int local=checked((int)BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(central+42,4)));
                BinaryPrimitives.WriteUInt32LittleEndian(zip.AsSpan(central+24,4),B.MaxEntryBytes);
                BinaryPrimitives.WriteUInt32LittleEndian(zip.AsSpan(local+22,4),B.MaxEntryBytes);
            }
            central+=46+nameLength+extra+comment;
        }
        await Assert.That(Check(zip,prior).Code).IsEqualTo("expanded_limit");
    }

    [Test]
    public async Task Central_Directory_And_Json_Duplicates_Are_Rejected_Before_Unbounded_Read()
    {
        var blobs=Valid();var prior=Anchor(blobs);var manifest=Manifest(blobs);
        var wrongCount=Zip(manifest,blobs);
        BinaryPrimitives.WriteUInt16LittleEndian(wrongCount.AsSpan(wrongCount.Length-14,2), ushort.MaxValue);
        BinaryPrimitives.WriteUInt16LittleEndian(wrongCount.AsSpan(wrongCount.Length-12,2), ushort.MaxValue);
        await Assert.That(Check(wrongCount,prior).Code).IsEqualTo("archive_limit");
        var huge=Zip(manifest,blobs);
        var central=checked((int)BinaryPrimitives.ReadUInt32LittleEndian(huge.AsSpan(huge.Length-6,4)));
        BinaryPrimitives.WriteUInt32LittleEndian(huge.AsSpan(central+24,4), (uint)B.MaxEntryBytes+1);
        await Assert.That(Check(huge,prior).EvidenceAccepted).IsFalse();
        var malformed=JsonSerializer.Serialize(manifest,Json).Replace("\"schemaVersion\":1","\"schemaVersion\":1,\"schemaVersion\":1",StringComparison.Ordinal);
        await Assert.That(Check(Zip(manifest,blobs,malformed),prior).Code).IsEqualTo("duplicate_json");
        using var cancel=new CancellationTokenSource();cancel.Cancel();
        var bytes=Zip(manifest,blobs);
        await Assert.ThrowsAsync<OperationCanceledException>(()=>Task.Run(()=>B.Validate(bytes,Sha(bytes),prior,cancel.Token)));
    }
}
