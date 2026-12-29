using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace OpenList.Media.Services;

// Lock the entire directory chain against renames, then operate on the verified file handle.
// Only local NTFS. Reparse points, hydrated placeholders and multiple links are never eligible.
internal sealed class WindowsCopy : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Info
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out Info info);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, byte[] data, uint length);

    private readonly List<SafeFileHandle> handles = [];
    private SafeFileHandle File => handles[^1];
    internal string Identity { get; private set; } = "";
    internal string Fingerprint { get; private set; } = "";

    internal static WindowsCopy Open(string path, long size, bool delete, bool directory = false)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(path) || path.Length < 4 ||
            !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != (char)92 || path[3..].Contains(':'))
            throw new IOException();
        var drive = new DriveInfo(path[..3]);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS") throw new IOException();
        var copy = new WindowsCopy();
        try
        {
            var current = path[..3];
            foreach (var part in path[3..].Split(Path.DirectorySeparatorChar))
            {
                if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')) throw new IOException();
                current = Path.Combine(current, part);
                var folder = directory || current != path;
                var handle = CreateFileW(current, folder ? 0x80u : delete ? 0x80010000u : 0x80000000u,
                    folder ? 3u : 1u, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                copy.handles.Add(handle);
                if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
                    (info.Attributes & (0x400 | 0x1000 | 0x40000 | 0x400000)) != 0 ||
                    ((info.Attributes & 16) != 0) != folder) throw new IOException();
                if (folder) continue;
                if (info.Links != 1 || size <= 0 || RandomAccess.GetLength(handle) != size) throw new IOException();
                copy.Identity = $"{info.Volume}-{info.IndexHigh}-{info.IndexLow}";
                copy.Fingerprint = $"{copy.Identity}-{info.WriteHigh}-{info.WriteLow}-{size}";
            }
            if (!directory && copy.Identity == "") throw new IOException();
            return copy;
        }
        catch { copy.Dispose(); throw; }
    }

    internal string Hash(CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bytes = new byte[256 * 1024];
        long offset = 0;
        while (offset < RandomAccess.GetLength(File))
        {
            ct.ThrowIfCancellationRequested();
            var n = RandomAccess.Read(File, bytes, offset);
            if (n == 0) throw new IOException();
            hash.AppendData(bytes, 0, n);
            offset += n;
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal void Remove(string? destination)
    {
        // FileDispositionInfo or FileRenameInfo, ReplaceIfExists remains false.
        if (destination == null)
        {
            if (!SetFileInformationByHandle(File, 4, [1,0,0,0], 4)) throw new IOException();
            return;
        }
        var name = Encoding.Unicode.GetBytes(destination);
        var lengthOffset = IntPtr.Size * 2;
        var data = new byte[lengthOffset + 4 + name.Length + 2];
        BitConverter.GetBytes(name.Length).CopyTo(data, lengthOffset);
        name.CopyTo(data, lengthOffset + 4);
        if (!SetFileInformationByHandle(File, 3, data, (uint)data.Length)) throw new IOException();
    }

    public void Dispose()
    {
        for (var i = handles.Count - 1; i >= 0; i--) handles[i].Dispose();
    }
}
