using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace OpenList.Media.Endpoints;

internal enum NtfsLandingOutcome { RejectedBeforeNative, ReviewRequired, LandedAndVerified, AlreadyConsumed }
internal sealed record NtfsLandingResult(NtfsLandingOutcome Outcome,bool CreateAttempted,bool RenameAttempted,
    NativeSourceVersion? Native,string? Sha256,int? NativeStatus);

internal sealed partial class NtfsRenameLease
{
    // Unbound single-use primitive. Never call from an HTTP route or worker without durable
    // preceding attempt evidence and current authority/ownership/root/ACL guarantees.
    // The private part must remain a non-video name on the exact target directory. No
    // fallback path-based copy, automatic deletion, repeat or canonical association.
    internal sealed class LandingLease : IDisposable
    {
        private const uint ReadData=1,WriteData=2,WriteAttributes=0x100,Synchronize=0x100000;
        private const uint HiddenFile=2,NormalFile=0x80,FileCreate=2,FileCreated=2;
        private const uint SyncNonAlert=0x20,NonDirectory=0x40,ObjCaseInsensitive=0x40,ObjDontReparse=0x1000;
        private readonly object mutex=new();
        private readonly List<DirectoryPin> pins;
        private readonly string partPath,targetPath,partName,targetName;
        private bool consumed,disposed;
        internal string StageName=>partName;
        private LandingLease(List<DirectoryPin> pins,string partPath,string targetPath,string partName,string targetName)
        {this.pins=pins;this.partPath=partPath;this.targetPath=targetPath;this.partName=partName;this.targetName=targetName;}
        [StructLayout(LayoutKind.Sequential)] private struct NativeUnicodeString{public ushort Length,MaximumLength;public IntPtr Buffer;}
        [StructLayout(LayoutKind.Sequential)] private struct NativeObjectAttributes
        {public uint Length;public IntPtr RootDirectory,ObjectName;public uint Attributes;public IntPtr SecurityDescriptor,SecurityQualityOfService;}
        [StructLayout(LayoutKind.Sequential)] private struct NativeBasicInfo
        {public long CreationTime,LastAccessTime,LastWriteTime,ChangeTime;public uint FileAttributes;}
        [DllImport("ntdll.dll",EntryPoint="NtCreateFile",ExactSpelling=true)]
        private static extern int CreateRelative(out SafeFileHandle handle,uint desiredAccess,ref NativeObjectAttributes attributes,
            out IoStatusBlock status,IntPtr length,uint fileAttributes,uint share,uint createDisposition,uint options,IntPtr ea,uint eaLength);
        [DllImport("kernel32.dll",EntryPoint="SetFileInformationByHandle",SetLastError=true)]
        [return:MarshalAs(UnmanagedType.Bool)] private static extern bool SetBasic(SafeFileHandle handle,int kind,ref NativeBasicInfo info,uint size);

        internal static LandingLease? TryAcquire(string physicalDirectory,string targetName,Guid attempt)
        {
            if(!Supported||attempt==Guid.Empty||physicalDirectory==null||targetName==null||physicalDirectory.Length is <4 or >3900||!ValidComponent(targetName)||
                !OpenList.Media.Services.MediaNaming.IsVideoFile(targetName)||physicalDirectory.Contains('/')||
                !char.IsAsciiLetter(physicalDirectory[0])||physicalDirectory[1]!=':'||physicalDirectory[2]!='\\' )return null;
            var pins=new List<DirectoryPin>();bool transferred=false;
            try
            {
                // Use the existing rename primitive's exact DOS path checks for the
                // isolated target parent. Reject all alias/reparse components.
                if(physicalDirectory!=Path.GetFullPath(physicalDirectory))return null;
                var parts=physicalDirectory[3..].Split('\\');if(parts.Length is <1 or >MaxComponents||parts.Any(p=>!ValidComponent(p)))return null;
                var root=physicalDirectory[..3];if(GetDriveType(root)!=3||!new DriveInfo(root).DriveFormat.Equals("NTFS",StringComparison.OrdinalIgnoreCase))return null;
                var dir=root;var chain=new List<string>{root};foreach(var part in parts){dir=Path.Combine(dir,part);chain.Add(dir);}
                foreach(var path in chain)
                {
                    var h=OpenExisting(path,ReadAttributes|ListDirectory|Traverse,ShareRead|ShareWrite);bool added=false;
                    try
                    {
                        var id=DirectoryIdentity(h,path);if(id==null||pins.Count>0&&id.Value.Volume!=pins[0].Identity.Volume)return null;
                        pins.Add(new(path,h,id.Value));added=true;
                    }
                    finally{if(!added)h.Dispose();}
                }
                var partName="ol-landing-"+attempt.ToString("N")+".olpart";
                var lease=new LandingLease(pins,Path.Combine(dir,partName),Path.Combine(dir,targetName),partName,targetName);
                if(!lease.PinsCurrent()||!Absent(lease.partPath)||!Absent(lease.targetPath))return null;
                transferred=true;return lease;
            }
            catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or EntryPointNotFoundException){return null;}
            finally{if(!transferred)for(int i=pins.Count-1;i>=0;i--)pins[i].Handle.Dispose();}
        }
        private bool PinsCurrent()=>pins.All(d=>DirectoryIdentity(d.Handle,d.Path) is {} actual&&actual.Equals(d.Identity));
        private bool CreatePart(out SafeFileHandle file,out int nativeStatus)
        {
            var text=Marshal.StringToHGlobalUni(partName);var unicode=Marshal.AllocHGlobal(Marshal.SizeOf<NativeUnicodeString>());
            try
            {
                var n=new NativeUnicodeString{Length=checked((ushort)StrictUtf16.GetByteCount(partName)),MaximumLength=checked((ushort)(StrictUtf16.GetByteCount(partName)+2)),Buffer=text};
                Marshal.StructureToPtr(n,unicode,false);
                var attr=new NativeObjectAttributes{Length=(uint)Marshal.SizeOf<NativeObjectAttributes>(),RootDirectory=pins[^1].Handle.DangerousGetHandle(),
                    ObjectName=unicode,Attributes=ObjCaseInsensitive|ObjDontReparse};
                var status=CreateRelative(out file,ReadData|WriteData|ReadAttributes|WriteAttributes|DeleteAccess|Synchronize,ref attr,out var io,
                    IntPtr.Zero,HiddenFile,0,FileCreate,SyncNonAlert|NonDirectory|OpenReparsePoint,IntPtr.Zero,0);
                nativeStatus=status==0?unchecked((int)io.Status.ToInt64()):status;
                return status==0&&nativeStatus==0&&io.Information.ToUInt64()==FileCreated&&!file.IsInvalid;
            }
            finally{Marshal.FreeHGlobal(unicode);Marshal.FreeHGlobal(text);}
        }
        private bool RenamePart(SafeFileHandle file,out int nativeStatus)
        {
            var bytes=StrictUtf16.GetBytes(targetName);int size=checked(24+bytes.Length+2);var buffer=Marshal.AllocHGlobal(size);
            try
            {
                Marshal.Copy(new byte[size],0,buffer,size); // ReplaceIfExists = FALSE, NULL RootDirectory, basename only
                Marshal.WriteInt32(buffer,16,bytes.Length);Marshal.Copy(bytes,0,IntPtr.Add(buffer,20),bytes.Length);
                var status=SetInformation(file,out var io,buffer,(uint)size,FileRenameInformation);
                nativeStatus=status==0?unchecked((int)io.Status.ToInt64()):status;return status==0&&nativeStatus==0;
            }
            finally{Marshal.FreeHGlobal(buffer);}
        }
        internal NtfsLandingResult Execute(Stream source,long size,string expectedSha256,CancellationToken ct=default,Action? fixtureRaceAfterFinalCheck=null)
        {
            lock(mutex)
            {
                if(disposed||consumed)return new(NtfsLandingOutcome.AlreadyConsumed,false,false,null,null,null);
                consumed=true;bool created=false,renamed=false;int? status=null;SafeFileHandle? handle=null;
                NtfsLandingResult Review()=>new(created?NtfsLandingOutcome.ReviewRequired:NtfsLandingOutcome.RejectedBeforeNative,created,renamed,null,null,status);
                try
                {
                    if(size is <=0 or >512L*1024*1024||expectedSha256.Length!=64||!expectedSha256.All(Uri.IsHexDigit)||
                        !source.CanRead||!PinsCurrent()||!Absent(partPath)||!Absent(targetPath)||ct.IsCancellationRequested)return Review();
                    created=true;if(!CreatePart(out handle,out var native)){status=native;return Review();}status=native;
                    var h=handle;using var dst=new FileStream(h,FileAccess.ReadWrite,64*1024,isAsync:false);handle=null;
                    if(!ExactPath(h,partPath)||!PinsCurrent())return Review();
                    var buffer=new byte[64*1024];long count=0;
                    while(count<size){ct.ThrowIfCancellationRequested();int want=(int)Math.Min(buffer.Length,size-count);int read=source.Read(buffer,0,want);if(read<=0)return Review();dst.Write(buffer,0,read);count+=read;}
                    if(source.ReadByte()!=-1)return Review();dst.Flush(flushToDisk:true);dst.Position=0;
                    if(dst.Length!=size||!Convert.ToHexString(SHA256.HashData(dst)).Equals(expectedSha256,StringComparison.OrdinalIgnoreCase))return Review();
                    // Remove Hidden before final name: no final file is exposed until the kernel
                    // no-replace rename; failure preserves the .olpart under its non-video name.
                    var basic=new NativeBasicInfo{FileAttributes=NormalFile};if(!SetBasic(h,0,ref basic,(uint)Marshal.SizeOf<NativeBasicInfo>()))return Review();
                    var before=NativeSourceVersionReader.Capture(h);
                    if(before==null||before.Volume!=pins[^1].Identity.VolumeText||before.Size!=size||!ExactPath(h,partPath)||!PinsCurrent()||
                        !DestinationClear(pins[^1].Path,partName,targetName,targetPath)||ct.IsCancellationRequested)return Review();
                    fixtureRaceAfterFinalCheck?.Invoke();
                    renamed=true;if(!RenamePart(h,out native)){status=native;return Review();}status=native;
                    var after=NativeSourceVersionReader.Capture(h);dst.Position=0;
                    var digest=Convert.ToHexString(SHA256.HashData(dst));
                    if(after==null||!SameObject(after,before)||!ExactPath(h,targetPath)||!PinsCurrent()||!Absent(partPath)||
                        !digest.Equals(expectedSha256,StringComparison.OrdinalIgnoreCase)||NativeSourceVersionReader.Capture(h)!=after)return Review();
                    using var reopened=OpenExisting(targetPath,ReadAttributes,ShareRead|ShareWrite|ShareDelete);
                    if(reopened.IsInvalid||!SourceCurrent(reopened,targetPath,after))return Review();
                    return new(NtfsLandingOutcome.LandedAndVerified,true,true,after,digest,status);
                }
                catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or EntryPointNotFoundException or OperationCanceledException){return Review();}
                finally{handle?.Dispose();}
            }
        }
        public void Dispose(){lock(mutex){if(disposed)return;disposed=true;for(int i=pins.Count-1;i>=0;i--)pins[i].Handle.Dispose();}}
    }
}