using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.TaskRecovery;
using OpenList.Vfs;

namespace OpenList.Tests;

/// <summary>
/// E3.4 acceptance tests: directory item checkpoints, move reconciliation and overwrite confirmation.
/// Uses MemoryFileSystem mounted at /test so MountService routing matches production.
/// </summary>
public class TaskRecoveryFileTests
{
    private static (MountService mount, MemoryFileSystem mem) Setup()
    {
        var mount = new MountService();
        var mem = new MemoryFileSystem();
        mount.Root.Mount("/test", mem);
        return (mount, mem);
    }

    private static void EnsureDir(IFileSystem root, UPath dir)
    {
        if (dir == UPath.Root || dir.FullName == "/" || root.DirectoryExists(dir)) return;
        EnsureDir(root, dir.GetDirectory());
        root.CreateDirectory(dir);
    }

    private static void WriteFile(IFileSystem root, string path, string text)
    {
        var p = new UPath(path);
        EnsureDir(root, p.GetDirectory());
        using var s = root.OpenFile(p, FileMode.Create, FileAccess.Write);
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        s.Write(bytes, 0, bytes.Length);
    }

    private static string ReadFile(IFileSystem root, string path)
    {
        using var s = root.OpenFile(new UPath(path), FileMode.Open, FileAccess.Read);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private static CopyMovePayload Payload(string src, string dst, bool isDirectory,
        bool overwrite = false, bool merge = false) => new()
    {
        SourcePath = src,
        DestinationDir = dst,
        IsDirectory = isDirectory,
        Overwrite = overwrite,
        Merge = merge,
    };

    private static TaskRecoveryContext Context(TaskType type, CopyMovePayload payload, params TaskItem[] items) => new()
    {
        TaskId = "task-1",
        Type = type,
        Name = "file-task",
        Payload = TaskRecoveryJson.Serialize(payload),
        LastState = TaskState.Running,
        RecoveryState = TaskRecoveryState.Reconciling,
        Items = items,
    };

    private static TaskItem Item(string rel, string stage, long srcSize, long dstSize = 0) => new()
    {
        TaskId = "task-1",
        RelativePath = rel,
        Stage = stage,
        SourceSize = srcSize,
        DestinationSize = dstSize,
    };

    private static FakeContext NewContext(params TaskItem[] items) => new(TaskType.Copy, items);

    // ------------------------------------------------------------------ directory checkpoints (copy)

    [Test]
    public async Task CopyDirectory_PartialCheckpoints_ResumesRemaining_AndPicksUpUnrecordedFiles()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/src/a.txt", "aa");
        WriteFile(root, "/test/src/b.txt", "bbb");
        WriteFile(root, "/test/src/sub/c.txt", "cccc");
        WriteFile(root, "/test/dest/src/a.txt", "aa");

        var p = Payload("/test/src", "/test/dest", isDirectory: true);
        var handler = new CopyRecoveryHandler(mount);
        var outcome = await handler.ReconcileAsync(Context(TaskType.Copy, p,
            Item("a.txt", FileTaskExecutor.Stages.Completed, 2, 2)));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.Retry);
        await Assert.That(outcome.Work).IsNotNull();

        var ctx = NewContext(Item("a.txt", FileTaskExecutor.Stages.Completed, 2, 2));
        await outcome.Work!(ctx, CancellationToken.None);

        await Assert.That(ReadFile(root, "/test/dest/src/a.txt")).IsEqualTo("aa");
        await Assert.That(ReadFile(root, "/test/dest/src/b.txt")).IsEqualTo("bbb");
        await Assert.That(ReadFile(root, "/test/dest/src/sub/c.txt")).IsEqualTo("cccc");
        await Assert.That(ReadFile(root, "/test/src/a.txt")).IsEqualTo("aa");
        await Assert.That(ctx.StageOf("b.txt")).IsEqualTo(FileTaskExecutor.Stages.Completed);
        await Assert.That(ctx.StageOf("sub/c.txt")).IsEqualTo(FileTaskExecutor.Stages.Completed);
    }

    [Test]
    public async Task CopyAsync_Resume_WithPartiallyRecordedPlan_StillCopiesUnrecordedFiles()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/src/a.txt", "aa");
        WriteFile(root, "/test/src/b.txt", "bb");
        EnsureDir(root, new UPath("/test/dest"));
        var ctx = NewContext(Item("a.txt", FileTaskExecutor.Stages.Pending, 2));

        await FileTaskExecutor.CopyAsync(mount, Payload("/test/src", "/test/dest", isDirectory: true),
            ctx, resume: true, forceOverwrite: false);

        await Assert.That(ReadFile(root, "/test/dest/src/a.txt")).IsEqualTo("aa");
        await Assert.That(ReadFile(root, "/test/dest/src/b.txt")).IsEqualTo("bb");
        await Assert.That(ctx.StageOf("a.txt")).IsEqualTo(FileTaskExecutor.Stages.Completed);
        await Assert.That(ctx.StageOf("b.txt")).IsEqualTo(FileTaskExecutor.Stages.Completed);
    }

    [Test]
    public async Task CopyHandler_PendingWithExistingDestination_NeedsConfirmation_AndDoesNotOverwrite()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/src/a.txt", "new");
        WriteFile(root, "/test/dest/a.txt", "old");
        EnsureDir(root, new UPath("/test/dest"));

        var p = Payload("/test/src/a.txt", "/test/dest", isDirectory: false);
        var handler = new CopyRecoveryHandler(mount);
        var outcome = await handler.ReconcileAsync(Context(TaskType.Copy, p,
            Item("a.txt", FileTaskExecutor.Stages.Pending, 3)));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.NeedsConfirmation);
        await Assert.That(outcome.RetryWork).IsNotNull();
        await Assert.That(ReadFile(root, "/test/dest/a.txt")).IsEqualTo("old");

        var ctx = NewContext(Item("a.txt", FileTaskExecutor.Stages.Pending, 3));
        await outcome.RetryWork!(ctx, CancellationToken.None);

        await Assert.That(ReadFile(root, "/test/dest/a.txt")).IsEqualTo("new");
        await Assert.That(ctx.StageOf("a.txt")).IsEqualTo(FileTaskExecutor.Stages.Completed);
    }

    [Test]
    public async Task CopyHandler_CompletedDestinationModified_WithSourceGone_IsAmbiguousWithoutRetry()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/dest/a.txt", "mod");

        var p = Payload("/test/src/a.txt", "/test/dest", isDirectory: false);
        var handler = new CopyRecoveryHandler(mount);
        var outcome = await handler.ReconcileAsync(Context(TaskType.Copy, p,
            Item("a.txt", FileTaskExecutor.Stages.Completed, 2, 2)));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.NeedsConfirmation);
        await Assert.That(outcome.RetryWork).IsNull();
        await Assert.That(ReadFile(root, "/test/dest/a.txt")).IsEqualTo("mod");
    }

    [Test]
    public async Task CopyDirectory_EmptySubdirectories_AreRecreated()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/src/a.txt", "x");
        EnsureDir(root, new UPath("/test/src/empty/nested"));

        await FileTaskExecutor.CopyAsync(mount, Payload("/test/src", "/test/dest", isDirectory: true),
            NewContext(), resume: false, forceOverwrite: false);

        await Assert.That(ReadFile(root, "/test/dest/src/a.txt")).IsEqualTo("x");
        await Assert.That(root.DirectoryExists(new UPath("/test/dest/src/empty/nested"))).IsTrue();
    }

    [Test]
    public async Task CopyHandler_EmptySourceDirectory_RetriesStructureRecreation()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        EnsureDir(root, new UPath("/test/src/empty"));

        var p = Payload("/test/src", "/test/dest", isDirectory: true);
        var handler = new CopyRecoveryHandler(mount);
        var outcome = await handler.ReconcileAsync(Context(TaskType.Copy, p));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.Retry);
        var ctx = NewContext();
        await outcome.Work!(ctx, CancellationToken.None);

        await Assert.That(root.DirectoryExists(new UPath("/test/dest/src/empty"))).IsTrue();
    }

    [Test]
    public async Task CopyHandler_UnrecordedSourceFile_IsNotReportedCompleted()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/src/a.txt", "aa");
        WriteFile(root, "/test/src/b.txt", "bb");
        WriteFile(root, "/test/dest/src/a.txt", "aa");

        var p = Payload("/test/src", "/test/dest", isDirectory: true);
        var handler = new CopyRecoveryHandler(mount);
        var outcome = await handler.ReconcileAsync(Context(TaskType.Copy, p,
            Item("a.txt", FileTaskExecutor.Stages.Completed, 2, 2)));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.Retry);
        var ctx = NewContext(Item("a.txt", FileTaskExecutor.Stages.Completed, 2, 2));
        await outcome.Work!(ctx, CancellationToken.None);

        await Assert.That(ReadFile(root, "/test/dest/src/b.txt")).IsEqualTo("bb");
        await Assert.That(ctx.StageOf("b.txt")).IsEqualTo(FileTaskExecutor.Stages.Completed);
    }

    // ------------------------------------------------------------------ move reconciliation

    [Test]
    public async Task MoveDirectory_MixedCompletedAndPending_OffersRetryThatFinishesAndDeletesSource()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/src/a.txt", "aa");
        WriteFile(root, "/test/src/b.txt", "bb");
        WriteFile(root, "/test/dest/src/a.txt", "aa");

        var p = Payload("/test/src", "/test/dest", isDirectory: true);
        var handler = new MoveRecoveryHandler(mount);
        var seed = new[]
        {
            Item("a.txt", FileTaskExecutor.Stages.Completed, 2, 2),
            Item("b.txt", FileTaskExecutor.Stages.Pending, 2),
        };
        var outcome = await handler.ReconcileAsync(Context(TaskType.Move, p, seed));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.NeedsConfirmation);
        await Assert.That(outcome.RetryWork).IsNotNull();
        await Assert.That(outcome.DeleteSourceWork).IsNull();

        var ctx = NewContext(seed);
        await outcome.RetryWork!(ctx, CancellationToken.None);

        await Assert.That(ReadFile(root, "/test/dest/src/a.txt")).IsEqualTo("aa");
        await Assert.That(ReadFile(root, "/test/dest/src/b.txt")).IsEqualTo("bb");
        await Assert.That(root.FileExists(new UPath("/test/src/a.txt"))).IsFalse();
        await Assert.That(root.FileExists(new UPath("/test/src/b.txt"))).IsFalse();
        await Assert.That(ctx.StageOf("a.txt")).IsEqualTo(FileTaskExecutor.Stages.Completed);
        await Assert.That(ctx.StageOf("b.txt")).IsEqualTo(FileTaskExecutor.Stages.Completed);
    }

    [Test]
    public async Task MoveHandler_VerifiedDestinationWithSourcePresent_OffersDeleteSource_WithoutAutoDelete()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/src/a.txt", "abc");
        WriteFile(root, "/test/dest/a.txt", "abc");

        var p = Payload("/test/src/a.txt", "/test/dest", isDirectory: false);
        var handler = new MoveRecoveryHandler(mount);
        var outcome = await handler.ReconcileAsync(Context(TaskType.Move, p,
            Item("a.txt", FileTaskExecutor.Stages.Completed, 3, 3)));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.NeedsConfirmation);
        await Assert.That(outcome.RetryWork).IsNull();
        await Assert.That(outcome.DeleteSourceWork).IsNotNull();
        await Assert.That(root.FileExists(new UPath("/test/src/a.txt"))).IsTrue();

        var ctx = NewContext(Item("a.txt", FileTaskExecutor.Stages.Completed, 3, 3));
        await outcome.DeleteSourceWork!(ctx, CancellationToken.None);

        await Assert.That(root.FileExists(new UPath("/test/src/a.txt"))).IsFalse();
        await Assert.That(ReadFile(root, "/test/dest/a.txt")).IsEqualTo("abc");
    }

    [Test]
    public async Task MoveHandler_ModifiedDestination_WithIntactSource_RedoesOnConfirmedRetry()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/src/a.txt", "abc");
        WriteFile(root, "/test/dest/a.txt", "xyz12");

        var p = Payload("/test/src/a.txt", "/test/dest", isDirectory: false);
        var handler = new MoveRecoveryHandler(mount);
        var outcome = await handler.ReconcileAsync(Context(TaskType.Move, p,
            Item("a.txt", FileTaskExecutor.Stages.Completed, 3, 3)));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.NeedsConfirmation);
        await Assert.That(outcome.RetryWork).IsNotNull();
        await Assert.That(ReadFile(root, "/test/dest/a.txt")).IsEqualTo("xyz12");

        var ctx = NewContext(Item("a.txt", FileTaskExecutor.Stages.Completed, 3, 3));
        await outcome.RetryWork!(ctx, CancellationToken.None);

        await Assert.That(ReadFile(root, "/test/dest/a.txt")).IsEqualTo("abc");
        await Assert.That(root.FileExists(new UPath("/test/src/a.txt"))).IsFalse();
        await Assert.That(ctx.StageOf("a.txt")).IsEqualTo(FileTaskExecutor.Stages.Completed);
    }

    [Test]
    public async Task MoveHandler_CompletedDestinationMissing_WithIntactSource_RetriesWithoutConfirmation()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/src/a.txt", "abc");
        EnsureDir(root, new UPath("/test/dest"));

        var p = Payload("/test/src/a.txt", "/test/dest", isDirectory: false);
        var handler = new MoveRecoveryHandler(mount);
        var outcome = await handler.ReconcileAsync(Context(TaskType.Move, p,
            Item("a.txt", FileTaskExecutor.Stages.Completed, 3, 3)));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.Retry);
        var ctx = NewContext(Item("a.txt", FileTaskExecutor.Stages.Completed, 3, 3));
        await outcome.Work!(ctx, CancellationToken.None);

        await Assert.That(ReadFile(root, "/test/dest/a.txt")).IsEqualTo("abc");
        await Assert.That(root.FileExists(new UPath("/test/src/a.txt"))).IsFalse();
    }

    [Test]
    public async Task MoveHandler_CompletedSourceChanged_DoesNotOfferDeleteOrRetry()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/src/a.txt", "abcd");
        WriteFile(root, "/test/dest/a.txt", "abc");

        var p = Payload("/test/src/a.txt", "/test/dest", isDirectory: false);
        var handler = new MoveRecoveryHandler(mount);
        var outcome = await handler.ReconcileAsync(Context(TaskType.Move, p,
            Item("a.txt", FileTaskExecutor.Stages.Completed, 3, 3)));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.NeedsConfirmation);
        await Assert.That(outcome.RetryWork).IsNull();
        await Assert.That(outcome.DeleteSourceWork).IsNull();
        await Assert.That(root.FileExists(new UPath("/test/src/a.txt"))).IsTrue();
    }

    [Test]
    public async Task DeleteMovedSources_RefusesWhenSourceChanged()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/src/a.txt", "abcd");
        WriteFile(root, "/test/dest/a.txt", "abc");

        var p = Payload("/test/src/a.txt", "/test/dest", isDirectory: false);
        var ctx = NewContext(Item("a.txt", FileTaskExecutor.Stages.Moving, 3));

        var threw = false;
        try
        {
            await FileTaskExecutor.DeleteMovedSourcesAsync(mount, p, ctx, CancellationToken.None);
        }
        catch (InvalidOperationException ex)
        {
            threw = ex.Message.Contains("source file changed");
        }
        await Assert.That(threw).IsTrue();
        await Assert.That(root.FileExists(new UPath("/test/src/a.txt"))).IsTrue();
    }

    [Test]
    public async Task DeleteMovedSources_RequiresAllDestinationsVerified()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/src/a.txt", "abc");
        WriteFile(root, "/test/dest/src/a.txt", "abc");
        WriteFile(root, "/test/src/b.txt", "bbb");

        var p = Payload("/test/src", "/test/dest", isDirectory: true);
        var ctx = NewContext(
            Item("a.txt", FileTaskExecutor.Stages.Completed, 3, 3),
            Item("b.txt", FileTaskExecutor.Stages.Pending, 3));

        var threw = false;
        try
        {
            await FileTaskExecutor.DeleteMovedSourcesAsync(mount, p, ctx, CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }
        await Assert.That(threw).IsTrue();
        await Assert.That(root.FileExists(new UPath("/test/src/a.txt"))).IsTrue();
    }

    [Test]
    public async Task MoveHandler_UnrecordedSourceFile_AfterPartialCheckpoints_IsNotReportedCompleted()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/src/b.txt", "bb");
        WriteFile(root, "/test/dest/src/a.txt", "aa");

        var p = Payload("/test/src", "/test/dest", isDirectory: true);
        var handler = new MoveRecoveryHandler(mount);
        var outcome = await handler.ReconcileAsync(Context(TaskType.Move, p,
            Item("a.txt", FileTaskExecutor.Stages.Completed, 2, 2)));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.Retry);
        var ctx = NewContext(Item("a.txt", FileTaskExecutor.Stages.Completed, 2, 2));
        await outcome.Work!(ctx, CancellationToken.None);

        await Assert.That(ReadFile(root, "/test/dest/src/b.txt")).IsEqualTo("bb");
        await Assert.That(root.FileExists(new UPath("/test/src/b.txt"))).IsFalse();
        await Assert.That(ctx.StageOf("b.txt")).IsEqualTo(FileTaskExecutor.Stages.Completed);
    }

    [Test]
    public async Task MoveHandler_MissingSourceAndDestination_IsUnrecoverable()
    {
        var (mount, _) = Setup();
        var p = Payload("/test/src/a.txt", "/test/dest", isDirectory: false);
        var handler = new MoveRecoveryHandler(mount);
        var outcome = await handler.ReconcileAsync(Context(TaskType.Move, p,
            Item("a.txt", FileTaskExecutor.Stages.Pending, 2)));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.Unrecoverable);
        await Assert.That(outcome.Message).Contains("re-initiate");
    }

    [Test]
    public async Task MoveHandler_MovingWithVerifiedDestinationAndMissingSource_RecordsCompletedViaRetry()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/dest/a.txt", "abc");

        var p = Payload("/test/src/a.txt", "/test/dest", isDirectory: false);
        var handler = new MoveRecoveryHandler(mount);
        var outcome = await handler.ReconcileAsync(Context(TaskType.Move, p,
            Item("a.txt", FileTaskExecutor.Stages.Moving, 3)));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.Retry);
        var ctx = NewContext(Item("a.txt", FileTaskExecutor.Stages.Moving, 3));
        await outcome.Work!(ctx, CancellationToken.None);

        await Assert.That(ReadFile(root, "/test/dest/a.txt")).IsEqualTo("abc");
        await Assert.That(ctx.StageOf("a.txt")).IsEqualTo(FileTaskExecutor.Stages.Completed);
    }

    [Test]
    public async Task MoveHandler_PendingWithExistingDestination_NeedsConfirmation_AndRetryOverwrites()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/src/a.txt", "abc");
        WriteFile(root, "/test/dest/a.txt", "old");

        var p = Payload("/test/src/a.txt", "/test/dest", isDirectory: false);
        var handler = new MoveRecoveryHandler(mount);
        var outcome = await handler.ReconcileAsync(Context(TaskType.Move, p,
            Item("a.txt", FileTaskExecutor.Stages.Pending, 3)));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.NeedsConfirmation);
        await Assert.That(outcome.RetryWork).IsNotNull();
        await Assert.That(ReadFile(root, "/test/dest/a.txt")).IsEqualTo("old");

        var ctx = NewContext(Item("a.txt", FileTaskExecutor.Stages.Pending, 3));
        await outcome.RetryWork!(ctx, CancellationToken.None);

        await Assert.That(ReadFile(root, "/test/dest/a.txt")).IsEqualTo("abc");
        await Assert.That(root.FileExists(new UPath("/test/src/a.txt"))).IsFalse();
        await Assert.That(ctx.StageOf("a.txt")).IsEqualTo(FileTaskExecutor.Stages.Completed);
    }

    [Test]
    public async Task MoveHandler_SourceMissingDestinationPartial_IsAmbiguousWithoutRetry()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/dest/a.txt", "ab");

        var p = Payload("/test/src/a.txt", "/test/dest", isDirectory: false);
        var handler = new MoveRecoveryHandler(mount);
        var outcome = await handler.ReconcileAsync(Context(TaskType.Move, p,
            Item("a.txt", FileTaskExecutor.Stages.Moving, 3)));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.NeedsConfirmation);
        await Assert.That(outcome.RetryWork).IsNull();
        await Assert.That(outcome.DeleteSourceWork).IsNull();
        await Assert.That(ReadFile(root, "/test/dest/a.txt")).IsEqualTo("ab");
    }

    [Test]
    public async Task MoveDirectory_EmptyDirectories_AreMoved()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        EnsureDir(root, new UPath("/test/src/empty/nested"));

        await FileTaskExecutor.MoveAsync(mount, Payload("/test/src", "/test/dest", isDirectory: true),
            NewContext(), resume: false, forceOverwrite: false);

        await Assert.That(root.DirectoryExists(new UPath("/test/dest/src/empty/nested"))).IsTrue();
        await Assert.That(root.DirectoryExists(new UPath("/test/src"))).IsFalse();
    }

    [Test]
    public async Task MoveHandler_EmptyDirectory_RetriesStructureMove()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        EnsureDir(root, new UPath("/test/src/empty"));

        var p = Payload("/test/src", "/test/dest", isDirectory: true);
        var handler = new MoveRecoveryHandler(mount);
        var outcome = await handler.ReconcileAsync(Context(TaskType.Move, p));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.Retry);
        var ctx = NewContext();
        await outcome.Work!(ctx, CancellationToken.None);

        await Assert.That(root.DirectoryExists(new UPath("/test/dest/src/empty"))).IsTrue();
        await Assert.That(root.DirectoryExists(new UPath("/test/src"))).IsFalse();
    }

    [Test]
    public async Task MoveDirectory_AllCompletedWithSourcesPresent_DeleteSourceWorkDeletesAll()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/src/a.txt", "aa");
        WriteFile(root, "/test/src/b.txt", "bb");
        WriteFile(root, "/test/dest/src/a.txt", "aa");
        WriteFile(root, "/test/dest/src/b.txt", "bb");

        var p = Payload("/test/src", "/test/dest", isDirectory: true);
        var handler = new MoveRecoveryHandler(mount);
        var seed = new[]
        {
            Item("a.txt", FileTaskExecutor.Stages.Completed, 2, 2),
            Item("b.txt", FileTaskExecutor.Stages.Completed, 2, 2),
        };
        var outcome = await handler.ReconcileAsync(Context(TaskType.Move, p, seed));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.NeedsConfirmation);
        await Assert.That(outcome.RetryWork).IsNull();
        await Assert.That(outcome.DeleteSourceWork).IsNotNull();
        await Assert.That(root.FileExists(new UPath("/test/src/a.txt"))).IsTrue();

        var ctx = NewContext(seed);
        await outcome.DeleteSourceWork!(ctx, CancellationToken.None);

        await Assert.That(root.FileExists(new UPath("/test/src/a.txt"))).IsFalse();
        await Assert.That(root.FileExists(new UPath("/test/src/b.txt"))).IsFalse();
        await Assert.That(ReadFile(root, "/test/dest/src/a.txt")).IsEqualTo("aa");
    }

    [Test]
    public async Task MoveDirectory_CompletedWithOneSourceChanged_OffersNoDeleteSourceWork()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/src/a.txt", "xxx");
        WriteFile(root, "/test/src/b.txt", "bb");
        WriteFile(root, "/test/dest/src/a.txt", "aa");
        WriteFile(root, "/test/dest/src/b.txt", "bb");

        var p = Payload("/test/src", "/test/dest", isDirectory: true);
        var handler = new MoveRecoveryHandler(mount);
        var outcome = await handler.ReconcileAsync(Context(TaskType.Move, p,
            Item("a.txt", FileTaskExecutor.Stages.Completed, 2, 2),
            Item("b.txt", FileTaskExecutor.Stages.Completed, 2, 2)));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.NeedsConfirmation);
        await Assert.That(outcome.RetryWork).IsNull();
        await Assert.That(outcome.DeleteSourceWork).IsNull();
        await Assert.That(root.FileExists(new UPath("/test/src/b.txt"))).IsTrue();
    }

    [Test]
    public async Task MoveAsync_FreshDestinationExists_RequiresOverwriteFlag()
    {
        var (mount, _) = Setup();
        var root = mount.Root;
        WriteFile(root, "/test/src/a.txt", "new");
        WriteFile(root, "/test/dest/a.txt", "old");

        var threw = false;
        try
        {
            await FileTaskExecutor.MoveAsync(mount, Payload("/test/src/a.txt", "/test/dest", isDirectory: false),
                NewContext(), resume: false, forceOverwrite: false);
        }
        catch (IOException)
        {
            threw = true;
        }
        await Assert.That(threw).IsTrue();
        await Assert.That(ReadFile(root, "/test/dest/a.txt")).IsEqualTo("old");
        await Assert.That(root.FileExists(new UPath("/test/src/a.txt"))).IsTrue();

        await FileTaskExecutor.MoveAsync(mount,
            Payload("/test/src/a.txt", "/test/dest", isDirectory: false, overwrite: true),
            NewContext(), resume: false, forceOverwrite: false);

        await Assert.That(ReadFile(root, "/test/dest/a.txt")).IsEqualTo("new");
        await Assert.That(root.FileExists(new UPath("/test/src/a.txt"))).IsFalse();
    }

    // ------------------------------------------------------------------ fakes

    private sealed class FakeContext : ITaskContext
    {
        private readonly Dictionary<string, TaskItem> _items = new(StringComparer.Ordinal);

        public FakeContext(TaskType type, params TaskItem[] items)
        {
            Type = type;
            foreach (var item in items)
                _items[item.RelativePath] = Clone(item);
        }

        public string Id => "task-1";
        public TaskType Type { get; }

        public string? StageOf(string relativePath)
            => _items.TryGetValue(relativePath, out var item) ? item.Stage : null;

        public Task CheckpointAsync(
            string? externalId = null,
            string? payload = null,
            string? checkpoint = null,
            TaskRecoveryState? recovery = null,
            string? recoveryMessage = null) => Task.CompletedTask;

        public Task RecordItemAsync(
            string relativePath,
            string stage,
            long sourceSize,
            long? destinationSize = null,
            string? error = null,
            CancellationToken ct = default)
        {
            if (!_items.TryGetValue(relativePath, out var item))
            {
                item = new TaskItem { TaskId = Id, RelativePath = relativePath };
                _items[relativePath] = item;
            }
            item.Stage = stage;
            item.SourceSize = sourceSize;
            if (destinationSize.HasValue) item.DestinationSize = destinationSize.Value;
            item.Error = error;
            item.UpdatedAt = DateTimeOffset.UtcNow;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<TaskItem>> GetItemsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<TaskItem>>(
                _items.Values.Select(Clone).ToList());

        public void Report(TaskProgress value)
        {
        }

        private TaskItem Clone(TaskItem item) => new()
        {
            Id = item.Id,
            TaskId = item.TaskId,
            RelativePath = item.RelativePath,
            Stage = item.Stage,
            SourceSize = item.SourceSize,
            DestinationSize = item.DestinationSize,
            Error = item.Error,
            UpdatedAt = item.UpdatedAt,
        };
    }
}
