using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Services;
using OpenList.Vfs;

namespace OpenList.Infrastructure.TaskRecovery;

/// <summary>
/// File-level executor for copy and move tasks. Uses x_task_items as the durable
/// per-file snapshot/checkpoint so a restart can resume only unfinished files
/// without silently overwriting ambiguous destinations.
/// </summary>
public static class FileTaskExecutor
{
    public static class Stages
    {
        public const string Pending = "pending";
        public const string Writing = "writing";
        public const string Moving = "moving";
        public const string Completed = "completed";
        public const string Failed = "failed";
    }

    private sealed record FilePlan(
        string Relative, UPath Source, UPath Destination,
        long SourceSize, string Stage, long DestinationSize);

    public static async Task CopyAsync(
        MountService mount, CopyMovePayload p, ITaskContext ctx,
        bool resume, bool forceOverwrite, CancellationToken ct = default)
    {
        var root = mount.Root;
        var items = (await ctx.GetItemsAsync(ct).ConfigureAwait(false))
            .ToDictionary(i => i.RelativePath, StringComparer.Ordinal);
        var plans = await BuildPlansAsync(root, p, ctx, items, ct).ConfigureAwait(false);
        if (p.IsDirectory) EnsureSourceDirectories(root, p);

        var total = plans.Count;
        var current = 0;
        foreach (var plan in plans)
        {
            ct.ThrowIfCancellationRequested();
            var item = items.GetValueOrDefault(plan.Relative);
            var srcExists = root.FileExists(plan.Source);
            var dstExists = root.FileExists(plan.Destination);
            var dstSize = dstExists ? root.GetFileLength(plan.Destination) : 0;

            if (resume && item is not null)
            {
                if (srcExists && root.GetFileLength(plan.Source) != item.SourceSize)
                    throw new InvalidOperationException(
                        $"source file changed after interruption: {plan.Relative}");

                if (item.Stage == Stages.Completed)
                {
                    if (dstExists && dstSize == item.DestinationSize && srcExists)
                    {
                        current++;
                        Report(ctx, current, total);
                        continue;
                    }
                    if (!dstExists && srcExists)
                    {
                        // destination disappeared: copy again below
                    }
                    else if (!srcExists && dstExists && dstSize == item.DestinationSize)
                    {
                        current++;
                        Report(ctx, current, total);
                        continue;
                    }
                    else if (dstExists)
                    {
                        if (!(forceOverwrite && srcExists))
                            throw new InvalidOperationException(
                                $"destination changed after interruption: {plan.Relative}");
                        // Explicit user retry: overwrite the ambiguous destination below.
                    }
                    else
                    {
                        throw new InvalidOperationException(
                            $"source file is missing: {plan.Relative}");
                    }
                }
                else
                {
                    if (!srcExists)
                        throw new InvalidOperationException(
                            $"source file is missing: {plan.Relative}");
                    if (dstExists && !forceOverwrite && item.Stage == Stages.Pending)
                        throw new InvalidOperationException(
                            $"destination already exists: {plan.Relative}");
                }
            }
            else if (!srcExists)
            {
                throw new FileNotFoundException($"source file is missing: {plan.Relative}");
            }

            if (!srcExists)
                throw new InvalidOperationException($"source file is missing: {plan.Relative}");

            var size = root.GetFileLength(plan.Source);
            if (item is not null && item.SourceSize != size)
                throw new InvalidOperationException(
                    $"source file changed after interruption: {plan.Relative}");

            await ctx.RecordItemAsync(plan.Relative, Stages.Writing, size, ct: ct)
                .ConfigureAwait(false);
            EnsureDirectory(root, plan.Destination.GetDirectory());
            CopyContent(root, plan.Source, plan.Destination);
            var written = root.GetFileLength(plan.Destination);
            if (written != size)
                throw new IOException(
                    $"copied size mismatch for {plan.Relative}: expected {size}, got {written}");
            await ctx.RecordItemAsync(plan.Relative, Stages.Completed, size, written, ct: ct)
                .ConfigureAwait(false);
            current++;
            Report(ctx, current, total);
        }

        if (total == 0) Report(ctx, 0, 0);
    }

    public static async Task MoveAsync(
        MountService mount, CopyMovePayload p, ITaskContext ctx,
        bool resume, bool forceOverwrite, CancellationToken ct = default)
    {
        var root = mount.Root;
        var items = (await ctx.GetItemsAsync(ct).ConfigureAwait(false))
            .ToDictionary(i => i.RelativePath, StringComparer.Ordinal);
        var plans = await BuildPlansAsync(root, p, ctx, items, ct).ConfigureAwait(false);
        if (p.IsDirectory) EnsureSourceDirectories(root, p);

        var total = plans.Count;
        var current = 0;
        foreach (var plan in plans)
        {
            ct.ThrowIfCancellationRequested();
            var item = items.GetValueOrDefault(plan.Relative);
            var srcExists = root.FileExists(plan.Source);
            var dstExists = root.FileExists(plan.Destination);
            var dstSize = dstExists ? root.GetFileLength(plan.Destination) : 0;
            var srcSize = srcExists ? root.GetFileLength(plan.Source) : 0;

            if (resume && item is not null)
            {
                if (srcExists && srcSize != item.SourceSize)
                    throw new InvalidOperationException(
                        $"source file changed after interruption: {plan.Relative}");

                if (item.Stage == Stages.Completed)
                {
                    if (srcExists)
                    {
                        if (dstExists && dstSize == item.DestinationSize)
                        {
                            if (!forceOverwrite)
                                throw new InvalidOperationException(
                                    $"source still exists for completed move: {plan.Relative}");
                            root.DeleteFile(plan.Source);
                            current++;
                            Report(ctx, current, total);
                            continue;
                        }
                        if (dstExists && !forceOverwrite)
                            throw new InvalidOperationException(
                                $"destination verification failed after interruption: {plan.Relative}");
                        // Destination is missing (safe to redo) or overwrite was confirmed; redo the move below.
                    }
                    else
                    {
                        if (!dstExists || dstSize != item.DestinationSize)
                            throw new InvalidOperationException(
                                $"destination verification failed after interruption: {plan.Relative}");
                        current++;
                        Report(ctx, current, total);
                        continue;
                    }
                }
                else if (!srcExists)
                {
                    if (dstExists && (dstSize == item.SourceSize || dstSize == item.DestinationSize))
                    {
                        await ctx.RecordItemAsync(plan.Relative, Stages.Completed, item.SourceSize, dstSize, ct: ct)
                            .ConfigureAwait(false);
                        current++;
                        Report(ctx, current, total);
                        continue;
                    }
                    throw new InvalidOperationException(
                        $"source is missing and destination cannot be verified: {plan.Relative}");
                }
                else if (dstExists && !forceOverwrite)
                {
                    throw new InvalidOperationException(
                        $"destination already exists: {plan.Relative}");
                }
            }
            else if (!srcExists)
            {
                throw new FileNotFoundException($"source file is missing: {plan.Relative}");
            }
            else if (dstExists && !forceOverwrite && !p.Overwrite)
            {
                throw new IOException($"destination already exists: {plan.Relative}");
            }

            if (!root.FileExists(plan.Source))
                throw new InvalidOperationException($"source file is missing: {plan.Relative}");
            var size = root.GetFileLength(plan.Source);
            if (item is not null && item.SourceSize != size)
                throw new InvalidOperationException(
                    $"source file changed after interruption: {plan.Relative}");

            await ctx.RecordItemAsync(plan.Relative, Stages.Moving, size, ct: ct)
                .ConfigureAwait(false);
            EnsureDirectory(root, plan.Destination.GetDirectory());
            if (root.FileExists(plan.Destination))
            {
                CopyOverwrite(root, plan.Source, plan.Destination);
                if (root.GetFileLength(plan.Destination) != size)
                    throw new IOException($"copied size mismatch for {plan.Relative}");
                root.DeleteFile(plan.Source);
            }
            else
            {
                root.MoveFile(plan.Source, plan.Destination);
            }

            if (!root.FileExists(plan.Destination))
                throw new IOException($"destination is missing after move: {plan.Relative}");
            var finalSize = root.GetFileLength(plan.Destination);
            if (finalSize != size)
                throw new IOException(
                    $"moved size mismatch for {plan.Relative}: expected {size}, got {finalSize}");
            await ctx.RecordItemAsync(plan.Relative, Stages.Completed, size, finalSize, ct: ct)
                .ConfigureAwait(false);
            current++;
            Report(ctx, current, total);
        }

        if (p.IsDirectory) RemoveEmptyDirectories(root, new UPath(p.SourcePath));
        if (total == 0) Report(ctx, 0, 0);
    }

    public static async Task DeleteMovedSourcesAsync(
        MountService mount, CopyMovePayload p, ITaskContext ctx, CancellationToken ct = default)
    {
        var root = mount.Root;
        var items = (await ctx.GetItemsAsync(ct).ConfigureAwait(false))
            .ToDictionary(i => i.RelativePath, StringComparer.Ordinal);
        if (items.Count == 0)
            throw new InvalidOperationException("no recorded file checkpoints for this move task");
        var plans = BuildPlansFromItems(root, p, items);

        foreach (var plan in plans)
        {
            var item = items[plan.Relative];
            var dstExists = root.FileExists(plan.Destination);
            var dstSize = dstExists ? root.GetFileLength(plan.Destination) : 0;
            if (item.Stage != Stages.Completed && item.Stage != Stages.Moving)
                throw new InvalidOperationException($"no verified destination for: {plan.Relative}");
            var expected = item.Stage == Stages.Completed ? item.DestinationSize : item.SourceSize;
            if (!dstExists || dstSize != expected)
                throw new InvalidOperationException($"destination verification failed: {plan.Relative}");
            if (root.FileExists(plan.Source) && root.GetFileLength(plan.Source) != item.SourceSize)
                throw new InvalidOperationException($"source file changed after interruption: {plan.Relative}");
        }

        foreach (var plan in plans)
        {
            ct.ThrowIfCancellationRequested();
            var item = items[plan.Relative];
            if (root.FileExists(plan.Source))
                root.DeleteFile(plan.Source);
            if (item.Stage == Stages.Moving)
            {
                var dstSize = root.FileExists(plan.Destination)
                    ? root.GetFileLength(plan.Destination) : 0;
                await ctx.RecordItemAsync(plan.Relative, Stages.Completed, item.SourceSize, dstSize, ct: ct)
                    .ConfigureAwait(false);
            }
        }

        if (p.IsDirectory) RemoveEmptyDirectories(root, new UPath(p.SourcePath));
    }

    private static async Task<List<FilePlan>> BuildPlansAsync(
        IFileSystem root, CopyMovePayload p, ITaskContext ctx,
        Dictionary<string, TaskItem> items, CancellationToken ct)
    {
        if (items.Count == 0)
        {
            var fresh = BuildFreshPlans(root, p, tolerateMissingSource: false);
            foreach (var plan in fresh)
                await ctx.RecordItemAsync(plan.Relative, Stages.Pending, plan.SourceSize, ct: ct)
                    .ConfigureAwait(false);
            return fresh;
        }

        // Restart with recorded items: keep the recorded snapshot, but also pick up source
        // files that were never recorded (the process may have crashed while still recording
        // the initial Pending checkpoints for a large directory).
        var plans = BuildPlansFromItems(root, p, items);
        var known = new HashSet<string>(items.Keys, StringComparer.Ordinal);
        foreach (var plan in BuildFreshPlans(root, p, tolerateMissingSource: true))
        {
            if (known.Contains(plan.Relative)) continue;
            await ctx.RecordItemAsync(plan.Relative, Stages.Pending, plan.SourceSize, ct: ct)
                .ConfigureAwait(false);
            plans.Add(plan);
        }
        return plans;
    }

    private static List<FilePlan> BuildFreshPlans(IFileSystem root, CopyMovePayload p, bool tolerateMissingSource)
    {
        var list = new List<FilePlan>();
        var src = new UPath(p.SourcePath);
        var dstDir = new UPath(p.DestinationDir);

        if (p.IsDirectory)
        {
            if (!root.DirectoryExists(src))
            {
                if (tolerateMissingSource) return list;
                throw new DirectoryNotFoundException($"source directory not found: {p.SourcePath}");
            }
            var targetBase = UPath.Combine(dstDir, src.GetName());
            foreach (var file in root.EnumeratePaths(src, "*", SearchDepth.AllDirectories, SearchTarget.File))
            {
                var rel = RelativeOf(src, file);
                list.Add(new FilePlan(
                    rel, file, CombineRelative(targetBase, rel),
                    root.GetFileLength(file), Stages.Pending, 0));
            }
        }
        else
        {
            if (!root.FileExists(src))
            {
                if (tolerateMissingSource) return list;
                throw new FileNotFoundException($"source file not found: {p.SourcePath}");
            }
            var rel = src.GetName();
            list.Add(new FilePlan(
                rel, src, UPath.Combine(dstDir, rel),
                root.GetFileLength(src), Stages.Pending, 0));
        }
        return list;
    }

    private static List<FilePlan> BuildPlansFromItems(
        IFileSystem root, CopyMovePayload p, Dictionary<string, TaskItem> items)
    {
        var list = new List<FilePlan>();
        var src = new UPath(p.SourcePath);
        var dstDir = new UPath(p.DestinationDir);
        var targetBase = p.IsDirectory ? UPath.Combine(dstDir, src.GetName()) : dstDir;
        foreach (var item in items.Values.OrderBy(i => i.RelativePath, StringComparer.Ordinal))
        {
            var source = p.IsDirectory ? CombineRelative(src, item.RelativePath) : src;
            var dest = CombineRelative(targetBase, item.RelativePath);
            list.Add(new FilePlan(
                item.RelativePath, source, dest,
                item.SourceSize, item.Stage, item.DestinationSize));
        }
        return list;
    }

    private static string RelativeOf(UPath rootDir, UPath file)
    {
        var root = rootDir.FullName.TrimEnd('/');
        var full = file.FullName;
        var prefix = root + "/";
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? full[prefix.Length..].Replace('\\', '/')
            : file.GetName();
    }

    private static UPath CombineRelative(UPath baseDir, string relative)
    {
        var result = baseDir;
        foreach (var part in relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
            result = UPath.Combine(result, part);
        return result;
    }

    private static void EnsureDirectory(IFileSystem root, UPath dir)
    {
        if (dir == UPath.Root || dir.FullName == "/" || root.DirectoryExists(dir)) return;
        var parent = dir.GetDirectory();
        if (parent != dir) EnsureDirectory(root, parent);
        if (!root.DirectoryExists(dir)) root.CreateDirectory(dir);
    }

    /// <summary>Recreate the source directory tree (including empty directories) under the destination.</summary>
    private static void EnsureSourceDirectories(IFileSystem root, CopyMovePayload p)
    {
        var src = new UPath(p.SourcePath);
        if (!root.DirectoryExists(src)) return;
        var targetBase = UPath.Combine(new UPath(p.DestinationDir), src.GetName());
        EnsureDirectory(root, targetBase);
        foreach (var dir in root.EnumeratePaths(src, "*", SearchDepth.AllDirectories, SearchTarget.Directory))
        {
            var rel = RelativeOf(src, dir);
            if (rel.Length > 0) EnsureDirectory(root, CombineRelative(targetBase, rel));
        }
    }

    private static void RemoveEmptyDirectories(IFileSystem root, UPath dir)
    {
        if (!root.DirectoryExists(dir)) return;
        foreach (var child in root.EnumeratePaths(dir, "*", SearchDepth.TopDirectoryOnly, SearchTarget.Directory).ToList())
            RemoveEmptyDirectories(root, child);
        try
        {
            if (!root.EnumeratePaths(dir, "*", SearchDepth.TopDirectoryOnly, SearchTarget.Both).Any())
                root.DeleteDirectory(dir, false);
        }
        catch
        {
            // best effort cleanup of now empty source directories
        }
    }

    private static void CopyContent(IFileSystem root, UPath src, UPath dst)
    {
        using var input = root.OpenFile(src, FileMode.Open, FileAccess.Read);
        using var output = root.OpenFile(dst, FileMode.Create, FileAccess.Write);
        input.CopyTo(output);
    }

    private static void CopyOverwrite(IFileSystem root, UPath src, UPath dst)
    {
        using var input = root.OpenFile(src, FileMode.Open, FileAccess.Read);
        using var output = root.OpenFile(dst, FileMode.Create, FileAccess.Write);
        input.CopyTo(output);
    }

    private static void Report(ITaskContext ctx, int current, int total)
        => ctx.Report(new TaskProgress { Current = current, Total = total });

    internal static (UPath Source, UPath Destination) MapPaths(CopyMovePayload p, string relative)
    {
        var src = new UPath(p.SourcePath);
        var dstDir = new UPath(p.DestinationDir);
        if (p.IsDirectory)
        {
            return (CombineRelative(src, relative),
                CombineRelative(UPath.Combine(dstDir, src.GetName()), relative));
        }
        return (src, UPath.Combine(dstDir, relative));
    }

    internal static IEnumerable<(string Relative, UPath Source, UPath Destination, long Size)> EnumerateSourceFiles(
        IFileSystem root, CopyMovePayload p)
    {
        var src = new UPath(p.SourcePath);
        var dstDir = new UPath(p.DestinationDir);
        if (p.IsDirectory)
        {
            if (!root.DirectoryExists(src)) yield break;
            var targetBase = UPath.Combine(dstDir, src.GetName());
            foreach (var file in root.EnumeratePaths(src, "*", SearchDepth.AllDirectories, SearchTarget.File))
            {
                var rel = RelativeOf(src, file);
                yield return (rel, file, CombineRelative(targetBase, rel), root.GetFileLength(file));
            }
        }
        else if (root.FileExists(src))
        {
            var rel = src.GetName();
            yield return (rel, src, UPath.Combine(dstDir, rel), root.GetFileLength(src));
        }
    }
}
