using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OpenList.Media.Endpoints;

internal enum NtfsRenameOutcome { RejectedBeforeRename, RenamedAndVerified, ReviewRequired, AlreadyConsumed }
internal sealed record NtfsRenameResult(NtfsRenameOutcome Outcome,bool NativeAttempted,int? NativeError,NativeSourceVersion? ResultVersion,int? NativeStatus=null);

// An internal, single-use primitive only. No HTTP route, worker or durable
// preparation receipt calls this. Authorization, root leases and durable
// execution/reconciliation must be provided by the later orchestration layer.
// Native no-replace and the opened source identity are kernel-bound.
// Link count, attributes, ACL and path state are observations, not an atomic
// condition of FileRenameInformation. A hard link or attribute write can
// occur despite share restrictions; never turn ambiguous postconditions
// into an automatic retry or a grant to activate this primitive.
internal sealed partial class NtfsRenameLease : IDisposable
{
    private const uint ReadAttributes=0x80, ListDirectory=1, Traverse=0x20, DeleteAccess=0x10000;
    private const uint ShareRead=1, ShareWrite=2, ShareDelete=4, Existing=3;
    private const uint OpenReparsePoint=0x00200000, BackupSemantics=0x02000000;
    private const uint DirectoryAttribute=0x10, ReparseAttribute=0x400;
    private const int FileRenameInformation=10, FileAttributeTagInfo=9, FileIdInfo=18, FileStandardInfo=1;
    private const int FileCaseSensitiveInformation=71, ErrorFileNotFound=2;
    private const int MaxSiblings=4096, MaxComponents=64;
    private static readonly UnicodeEncoding StrictUtf16=new(false,false,true);
    private sealed record DirectoryPin(string Path,SafeFileHandle Handle,FileIdentity Identity);
    private readonly object gate=new();
    private readonly List<DirectoryPin> directories;
    private readonly SafeFileHandle source;
    private readonly string oldPath,newPath,newName;
    private readonly NativeSourceVersion expected;
    private bool consumed,disposed;

    private NtfsRenameLease(List<DirectoryPin> directories,SafeFileHandle source,string oldPath,string newPath,string newName,NativeSourceVersion expected)
    {
        this.directories=directories;this.source=source;this.oldPath=oldPath;this.newPath=newPath;this.newName=newName;this.expected=expected;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag { public uint Attributes,Tag; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Standard { public long AllocationSize,EndOfFile; public uint Links; public byte DeletePending,Directory; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdentity
    {
        public ulong Volume,Low,High;
        public readonly bool Valid=>Volume!=0&&(Low|High)!=0;
        public readonly string VolumeText=>Volume.ToString("X16");
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { public IntPtr Status; public UIntPtr Information; }

    [DllImport("kernel32.dll",EntryPoint="CreateFileW",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern SafeFileHandle Open(string path,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",EntryPoint="GetFileInformationByHandleEx",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAttributes(SafeFileHandle handle,int kind,out AttributeTag info,uint length);
    [DllImport("kernel32.dll",EntryPoint="GetFileInformationByHandleEx",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIdentity(SafeFileHandle handle,int kind,out FileIdentity info,uint length);
    [DllImport("kernel32.dll",EntryPoint="GetFileInformationByHandleEx",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetStandard(SafeFileHandle handle,int kind,out Standard info,uint length);
    [DllImport("kernel32.dll",EntryPoint="GetFinalPathNameByHandleW",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern uint GetFinalPath(SafeFileHandle handle,StringBuilder path,uint chars,uint flags);
    [DllImport("ntdll.dll",EntryPoint="NtSetInformationFile",ExactSpelling=true)]
    private static extern int SetInformation(SafeFileHandle handle,out IoStatusBlock status,IntPtr info,uint length,int kind);
    [DllImport("ntdll.dll",EntryPoint="RtlNtStatusToDosError",ExactSpelling=true)]
    private static extern uint NtStatusToWin32(int status);
    [DllImport("ntdll.dll",EntryPoint="NtQueryInformationFile",ExactSpelling=true)]
    private static extern int QueryCase(SafeFileHandle file,out IoStatusBlock status,out uint flags,uint length,int kind);
    [DllImport("kernel32.dll",EntryPoint="GetDriveTypeW",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern uint GetDriveType(string root);

    private static bool Supported=>OperatingSystem.IsWindows()&&RuntimeInformation.ProcessArchitecture==Architecture.X64&&
        OperatingSystem.IsWindowsVersionAtLeast(10,0,17134);

    private static bool ValidComponent(string name)
    {
        if(name.Length is <1 or >240||name!=name.Trim()||name.EndsWith('.')||
            name.Any(c=>char.IsControl(c)||c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')||
            name is "." or "..")return false;
        var stem=name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if(stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"||
            stem.Length==4&&(stem.StartsWith("COM",StringComparison.Ordinal)||stem.StartsWith("LPT",StringComparison.Ordinal))&&
            ("123456789\u00b9\u00b2\u00b3".Contains(stem[3])))return false;
        try{StrictUtf16.GetByteCount(name);return true;}catch(EncoderFallbackException){return false;}
    }

    private static bool TryPaths(string path,string name,out string[] chain,out string target)
    {
        chain=[];target="";
        // Only literal absolute DOS paths on a local drive. No device/UNC,
        // stream, drive-relative, slash normalization or short-name aliases.
        if(path.Length is <5 or >4096||!char.IsAsciiLetter(path[0])||path[1]!=':'||path[2]!='\\'||
            path.Contains('/')||path!=Path.GetFullPath(path)||!ValidComponent(name)||
            !LibraryRootDraftEndpoints.AdditionalRenameNameValid(name))return false;
        var parts=path[3..].Split('\\');
        if(parts.Length is <2 or >MaxComponents||parts.Any(p=>!ValidComponent(p)))return false;
        var old=parts[^1];
        if(!LibraryRootDraftEndpoints.AdditionalRenameNameValid(old)||string.Equals(old,name,StringComparison.OrdinalIgnoreCase)||
            !string.Equals(Path.GetExtension(old),Path.GetExtension(name),StringComparison.OrdinalIgnoreCase))return false;
        var root=path[..3];
        if(GetDriveType(root)!=3)return false;
        var pins=new List<string>{root};var parent=root;
        foreach(var part in parts[..^1]){parent=Path.Combine(parent,part);pins.Add(parent);}
        chain=pins.ToArray();target=Path.Combine(parent,name);return target.Length<=4096;
    }

    private static SafeFileHandle OpenExisting(string path,uint access,uint share,bool directoryAllowed=true)=>
        Open(@"\\?\"+path,access,share,IntPtr.Zero,Existing,OpenReparsePoint|(directoryAllowed?BackupSemantics:0),IntPtr.Zero);

    private static bool ExactPath(SafeFileHandle handle,string expectedPath)
    {
        var sb=new StringBuilder(32768);uint n=GetFinalPath(handle,sb,(uint)sb.Capacity,0);
        if(n==0||n>=sb.Capacity)return false;
        var actual=sb.ToString();
        return actual.Length==expectedPath.Length+4&&actual.StartsWith(@"\\?\",StringComparison.Ordinal)&&
            char.ToUpperInvariant(actual[4])==char.ToUpperInvariant(expectedPath[0])&&
            actual.AsSpan(5).SequenceEqual(expectedPath.AsSpan(1));
    }

    private static FileIdentity? DirectoryIdentity(SafeFileHandle h,string path)
    {
        if(h.IsInvalid||h.IsClosed||!ExactPath(h,path)||
            !GetAttributes(h,FileAttributeTagInfo,out var a,(uint)Marshal.SizeOf<AttributeTag>())||
            (a.Attributes&DirectoryAttribute)==0||(a.Attributes&ReparseAttribute)!=0||
            !GetStandard(h,FileStandardInfo,out var s,(uint)Marshal.SizeOf<Standard>())||s.Directory==0||s.DeletePending!=0||
            !GetIdentity(h,FileIdInfo,out var id,(uint)Marshal.SizeOf<FileIdentity>())||!id.Valid||
            QueryCase(h,out var io,out uint flags,4,FileCaseSensitiveInformation)!=0||io.Information.ToUInt64()!=4||flags!=0)return null;
        return id;
    }

    private static bool Absent(string path)
    {
        using var candidate=OpenExisting(path,ReadAttributes,ShareRead|ShareWrite|ShareDelete);
        int error=Marshal.GetLastPInvokeError();
        // Only an actual name-not-found result is absence; denial, a missing
        // parent, a dangling reparse point and sharing violations are not.
        return candidate.IsInvalid&&error==ErrorFileNotFound;
    }

    private static bool DestinationClear(string parent,string oldName,string name,string target)
    {
        int count=0;bool found=false;
        foreach(var entry in Directory.EnumerateFileSystemEntries(parent))
        {
            if(++count>MaxSiblings)return false;
            var entryName=Path.GetFileName(entry);
            if(string.Equals(entryName,name,StringComparison.OrdinalIgnoreCase))return false;
            if(string.Equals(entryName,oldName,StringComparison.OrdinalIgnoreCase))
            {
                if(found||!string.Equals(entryName,oldName,StringComparison.Ordinal))return false;
                found=true;
            }
        }
        return found&&Absent(target);
    }

    private bool PinsCurrent()
    {
        foreach(var d in directories)
        {
            var now=DirectoryIdentity(d.Handle,d.Path);
            if(now==null||!now.Value.Equals(d.Identity)||now.Value.VolumeText!=expected.Volume)return false;
        }
        return true;
    }

    private static bool SourceCurrent(SafeFileHandle handle,string path,NativeSourceVersion version)=>
        ExactPath(handle,path)&&NativeSourceVersionReader.Capture(handle)==version;

    internal static NtfsRenameLease? TryAcquire(string physicalSource,string newName,NativeSourceVersion expected)
    {
        if(!Supported||expected==null||expected.Platform!="ntfs"||physicalSource==null||newName==null)return null;
        var pins=new List<DirectoryPin>();SafeFileHandle? file=null;bool transferred=false;
        try
        {
            if(!TryPaths(physicalSource,newName,out var chain,out var target))return null;
            // Hold each ancestor against rename/deletion, validating each
            // exact path and rejecting junctions/reparse and case-sensitive
            // directories before opening its child. The source's single
            // link and version must match the previously approved identity.
            foreach(var directory in chain)
            {
                var handle=OpenExisting(directory,ReadAttributes|ListDirectory|Traverse,ShareRead|ShareWrite);
                bool pinned=false;
                try
                {
                    var id=DirectoryIdentity(handle,directory);
                    if(id==null||id.Value.VolumeText!=expected.Volume)return null;
                    pins.Add(new(directory,handle,id.Value));pinned=true;
                }
                finally{if(!pinned)handle.Dispose();}
            }
            file=OpenExisting(physicalSource,ReadAttributes|DeleteAccess,ShareRead,directoryAllowed:false);
            if(file.IsInvalid||!SourceCurrent(file,physicalSource,expected)||
                !DestinationClear(chain[^1],Path.GetFileName(physicalSource),newName,target))return null;
            var result=new NtfsRenameLease(pins,file,physicalSource,target,newName,expected);
            if(!result.PinsCurrent()||!SourceCurrent(file,physicalSource,expected))return null;
            transferred=true;return result;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or EntryPointNotFoundException)
        {return null;}
        finally
        {
            if(!transferred){file?.Dispose();for(int i=pins.Count-1;i>=0;i--)pins[i].Handle.Dispose();}
        }
    }

    private static bool SameObject(NativeSourceVersion v,NativeSourceVersion old)=>
        v.Platform==old.Platform&&v.Volume==old.Volume&&v.FileId==old.FileId&&v.Size==old.Size&&
        v.Write==old.Write&&v.WriteFraction==old.WriteFraction;

    // Native FILE_RENAME_INFORMATION x64: ReplaceIfExists/flags at 0,
    // RootDirectory at 8, byte length at 16, inline UTF-16 at 20.
    // The documented same-directory form uses a NULL RootDirectory and
    // only a basename. The source's actual parent and every ancestor
    // remain pinned; there is no absolute-path or CWD reinterpretation.
    // This is one native invocation, never a fallback/retry.
    private bool RenameByHandle(out int error,out int nativeStatus)
    {
        var bytes=StrictUtf16.GetBytes(newName);
        int size=checked(24+bytes.Length+2);
        IntPtr buffer=Marshal.AllocHGlobal(size);
        try
        {
            Marshal.Copy(new byte[size],0,buffer,size);
            Marshal.WriteInt32(buffer,16,bytes.Length);
            Marshal.Copy(bytes,0,IntPtr.Add(buffer,20),bytes.Length);
            int status=SetInformation(source,out var io,buffer,(uint)size,FileRenameInformation);
            // Do not treat STATUS_PENDING or an informational status as
            // success. A native attempt with no exact completion proof is
            // review-required and cannot be repeated by this lease.
            int completion=unchecked((int)io.Status.ToInt64());
            nativeStatus=status==0?completion:status;
            bool ok=status==0&&completion==0;
            error=ok?0:unchecked((int)NtStatusToWin32(nativeStatus));
            return ok;
        }
        finally{Marshal.FreeHGlobal(buffer);}
    }

    internal NtfsRenameResult Execute()
    {
        lock(gate)
        {
            if(disposed||consumed)return new(NtfsRenameOutcome.AlreadyConsumed,false,null,null);
            consumed=true;bool attempted=false;
            try
            {
                if(!PinsCurrent()||!SourceCurrent(source,oldPath,expected))
                    return new(NtfsRenameOutcome.RejectedBeforeRename,false,null,null);
                // Deliberately rely on the kernel no-replace check here, not
                // an earlier destination-exists probe. An intervening target
                // creation must not be overwritten. All native failures are
                // conservative review results and this lease cannot retry.
                attempted=true;
                if(!RenameByHandle(out var error,out var status))
                    return new(NtfsRenameOutcome.ReviewRequired,true,error,null,status);
                var after=NativeSourceVersionReader.Capture(source);
                if(after==null||!SameObject(after,expected)||!ExactPath(source,newPath)||!PinsCurrent()||!Absent(oldPath))
                    return new(NtfsRenameOutcome.ReviewRequired,true,null,null,status);
                using var check=OpenExisting(newPath,ReadAttributes,ShareRead|ShareWrite|ShareDelete);
                if(check.IsInvalid||!SourceCurrent(check,newPath,after))
                    return new(NtfsRenameOutcome.ReviewRequired,true,null,null,status);
                return new(NtfsRenameOutcome.RenamedAndVerified,true,0,after,status);
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or EntryPointNotFoundException)
            {return new(attempted?NtfsRenameOutcome.ReviewRequired:NtfsRenameOutcome.RejectedBeforeRename,attempted,null,null);}
        }
    }

    public void Dispose()
    {
        lock(gate)
        {
            if(disposed)return;disposed=true;source.Dispose();
            for(int i=directories.Count-1;i>=0;i--)directories[i].Handle.Dispose();
        }
    }
}
