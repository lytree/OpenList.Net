using System.Collections.ObjectModel;

namespace OpenList.Plugin.Hosting;

/// <summary>
/// A bounded, metadata-only diagnostic of the host data directory. This is neither
/// an archive nor a restore plan. No host secret or other file contents are read;
/// no per-file names or host paths are returned. Without an authority spanning DB
/// transactions, the host's in-flight calls and all cooperating processes, an
/// inventory cannot establish a consistent snapshot.
/// </summary>
public static class PluginBackupAudit
{
    public const int SchemaVersion = 1;
    public const int MaxEntries = 100_000;
    public const int MaxDepth = 32;

    public enum Category
    {
        InstalledPackages,
        PendingPackageStaging,
        LifecycleState,
        LegacyReceipts,
        LegacyDeletionEvidence,
        SettingsProtectedOrLegacy,
        WorkflowOperations,
        WorkflowEvents,
        DownloadSourceProtected,
        DownloadCandidateReceipts,
        DownloadStagedPayloads,
        EphemeralOrExcluded,
        Unclassified
    }

    public sealed record Count(int Files, int Directories, long ObservedBytes);

    public sealed record Manifest(
        int Version, DateTimeOffset ObservedAtUtc, bool StateLedgerObserved,
        string SecretRecovery,
        bool SeparateSecretDirectoryConfigured,
        IReadOnlyDictionary<Category, Count> Inventory)
    {
        // Never deserialize these values into restore authorization or treat an
        // audit as proof of a package, secret, receipt or DB snapshot.
        public bool IsRecoverable => false;
        public bool IsConsistentSnapshot => false;
        public bool CanImport => false;
        public string AuditKind => "host-metadata-only";
    }

    /// <remarks>
    /// Callers must supply an explicitly approved host data directory. A path
    /// that cannot be examined safely is rejected rather than represented as
    /// missing data. No files, directories, locks or settings are created.
    /// Existing locks/temporary files are merely excluded from the count's
    /// payload classification; this inspection does not acquire a host lock.
    /// </remarks>
    public static Manifest Collect(PluginHostOptions options, TimeProvider? time = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.DataDirectory))
            throw new PluginHostException(PluginHostErrorCode.InvalidRequest, "Explicit host data directory required.");
        string root;
        var inventory = Enum.GetValues<Category>().ToDictionary(x => x, _ => new Count(0, 0, 0));
        var stateObserved = false;
        var entries = 0;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.DataDirectory));
            var customKeyDirectory = string.IsNullOrWhiteSpace(options.SecretKeyDirectory) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.SecretKeyDirectory));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (customKeyDirectory is not null && (string.Equals(root, customKeyDirectory, comparison) ||
                root.StartsWith(customKeyDirectory + Path.DirectorySeparatorChar, comparison))) throw Unavailable();
            // Reject linked ancestors as well as linked entries. This is not a
            // native handle-fenced filesystem snapshot; concurrent rename races
            // remain a reason this result is diagnostic only. No file data is read.
            for (var d = new DirectoryInfo(root); d is not null; d = d.Parent)
                RequireDirectory(d.FullName);

            void Add(Category category, bool directory, long bytes)
            {
                var value = inventory[category];
                inventory[category] = new Count(
                    checked(value.Files + (directory ? 0 : 1)),
                    checked(value.Directories + (directory ? 1 : 0)),
                    checked(value.ObservedBytes + bytes));
            }

            void Walk(string directory, string[] prefix)
            {
                ct.ThrowIfCancellationRequested();
                if (prefix.Length > MaxDepth) throw Unavailable();
                RequireDirectory(directory);
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    ct.ThrowIfCancellationRequested();
                    if (++entries > MaxEntries) throw Unavailable();
                    var name = Path.GetFileName(path);
                    var segments = prefix.Append(name).ToArray();
                    if (segments.Length > MaxDepth) throw Unavailable();
                    var attributes = File.GetAttributes(path);
                    if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                        throw Unavailable();
                    var isDirectory = (attributes & FileAttributes.Directory) != 0;
                    var (category, descend) = string.Equals(path, customKeyDirectory, comparison)
                        ? (Category.EphemeralOrExcluded, false) : Classify(segments, isDirectory);
                    if (segments.Length == 1 && category == Category.LifecycleState && !isDirectory)
                        stateObserved = true;
                    // Do not inspect contents, including secret keys and unknown
                    // plugin-private file bytes. Excluded subtrees are not opened.
                    var bytes = !isDirectory && category is not (Category.EphemeralOrExcluded or Category.Unclassified)
                        ? new FileInfo(path).Length : 0;
                    Add(category, isDirectory, bytes);
                    if (isDirectory && descend) Walk(path, segments);
                }
                RequireDirectory(directory);
            }

            Walk(root, []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or OverflowException)
        {
            // Exception messages may contain local paths. Deliberately suppress
            // them instead of allowing credentials/locations in result or logs.
            throw Unavailable();
        }
        return new Manifest(SchemaVersion, (time ?? TimeProvider.System).GetUtcNow(), stateObserved,
            OperatingSystem.IsWindows() ? "current-user-dpapi-not-portable" : "owner-key-not-exported",
            !string.IsNullOrWhiteSpace(options.SecretKeyDirectory), new ReadOnlyDictionary<Category, Count>(inventory));
    }

    private static void RequireDirectory(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
            throw Unavailable();
    }

    private static PluginHostException Unavailable() =>
        new(PluginHostErrorCode.Unavailable, "Host backup inventory could not be safely observed.");

    private static (Category Category, bool Descend) Classify(string[] segments, bool directory)
    {
        var top = segments[0];
        var name = segments[^1];
        if (top is ".settings-keys" or "previews" ||
            name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".uploading", StringComparison.OrdinalIgnoreCase) ||
            name.Contains(".tmp-", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            return (Category.EphemeralOrExcluded, false);

        if (segments.Length == 1 && !directory)
        {
            if (top == "plugins-state.json") return (Category.LifecycleState, false);
            if (top == "receipts.json") return (Category.LegacyReceipts, false);
            if (top == "pending-deletions.txt" ||
                (top.StartsWith("pending-deletions.legacy.", StringComparison.Ordinal) && top.EndsWith(".txt", StringComparison.Ordinal)))
                return (Category.LegacyDeletionEvidence, false);
        }

        if (segments.Length == 1 && !directory) return (Category.Unclassified, false);
        switch (top)
        {
            case "packages":
                var pending = segments.Skip(1).Any(v => v.StartsWith(".staging-", StringComparison.Ordinal));
                return (pending ? Category.PendingPackageStaging : Category.InstalledPackages, directory);
            case "settings":
                return (Category.SettingsProtectedOrLegacy, directory);
            case "workflow-journal":
                if (segments.Length == 1 && directory) return (Category.EphemeralOrExcluded, true);
                if (segments[1] == "operations") return (Category.WorkflowOperations, directory);
                if (segments[1] == "events") return (Category.WorkflowEvents, directory);
                break;
            case "download-candidates":
                if (segments.Length == 1 && directory) return (Category.EphemeralOrExcluded, true);
                if (segments[1] == "staging") return (Category.DownloadStagedPayloads, directory);
                if (segments.Length == 2 && !directory && name.EndsWith(".source.json", StringComparison.Ordinal))
                    return (Category.DownloadSourceProtected, false);
                if (segments.Length == 2 && !directory && name.EndsWith(".candidate.json", StringComparison.Ordinal))
                    return (Category.DownloadCandidateReceipts, false);
                break;
        }
        return (Category.Unclassified, false);
    }
}
