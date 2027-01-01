using System.Security.Cryptography;
using System.Text.Json;
using OpenList.Plugin.Hosting;
using TUnit.Core;
using C = OpenList.Plugin.Hosting.PluginBackupAudit.Category;

namespace OpenList.Tests;

public sealed class PluginBackupAuditTests
{
    [Test]
    public async Task Metadata_Only_Covers_Host_Stores_Without_Reading_Or_Exporting_Payloads()
    {
        using var fixture = new Fixture();
        var secret = "unique-synthetic-credential-marker";
        fixture.Put("plugins-state.json", "malformed state fixture");
        fixture.Put("receipts.json", "historical receipt");
        fixture.Put("pending-deletions.txt", "packages/synthetic");
        fixture.Put("pending-deletions.legacy.sha.txt", "retained legacy evidence");
        fixture.Put("packages/synthetic/1.0.0/plugin.json", "fixture manifest");
        fixture.Put("packages/synthetic/1.0.0/entry.dll", "not executable code");
        fixture.Put("packages/synthetic/.staging-fixture/entry.dll", "unfinished");
        fixture.Put("settings/synthetic/default.json", secret);
        fixture.Put("settings/settings.lock", "lock");
        fixture.Put("workflow-journal/operations/op.json", "unknown receipt");
        fixture.Put("workflow-journal/events/event.json", secret);
        fixture.Put("download-candidates/operation.source.json", secret);
        fixture.Put("download-candidates/operation.candidate.json", "immutable receipt");
        fixture.Put("download-candidates/staging/operation/candidate.bin", "fixture artifact");
        fixture.Put("download-candidates/staging/operation/scratch.tmp-example", "incomplete");
        fixture.Put(".settings-keys/settings-v2.key", secret);
        fixture.Put("previews/upload.zip", secret);
        fixture.Put("other-private/secret.txt", secret);
        var before = fixture.Snapshot();

        var report = PluginBackupAudit.Collect(new PluginHostOptions { DataDirectory = fixture.Root });
        var after = fixture.Snapshot();
        await Assert.That(report.StateLedgerObserved).IsTrue();
        await Assert.That(report.IsRecoverable).IsFalse();
        await Assert.That(report.IsConsistentSnapshot).IsFalse();
        await Assert.That(report.CanImport).IsFalse();
        await Assert.That(report.SecretRecovery).IsEqualTo(OperatingSystem.IsWindows() ? "current-user-dpapi-not-portable" : "owner-key-not-exported");
        await Assert.That(report.Inventory[C.InstalledPackages].Files).IsEqualTo(2);
        await Assert.That(report.Inventory[C.PendingPackageStaging].Files).IsEqualTo(1);
        await Assert.That(report.Inventory[C.LifecycleState].Files).IsEqualTo(1);
        await Assert.That(report.Inventory[C.LegacyReceipts].Files).IsEqualTo(1);
        await Assert.That(report.Inventory[C.LegacyDeletionEvidence].Files).IsEqualTo(2);
        await Assert.That(report.Inventory[C.SettingsProtectedOrLegacy].Files).IsEqualTo(1);
        await Assert.That(report.Inventory[C.WorkflowOperations].Files).IsEqualTo(1);
        await Assert.That(report.Inventory[C.WorkflowEvents].Files).IsEqualTo(1);
        await Assert.That(report.Inventory[C.DownloadSourceProtected].Files).IsEqualTo(1);
        await Assert.That(report.Inventory[C.DownloadCandidateReceipts].Files).IsEqualTo(1);
        await Assert.That(report.Inventory[C.DownloadStagedPayloads].Files).IsEqualTo(1);
        await Assert.That(report.Inventory[C.EphemeralOrExcluded].ObservedBytes).IsEqualTo(0L);
        await Assert.That(report.Inventory[C.Unclassified].Directories).IsEqualTo(1);
        await Assert.That(before).IsEquivalentTo(after);
        var json = JsonSerializer.Serialize(report);
        await Assert.That(json.Contains(secret, StringComparison.Ordinal)).IsFalse();
        await Assert.That(json.Contains("synthetic/default.json", StringComparison.Ordinal)).IsFalse();
        await Assert.That(json.Contains(fixture.Root, StringComparison.Ordinal)).IsFalse();
        await Assert.That(json.Contains("unknown receipt", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task Missing_State_Is_Not_First_Run_Or_Import_Authorization_And_Custom_Key_Is_Excluded()
    {
        using var fixture = new Fixture();
        fixture.Put("settings/key-private/key.bin", "secret");
        fixture.Put("packages/synthetic/1.0.0/entry.dll", "fixture");
        fixture.Put("workflow-journal", "unexpected file");
        var report = PluginBackupAudit.Collect(new PluginHostOptions
        {
            DataDirectory = fixture.Root,
            SecretKeyDirectory = Path.Combine(fixture.Root, "settings", "key-private")
        });
        await Assert.That(report.StateLedgerObserved).IsFalse();
        await Assert.That(report.SeparateSecretDirectoryConfigured).IsTrue();
        await Assert.That(report.Inventory[C.SettingsProtectedOrLegacy].Files).IsEqualTo(0);
        await Assert.That(report.Inventory[C.Unclassified].Files).IsEqualTo(1);
        await Assert.That(report.CanImport).IsFalse();
        await Assert.That(report.IsRecoverable).IsFalse();
        await Assert.That(File.Exists(Path.Combine(fixture.Root, "plugins-state.json"))).IsFalse();
    }

    [Test]
    public async Task Missing_Root_And_Cancelled_Audit_Never_Create_Host_Data()
    {
        using var fixture = new Fixture();
        var missing = Path.Combine(fixture.Root, "missing");
        var error = await Assert.ThrowsAsync<PluginHostException>(() => Task.Run(() =>
            PluginBackupAudit.Collect(new PluginHostOptions { DataDirectory = missing })));
        await Assert.That(error!.Message.Contains(missing, StringComparison.Ordinal)).IsFalse();
        await Assert.That(Directory.Exists(missing)).IsFalse();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => Task.Run(() =>
            PluginBackupAudit.Collect(new PluginHostOptions { DataDirectory = fixture.Root }, ct: cts.Token)));
        await Assert.That(Directory.EnumerateFileSystemEntries(fixture.Root).Count()).IsEqualTo(0);
    }

    [Test]
    public async Task Link_Is_Rejected_Without_Walking_Outside()
    {
        using var fixture = new Fixture();
        using var outside = new Fixture();
        outside.Put("private.bin", "synthetic fixture");
        Directory.CreateSymbolicLink(Path.Combine(fixture.Root, "packages"), outside.Root);
        try
        {
            var before = outside.Snapshot();
            var error = await Assert.ThrowsAsync<PluginHostException>(() => Task.Run(() =>
            PluginBackupAudit.Collect(new PluginHostOptions { DataDirectory = fixture.Root })));
            await Assert.That(error!.Code).IsEqualTo(PluginHostErrorCode.Unavailable);
            await Assert.That(outside.Snapshot()).IsEquivalentTo(before);
        }
        finally
        {
            // Explicitly remove the link entry only, never recurse through a link.
            Directory.Delete(Path.Combine(fixture.Root, "packages"));
        }
    }

    [Test]
    public async Task Excessive_Depth_And_Overlapping_Secret_Root_Fail_Closed()
    {
        using var fixture = new Fixture();
        fixture.Put("packages/" + string.Join("/", Enumerable.Repeat("d", PluginBackupAudit.MaxDepth)) + "/payload", "synthetic");
        var depth = await Assert.ThrowsAsync<PluginHostException>(() => Task.Run(() =>
            PluginBackupAudit.Collect(new PluginHostOptions { DataDirectory = fixture.Root })));
        await Assert.That(depth!.Code).IsEqualTo(PluginHostErrorCode.Unavailable);
        var keyOverlap = await Assert.ThrowsAsync<PluginHostException>(() => Task.Run(() =>
            PluginBackupAudit.Collect(new PluginHostOptions
            {
                DataDirectory = fixture.Root,
                SecretKeyDirectory = fixture.Root
            })));
        await Assert.That(keyOverlap!.Code).IsEqualTo(PluginHostErrorCode.Unavailable);
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("openlist-plugin-audit-fixture-").FullName;

        public void Put(string relative, string data)
        {
            var path = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, data);
        }

        public string[] Snapshot() => Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(Root, path) + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
            .Order(StringComparer.Ordinal).ToArray();

        public void Dispose()
        {
            var expectedParent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var actualParent = Path.GetDirectoryName(Path.GetFullPath(Root));
            if (actualParent != expectedParent || !Path.GetFileName(Root).StartsWith("openlist-plugin-audit-fixture-", StringComparison.Ordinal))
                throw new InvalidOperationException("Refused to clean unexpected test directory.");
            Directory.Delete(Root, recursive: true);
        }
    }
}
