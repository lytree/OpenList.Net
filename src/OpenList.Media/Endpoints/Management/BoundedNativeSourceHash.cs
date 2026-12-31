using System.Buffers;
using System.Security.Cryptography;

namespace OpenList.Media.Endpoints;

internal sealed record NativeSourceSeal(NativeSourceVersion Version,string Sha256);

internal static class BoundedNativeSourceHash
{
    internal const int BufferSize=128*1024;
    // The initial, conservative per-file streaming proof budget. Total
    // publication/job quotas and source ACL/root ownership are caller's job.
    internal const long MaxBytes=512L*1024*1024;

    private static bool PlainPath(string path)
    {
        if(!Path.IsPathFullyQualified(path))return false;
        var full=Path.GetFullPath(path);
        if(!string.Equals(full,path,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal))return false;
        var fileAttrs=File.GetAttributes(full);
        if((fileAttrs&(FileAttributes.ReparsePoint|FileAttributes.Directory))!=0)return false;
        for(DirectoryInfo? parent=new DirectoryInfo(Path.GetDirectoryName(full)!);parent!=null;parent=parent.Parent)
        {
            var attrs=parent.Attributes;
            if((attrs&FileAttributes.ReparsePoint)!=0||(attrs&FileAttributes.Directory)==0)return false;
        }
        return true;
    }

    internal static bool CurrentMatches(string trustedPhysicalPath,NativeSourceVersion expected)
    {
        try
        {
            if(!PlainPath(trustedPhysicalPath))return false;
            using var handle=File.OpenHandle(trustedPhysicalPath,FileMode.Open,FileAccess.Read,FileShare.Read);
            return NativeSourceVersionReader.Capture(handle)==expected&&PlainPath(trustedPhysicalPath);
        }
        catch(Exception ex) when(ex is not OutOfMemoryException){return false;}
    }

    // Read only the independently authorized exact file. A destination, when
    // present, must be an independently reserved private staging stream, not
    // a resource path. Callers discard it on any failed proof.
    internal static async Task<NativeSourceSeal?> CaptureAsync(string trustedPhysicalPath,long maxBytes,CancellationToken ct,
        NativeSourceSeal? expected=null,Stream? destination=null)
    {
        if(maxBytes<=0||maxBytes>MaxBytes)return null;
        byte[]? buffer=null;
        try
        {
            if(!PlainPath(trustedPhysicalPath))return null;
            await using var file=new FileStream(trustedPhysicalPath,FileMode.Open,FileAccess.Read,FileShare.Read,
                BufferSize,FileOptions.Asynchronous|FileOptions.SequentialScan);
            var before=NativeSourceVersionReader.Capture(file.SafeFileHandle);
            if(before==null||before.Size<=0||before.Size>maxBytes||before.Size!=file.Length||
                expected!=null&&before!=expected.Version)return null;
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            buffer=ArrayPool<byte>.Shared.Rent(BufferSize);long length=0;
            while(true)
            {
                var count=await file.ReadAsync(buffer.AsMemory(0,BufferSize),ct);
                if(count==0)break;
                length+=count;
                if(length>before.Size||length>maxBytes)return null;
                hash.AppendData(buffer,0,count);
                if(destination!=null)await destination.WriteAsync(buffer.AsMemory(0,count),ct);
            }
            if(length!=before.Size||NativeSourceVersionReader.Capture(file.SafeFileHandle)!=before||
                !CurrentMatches(trustedPhysicalPath,before))return null;
            var seal=new NativeSourceSeal(before,Convert.ToHexString(hash.GetHashAndReset()));
            if(expected!=null&&seal!=expected)return null;
            if(destination!=null)await destination.FlushAsync(ct);
            if(NativeSourceVersionReader.Capture(file.SafeFileHandle)!=before||!CurrentMatches(trustedPhysicalPath,before))return null;
            return seal;
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException){return null;}
        finally{if(buffer!=null)ArrayPool<byte>.Shared.Return(buffer,clearArray:true);}
    }
}
