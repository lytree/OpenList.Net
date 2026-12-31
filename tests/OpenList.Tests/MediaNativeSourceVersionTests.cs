using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using OpenList.Media.Endpoints;

namespace OpenList.Tests;

public class MediaNativeSourceVersionTests
{
    private static string NewRoot()
    {
        var path=Path.Combine(Path.GetTempPath(),"OpenListNativeProof_"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);return path;
    }
    private static NativeSourceVersion? Read(string file)
    {
        using var handle=File.OpenHandle(file,FileMode.Open,FileAccess.Read,FileShare.Read);
        return NativeSourceVersionReader.Capture(handle);
    }
    private static void CleanRoot(string root)
    {
        if(!string.Equals(Path.GetFullPath(Path.GetDirectoryName(root)!),Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)||
            !Path.GetFileName(root).StartsWith("OpenListNativeProof_",StringComparison.Ordinal))
            throw new InvalidOperationException("unexpected test directory");
        Directory.Delete(root,true);
    }
    private static bool Strict=>Environment.GetEnvironmentVariable("OPENLIST_NATIVE_VERSION_STRICT")=="1";

    [Test]
    public async Task Native_Identity_And_Change_Stamp_Detect_Exact_Same_Mtime()
    {
        var root=NewRoot();var file=Path.Combine(root,"source.bin");
        try
        {
            File.WriteAllBytes(file,new byte[4096]);var stamp=DateTime.UnixEpoch.AddSeconds(1700000000);
            File.SetLastWriteTimeUtc(file,stamp);var before=Read(file);
            if(before==null){await Assert.That(Strict).IsFalse();return;}
            await Task.Delay(20);
            using(var stream=new FileStream(file,FileMode.Open,FileAccess.Write,FileShare.None))stream.WriteByte(1);
            File.SetLastWriteTimeUtc(file,stamp);
            var after=Read(file);await Assert.That(after).IsNotNull();
            await Assert.That(after!.FileId).IsEqualTo(before.FileId);
            await Assert.That(after.Size).IsEqualTo(before.Size);
            await Assert.That(after.Write).IsEqualTo(before.Write);
            await Assert.That(after.WriteFraction).IsEqualTo(before.WriteFraction);
            await Assert.That(after.Change!=before.Change||after.ChangeFraction!=before.ChangeFraction).IsTrue();
            var replacement=Path.Combine(root,"replacement.bin");File.WriteAllBytes(replacement,new byte[4096]);File.SetLastWriteTimeUtc(replacement,stamp);
            File.Move(replacement,file,true);var replaced=Read(file);
            await Assert.That(replaced).IsNotNull();await Assert.That(replaced!.FileId==after.FileId).IsFalse();
            await Assert.That(replaced.Size).IsEqualTo(after.Size);await Assert.That(replaced.Write).IsEqualTo(after.Write);
            await Assert.That(replaced.WriteFraction).IsEqualTo(after.WriteFraction);
        }
        finally{CleanRoot(root);}
    }

    [DllImport("kernel32.dll",EntryPoint="CreateHardLinkW",CharSet=CharSet.Unicode,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkWindows(string newName,string existing,IntPtr reserved);
    [DllImport("libc",EntryPoint="link",SetLastError=true)]
    private static extern int CreateHardLinkLinux([MarshalAs(UnmanagedType.LPUTF8Str)]string existing,[MarshalAs(UnmanagedType.LPUTF8Str)]string newName);

    [Test]
    public async Task Native_Version_Refuses_Ambiguous_Hard_Links()
    {
        var root=NewRoot();var file=Path.Combine(root,"source.bin");var alias=Path.Combine(root,"alias.bin");
        try
        {
            File.WriteAllBytes(file,[1,2,3,4]);var before=Read(file);
            if(before==null){await Assert.That(Strict).IsFalse();return;}
            bool created=OperatingSystem.IsWindows()?CreateHardLinkWindows(alias,file,IntPtr.Zero):
                OperatingSystem.IsLinux()&&CreateHardLinkLinux(file,alias)==0;
            if(!created){await Assert.That(Strict).IsFalse();return;}
            await Assert.That(Read(file)).IsNull();await Assert.That(Read(alias)).IsNull();
            File.Delete(alias);await Assert.That(Read(file)).IsNotNull();
        }
        finally{CleanRoot(root);}
    }

    [Test]
    public async Task Bounded_Hash_Streams_40_MiB_Then_Rejects_Tamper_And_Budget()
    {
        var root=NewRoot();var file=Path.Combine(root,"source.bin");var spool=Path.Combine(root,"private-copy.bin");
        try
        {
            const long size=40L*1024*1024;var block=new byte[BoundedNativeSourceHash.BufferSize];
            using(var output=File.Create(file))
                for(int i=0;i<size/block.Length;i++){block[0]=(byte)i;output.Write(block);}
            var stamp=DateTime.UnixEpoch.AddSeconds(1700000000);File.SetLastWriteTimeUtc(file,stamp);
            if(Read(file)==null){await Assert.That(Strict).IsFalse();return;}
            var first=await BoundedNativeSourceHash.CaptureAsync(file,64L*1024*1024,default);
            await Assert.That(first).IsNotNull();
            await using(var dest=File.Create(spool))
            {
                var copy=await BoundedNativeSourceHash.CaptureAsync(file,64L*1024*1024,default,first,dest);
                await Assert.That(copy).IsEqualTo(first);await Assert.That(dest.Length).IsEqualTo(size);
            }
            using(var stream=File.OpenRead(spool))await Assert.That(Convert.ToHexString(SHA256.HashData(stream))).IsEqualTo(first!.Sha256);
            await Assert.That(await BoundedNativeSourceHash.CaptureAsync(file,32L*1024*1024,default)).IsNull();
            await Assert.That(BoundedNativeSourceHash.CurrentMatches(file,first!.Version)).IsTrue();
            using(var w=new FileStream(file,FileMode.Open,FileAccess.Write,FileShare.None))w.WriteByte(123);
            File.SetLastWriteTimeUtc(file,stamp);
            await Assert.That(BoundedNativeSourceHash.CurrentMatches(file,first.Version)).IsFalse();
            await Assert.That(await BoundedNativeSourceHash.CaptureAsync(file,64L*1024*1024,default,first)).IsNull();
        }
        finally{CleanRoot(root);}
    }
}
