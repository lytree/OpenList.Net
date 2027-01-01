using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OpenList.Plugin.Hosting;

// An out-of-band pin from an explicitly provisioned, empty fixture root.
// Never discover/adopt an existing pin from the data root itself.
internal sealed record PluginRootFenceAnchor(string Path, string RootId, string LockId, string Nonce);

// Cooperative, single-root, OS-handle-backed prototype. Not a storage sandbox,
// production startup/recovery feature, database fence, or backup permission.
internal sealed class PluginRootFence : IDisposable
{
    private const string FenceName = ".openlist-root-fence-v1";
    private readonly object _sync = new();
    private readonly PluginRootFenceAnchor _anchor;
    private SafeFileHandle? _directory;
    private FileStream? _journal;
    private bool _running;
    private int _generation;
    private PluginRootFence(PluginRootFenceAnchor anchor, SafeFileHandle directory, FileStream journal)
    {
        _anchor = anchor; _directory = directory; _journal = journal;
    }

    internal bool CanSealBackup => false;
    internal int Generation { get { lock (_sync) return _generation; } }

    // Explicit provision is fixture-only; no auto-migration, no replacement,
    // and no reading any pre-existing plugin payload.
    internal static PluginRootFenceAnchor ProvisionEmptyFixture(string path)
    {
        path = Canonical(path);
        using var directory = OpenDirectory(path, out var rootId);
        if (Directory.EnumerateFileSystemEntries(path).Any()) throw Denied();
        using var file = OpenJournal(directory, path, true, out var lockId);
        var anchor = new PluginRootFenceAnchor(path, rootId, lockId, Guid.NewGuid().ToString("N"));
        Write(file, Header(anchor));
        ValidateRoot(path, rootId);
        ValidateJournal(directory, file, anchor);
        var entries = Directory.EnumerateFileSystemEntries(path).ToArray();
        if (entries.Length != 1 || !PathEquals(entries[0], Path.Combine(path, FenceName))) throw Denied();
        return anchor;
    }

    internal static async Task<PluginRootFence> AcquireForFixtureAsync(PluginRootFenceAnchor anchor,
        string configuredRoot, TimeSpan timeout, CancellationToken ct = default)
    {
        if (timeout < TimeSpan.Zero || timeout > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        var path = Canonical(configuredRoot);
        if (!PathEquals(path, anchor.Path) || !Guid.TryParseExact(anchor.Nonce, "N", out _)) throw Denied();
        var watch = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            SafeFileHandle? directory = null;
            FileStream? journal = null;
            try
            {
                directory = OpenDirectory(path, out var rootId);
                if (rootId != anchor.RootId) throw Denied();
                journal = OpenJournal(directory, path, false, out var lockId);
                if (lockId != anchor.LockId) throw Denied();
                ValidateRoot(path, rootId);
                ValidateJournal(directory, journal, anchor);
                // Only pristine, pinned genesis may claim startup. Running
                // (even after graceful handle close), maintenance or partial
                // journal is never a permission to revive/replay anything.
                var header = Header(anchor);
                if (journal.Length != header.Length) throw Denied();
                var actual = new byte[header.Length];
                journal.ReadExactly(actual);
                if (!CryptographicOperations.FixedTimeEquals(actual, header)) throw Denied();
                ct.ThrowIfCancellationRequested();
                Write(journal, Record(1, "running", header));
                ValidateRoot(path, rootId);
                ValidateJournal(directory, journal, anchor);
                var lease = new PluginRootFence(anchor, directory, journal)
                    { _running = true, _generation = 1 };
                directory = null; journal = null;
                return lease;
            }
            catch (FenceBusyException)
            {
                if (watch.Elapsed >= timeout) throw Denied();
            }
            finally { journal?.Dispose(); directory?.Dispose(); }
            var left = timeout - watch.Elapsed;
            if (left <= TimeSpan.Zero) throw Denied();
            await Task.Delay(left < TimeSpan.FromMilliseconds(25) ? left : TimeSpan.FromMilliseconds(25), ct);
        }
    }

    // One-way process-local admission close with durable intent. It does not
    // assert the outstanding stores, writers, DB or old calls have drained.
    internal void BeginMaintenance()
    {
        lock (_sync)
        {
            RequireRunningChecked(_anchor.Path);
            _running = false; // failure remains closed, never undo intent
            Write(_journal!, Record(2, "maintenance", Record(1, "running", Header(_anchor))));
            _generation = 2;
        }
    }

    internal void RequireRunning(string path)
    {
        lock (_sync) RequireRunningChecked(path);
    }
    private void RequireRunningChecked(string path)
    {
        try { RequireRunningCore(path); }
        catch { _running = false; throw; }
    }
    private void RequireRunningCore(string path)
    {
        if (!_running || _generation != 1 || _directory is null || _journal is null ||
            !PathEquals(Canonical(path), _anchor.Path)) throw Denied();
        ValidateRoot(_anchor.Path, _anchor.RootId);
        ValidateJournal(_directory, _journal, _anchor);
        // Never perform filesystem mutation through this token if its pinned
        // file handle or durable running record is no longer exact.
        var header = Header(_anchor);
        var running = Record(1, "running", header);
        if (_journal.Length != header.Length + running.Length) throw Denied();
        _journal.Position = 0;
        var observed = new byte[header.Length + running.Length];
        _journal.ReadExactly(observed);
        if (!observed.AsSpan(0, header.Length).SequenceEqual(header) ||
            !observed.AsSpan(header.Length).SequenceEqual(running)) throw Denied();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _running = false;
            try { _journal?.Dispose(); }
            finally { _journal = null; _directory?.Dispose(); _directory = null; }
        }
        // No clean/reopen marker: a cooperative handle cannot prove the
        // rest of the host stopped. Reconciliation is deliberately absent.
    }

    private static byte[] Header(PluginRootFenceAnchor a) =>
        Encoding.ASCII.GetBytes($"openlist-root-fence-v1|{a.RootId}|{a.LockId}|{a.Nonce}\n");
    private static byte[] Record(int generation, string state, byte[] previous) =>
        Encoding.ASCII.GetBytes($"{generation}|{state}|{Convert.ToHexString(SHA256.HashData(previous))}\n");
    private static void Write(FileStream stream, byte[] bytes)
    {
        stream.Seek(0, SeekOrigin.End);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private static bool PathEquals(string a, string b) => string.Equals(a, b,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    private static string Canonical(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw Denied();
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!PathEquals(Path.TrimEndingDirectorySeparator(path), full)) throw Denied();
        if (OperatingSystem.IsWindows() && (full.Length < 4 || full[1] != ':' || full[2] != '\\')) throw Denied();
        if (PathEquals(full, Path.GetPathRoot(full) ?? "")) throw Denied();
        for (DirectoryInfo? current = new(full); current is not null; current = current.Parent)
        {
            if (!current.Exists || (current.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw Denied();
        }
        return full;
    }

    private static void ValidateRoot(string path, string expected)
    {
        if (!PathEquals(Canonical(path), path)) throw Denied();
        using var checkedRoot = OpenDirectory(path, out var id);
        if (id != expected) throw Denied();
    }
    private static void ValidateJournal(SafeFileHandle directory, FileStream journal, PluginRootFenceAnchor anchor)
    {
        if (NativeId(journal.SafeFileHandle, false, Path.Combine(anchor.Path, FenceName)) != anchor.LockId)
            throw Denied();
        if (OperatingSystem.IsLinux())
        {
            // Unlike Windows sharing, Linux advisory flock alone cannot
            // prevent an uncooperative unlink/rename. Check the relative
            // directory entry still points to the very same pinned inode.
            if (Statx(directory, FenceName, 0x100, 0x1105, out var x) != 0 ||
                (x.Mask & 0x1105) != 0x1105 || (x.Mode & 0xf000) != 0x8000 || x.Links != 1 ||
                LinuxId(x) != anchor.LockId) throw Denied();
        }
    }

    private static SafeFileHandle OpenDirectory(string path, out string id)
    {
        SafeFileHandle handle;
        if (OperatingSystem.IsWindows())
            handle = CreateFile(path, 0x80, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        else if (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64)
            handle = new SafeFileHandle((IntPtr)Open(path, 0xB0000, 0), true); // O_DIRECTORY|O_NOFOLLOW|O_CLOEXEC
        else throw Denied();
        try
        {
            if (handle.IsInvalid) throw Denied();
            id = NativeId(handle, true, path);
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }
    private static FileStream OpenJournal(SafeFileHandle directory, string path, bool create, out string id)
    {
        var full = Path.Combine(path, FenceName);
        SafeFileHandle handle;
        if (OperatingSystem.IsWindows())
        {
            handle = CreateFile(full, 0xC0000000, 0, IntPtr.Zero, create ? 1u : 3u, 0x00200000, IntPtr.Zero);
            var err = Marshal.GetLastPInvokeError();
            if (handle.IsInvalid && err is 32 or 33)
            { handle.Dispose(); throw new FenceBusyException(); }
        }
        else
        {
            var flags = 0xA0002 | (create ? 0xC0 : 0); // O_RDWR|O_NOFOLLOW|O_CLOEXEC (+ O_CREAT|O_EXCL)
            var fd = OpenAt(directory, FenceName, flags, 0x180); // 0600
            handle = new SafeFileHandle((IntPtr)fd, true);
            if (!handle.IsInvalid && Flock(handle, 6) != 0) // LOCK_EX|LOCK_NB
            {
                var err = Marshal.GetLastPInvokeError(); handle.Dispose();
                if (err == 11) throw new FenceBusyException();
                throw Denied();
            }
        }
        try
        {
            if (handle.IsInvalid) throw Denied();
            id = NativeId(handle, false, full);
            return new FileStream(handle, FileAccess.ReadWrite);
        }
        catch { handle.Dispose(); throw; }
    }

    private static string NativeId(SafeFileHandle h, bool directory, string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var final = new StringBuilder(32768);
            var chars = GetFinal(h, final, (uint)final.Capacity, 0);
            if (chars == 0 || chars >= final.Capacity ||
                !final.ToString().StartsWith(@"\\?\", StringComparison.Ordinal) ||
                !PathEquals(final.ToString()[4..], path) ||
                GetDriveType(Path.GetPathRoot(path)!) != 3) throw Denied();
            var fs = new StringBuilder(32);
            if (!GetVolume(h, null, 0, out _, out _, out _, fs, (uint)fs.Capacity) ||
                !fs.ToString().Equals("NTFS", StringComparison.OrdinalIgnoreCase) ||
                !GetInfo(h, out var info) || (info.Attributes & 0x400) != 0 ||
                ((info.Attributes & 0x10) != 0) != directory ||
                (!directory && info.Links != 1) || info.Volume == 0 ||
                (info.IndexHigh | info.IndexLow) == 0) throw Denied();
            return $"ntfs:{info.Volume:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}";
        }
        if (Fstatfs(h, out var fsx) != 0 || fsx.Magic != 0xef53 ||
            Statx(h, "", 0x1100, 0x1105, out var x) != 0 || (x.Mask & 0x1105) != 0x1105 ||
            (x.Mode & 0xf000) != (directory ? 0x4000 : 0x8000) ||
            (!directory && x.Links != 1) || x.Inode == 0 || x.MountId == 0) throw Denied();
        // The native mount and inode pin intentionally fail on unsupported
        // filesystems, remounts, replaced roots and bind-mount alias paths.
        return LinuxId(x);
    }
    private static string LinuxId(LinuxStatx x) =>
        $"ext:{x.DevMajor:X8}:{x.DevMinor:X8}:{x.MountId:X16}:{x.Inode:X16}";

    private static PluginHostException Denied() => new(PluginHostErrorCode.Unavailable,
        "Pinned cooperative root lease is not available; activation and recovery are denied.");
    private sealed class FenceBusyException : Exception { }
    [StructLayout(LayoutKind.Sequential)]
    private struct WinInfo
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint DevMajor;
        [FieldOffset(140)] public uint DevMinor;
        [FieldOffset(144)] public ulong MountId;
    }
    [StructLayout(LayoutKind.Explicit, Size = 120)]
    private struct LinuxStatFs { [FieldOffset(0)] public long Magic; }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint sharing, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinal(SafeFileHandle handle, StringBuilder result, uint length, uint flags);
    [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveType(string path);
    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolume(SafeFileHandle file, StringBuilder? volume, uint volumeLength,
        out uint serial, out uint maxComponent, out uint flags, StringBuilder fs, uint fsLength);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetInfo(SafeFileHandle h, out WinInfo info);
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mode);
    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(SafeFileHandle dir, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mode);
    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(SafeFileHandle h, int operation);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(SafeFileHandle h, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out LinuxStatx result);
    [DllImport("libc", EntryPoint = "fstatfs", SetLastError = true)]
    private static extern int Fstatfs(SafeFileHandle h, out LinuxStatFs result);
}
