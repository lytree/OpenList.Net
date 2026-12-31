using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenList.Media.Endpoints;

internal sealed record NativeSourceVersion(string Platform,string Volume,string FileId,long Size,long Change,long ChangeFraction,long Write,long WriteFraction);

internal static class NativeSourceVersionReader
{
    // Handle-derived version, not a cryptographic content proof. Callers still
    // take a full hash before producing an immutable snapshot, validate
    // current publication/ACL, and reject unsupported or aliased paths.
    internal static NativeSourceVersion? Capture(SafeFileHandle handle)
    {
        if(handle.IsInvalid||handle.IsClosed)return null;
        try
        {
            if(OperatingSystem.IsWindows())return Windows(handle);
            if(OperatingSystem.IsLinux())return Linux(handle);
            return null;
        }
        catch(Exception ex) when(ex is not OutOfMemoryException){return null;}
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasic
    {
        public long CreationTime,LastAccessTime,LastWriteTime,ChangeTime;
        public uint Attributes;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandard
    {
        public long AllocationSize,EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending,Directory;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileId
    {
        public ulong VolumeSerial,Low,High;
    }
    [DllImport("kernel32.dll",EntryPoint="GetFileInformationByHandleEx",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBasic(SafeFileHandle file,int kind,out FileBasic info,uint size);
    [DllImport("kernel32.dll",EntryPoint="GetFileInformationByHandleEx",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetStandard(SafeFileHandle file,int kind,out FileStandard info,uint size);
    [DllImport("kernel32.dll",EntryPoint="GetFileInformationByHandleEx",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetId(SafeFileHandle file,int kind,out FileId info,uint size);
    [DllImport("kernel32.dll",EntryPoint="GetVolumeInformationByHandleW",SetLastError=true,CharSet=CharSet.Unicode)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolume(SafeFileHandle file,System.Text.StringBuilder? volume,uint volumeLength,
        out uint serial,out uint maxComponent,out uint flags,System.Text.StringBuilder fs,uint fsLength);

    [DllImport("kernel32.dll",EntryPoint="GetFinalPathNameByHandleW",SetLastError=true,CharSet=CharSet.Unicode)]
    private static extern uint GetFinalPath(SafeFileHandle file,System.Text.StringBuilder result,uint length,uint flags);
    [DllImport("kernel32.dll",EntryPoint="GetDriveTypeW",CharSet=CharSet.Unicode)]
    private static extern uint GetDriveType(string root);

    private static NativeSourceVersion? Windows(SafeFileHandle file)
    {
        // Fixed local NTFS only. A mapped/UNC/network drive is not an
        // independently proven local file-version contract.
        var finalPath=new System.Text.StringBuilder(32768);
        uint chars=GetFinalPath(file,finalPath,(uint)finalPath.Capacity,0);
        if(chars==0||chars>=finalPath.Capacity)return null;
        var path=finalPath.ToString();
        if(path.Length<7||!path.StartsWith(@"\\?\",StringComparison.Ordinal)||
            !char.IsAsciiLetter(path[4])||path[5]!=':'||path[6]!='\\'||
            GetDriveType(path.Substring(4,3))!=3)return null;
        var fs=new System.Text.StringBuilder(32);
        if(!GetVolume(file,null,0,out _,out _,out _,fs,(uint)fs.Capacity)||!fs.ToString().Equals("NTFS",StringComparison.OrdinalIgnoreCase))return null;
        if(!GetBasic(file,0,out var basic,(uint)Marshal.SizeOf<FileBasic>())||
            !GetStandard(file,1,out var standard,(uint)Marshal.SizeOf<FileStandard>())||
            !GetId(file,18,out var id,(uint)Marshal.SizeOf<FileId>()))return null;
        const uint ReparseOrDirectory=0x410;
        if((basic.Attributes&ReparseOrDirectory)!=0||standard.Directory!=0||standard.DeletePending!=0||standard.NumberOfLinks!=1||
            standard.EndOfFile<=0||basic.ChangeTime<=0||basic.LastWriteTime<=0||id.VolumeSerial==0||(id.Low|id.High)==0)return null;
        return new("ntfs",id.VolumeSerial.ToString("X16"),id.High.ToString("X16")+id.Low.ToString("X16"),
            standard.EndOfFile,basic.ChangeTime,0,basic.LastWriteTime,0);
    }

    // linux/stat.h statx stable UAPI (256 bytes). Use only returned required
    // fields, reject other kernel/remote/unsupported filesystem contracts.
    [StructLayout(LayoutKind.Explicit,Size=256)]
    private struct Statx
    {
        [FieldOffset(0)]public uint Mask;
        [FieldOffset(16)]public uint Links;
        [FieldOffset(28)]public ushort Mode;
        [FieldOffset(32)]public ulong Inode;
        [FieldOffset(40)]public ulong Size;
        [FieldOffset(96)]public long ChangeSeconds;
        [FieldOffset(104)]public uint ChangeNanos;
        [FieldOffset(112)]public long WriteSeconds;
        [FieldOffset(120)]public uint WriteNanos;
        [FieldOffset(136)]public uint DevMajor;
        [FieldOffset(140)]public uint DevMinor;
        [FieldOffset(144)]public ulong MountId;
    }
    [StructLayout(LayoutKind.Explicit,Size=120)]
    private struct StatFs64
    {
        [FieldOffset(0)]public long Magic;
    }
    [DllImport("libc",EntryPoint="statx",SetLastError=true)]
    private static extern int StatxNative(int fd,[MarshalAs(UnmanagedType.LPUTF8Str)]string pathname,int flags,uint mask,out Statx data);
    [DllImport("libc",EntryPoint="fstatfs",SetLastError=true)]
    private static extern int StatFsNative(int fd,out StatFs64 data);

    private static NativeSourceVersion? Linux(SafeFileHandle handle)
    {
        // Fixed Linux 64-bit ABI for fstatfs; unsupported arch fails closed.
        if(IntPtr.Size!=8||RuntimeInformation.ProcessArchitecture!=Architecture.X64)return null;
        bool held=false;
        try
        {
            handle.DangerousAddRef(ref held);int fd=handle.DangerousGetHandle().ToInt32();
            const uint mask=0x13c5; // type,nlink,mtime,ctime,ino,size,mnt_id
            if(StatFsNative(fd,out var fs)!=0||fs.Magic!=0xef53||
                StatxNative(fd,"",0x1100,mask,out var x)!=0||(x.Mask&mask)!=mask)return null;
            if((x.Mode&0xf000)!=0x8000||x.Links!=1||x.Inode==0||x.Size is 0 or >long.MaxValue||
                x.ChangeSeconds<=0||x.WriteSeconds<=0||x.ChangeNanos>=1_000_000_000||x.WriteNanos>=1_000_000_000||x.MountId==0)return null;
            return new("ext", $"{x.DevMajor:X8}:{x.DevMinor:X8}:{x.MountId:X16}",x.Inode.ToString("X16"),
                (long)x.Size,x.ChangeSeconds,x.ChangeNanos,x.WriteSeconds,x.WriteNanos);
        }
        finally{if(held)handle.DangerousRelease();}
    }
}
