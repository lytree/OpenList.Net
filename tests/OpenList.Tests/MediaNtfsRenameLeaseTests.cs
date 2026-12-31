using System.Runtime.InteropServices;
using System.Diagnostics;
using OpenList.Media.Endpoints;

namespace OpenList.Tests;

public class MediaNtfsRenameLeaseTests
{
    private static readonly byte[] Original=Enumerable.Range(0,128).Select(i=>(byte)i).ToArray();
    private sealed class Fixture : IDisposable
    {
        public string Root { get; }=Path.Combine(Path.GetTempPath(),"OpenListNtfsRename_"+Guid.NewGuid().ToString("N"));
        public string Parent=>Path.Combine(Root,"parent");
        public string Source=>Path.Combine(Parent,"source.mp4");
        public Fixture(){Directory.CreateDirectory(Parent);File.WriteAllBytes(Source,Original);}
        public NativeSourceVersion Proof()
        {
            using var h=File.OpenHandle(Source,FileMode.Open,FileAccess.Read,FileShare.Read);
            return NativeSourceVersionReader.Capture(h)??(!OperatingSystem.IsWindows()?new NativeSourceVersion("unsupported","0","0",Original.Length,1,0,1,0):throw new InvalidOperationException("test source native evidence unavailable"));
        }
        public void Dispose()
        {
            if(!string.Equals(Path.GetFullPath(Path.GetDirectoryName(Root)!),Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar),
                OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)||
                !Path.GetFileName(Root).StartsWith("OpenListNtfsRename_",StringComparison.Ordinal))
                throw new InvalidOperationException("unexpected test directory");
            Directory.Delete(Root,true);
        }
    }

    private static NativeSourceVersion Read(string path)
    {
        using var h=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        return NativeSourceVersionReader.Capture(h)??throw new InvalidOperationException("native source evidence unavailable");
    }

    [DllImport("kernel32.dll",EntryPoint="CreateHardLinkW",CharSet=CharSet.Unicode,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool HardLink(string newName,string oldName,IntPtr reserved);

    [Test]
    public async Task Ntfs_Rename_Unsupported_Platform_Or_Forged_Identity_Does_Not_Call_Native_Rename()
    {
        using var f=new Fixture();var proof=f.Proof();
        var forged=new NativeSourceVersion("ntfs","FFFFFFFFFFFFFFFF","FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF",
            proof.Size,proof.Change,proof.ChangeFraction,proof.Write,proof.WriteFraction);
        using var rejected=NtfsRenameLease.TryAcquire(f.Source,"forged.mp4",forged);
        await Assert.That(rejected).IsNull();
        await Assert.That(File.ReadAllBytes(f.Source).SequenceEqual(Original)&&!File.Exists(Path.Combine(f.Parent,"forged.mp4"))).IsTrue();
        Console.WriteLine($"NTFS forged identity refusal, platform={RuntimeInformation.OSDescription}, actual-proof={proof.Platform}");
    }

    [Test]
    public async Task Ntfs_Rename_Same_File_Identity_And_Bytes_One_Shot_Or_Unsupported_Refusal()
    {
        using var f=new Fixture();var expected=f.Proof();
        const string newName="renamed-\u8bd5\u5377.mp4";
        var target=Path.Combine(f.Parent,newName);
        using var lease=NtfsRenameLease.TryAcquire(f.Source,newName,expected);
        if(!OperatingSystem.IsWindows())
        {
            await Assert.That(lease).IsNull();await Assert.That(File.ReadAllBytes(f.Source).SequenceEqual(Original)&&!File.Exists(target)).IsTrue();return;
        }
        await Assert.That(expected.Platform).IsEqualTo("ntfs");
        await Assert.That(lease).IsNotNull();
        var result=lease!.Execute();
        Console.WriteLine($"NTFS rename outcome={result.Outcome}, native={result.NativeAttempted}, error={result.NativeError}, source={expected.FileId}, result={result.ResultVersion?.FileId}");
        await Assert.That(result.Outcome).IsEqualTo(NtfsRenameOutcome.RenamedAndVerified);
        await Assert.That(result.NativeAttempted&&result.NativeError==0&&result.NativeStatus==0).IsTrue();
        await Assert.That(result.ResultVersion?.FileId).IsEqualTo(expected.FileId);
        await Assert.That(result.ResultVersion?.Volume).IsEqualTo(expected.Volume);
        await Assert.That(result.ResultVersion?.Write).IsEqualTo(expected.Write);
        await Assert.That(lease.Execute().Outcome).IsEqualTo(NtfsRenameOutcome.AlreadyConsumed);
        lease.Dispose();
        await Assert.That(!File.Exists(f.Source)&&File.Exists(target)&&File.ReadAllBytes(target).SequenceEqual(Original)).IsTrue();
        await Assert.That(Read(target).FileId).IsEqualTo(expected.FileId);
    }

    [Test]
    public async Task Ntfs_Rename_Refuses_Bad_Names_Existing_Target_And_Stale_Source()
    {
        using var f=new Fixture();var expected=f.Proof();
        foreach(var name in new[]{"source.mp4","SOURCE.MP4","../evil.mp4","folder\\evil.mp4","else.mkv","evil.mp4:stream",
            "CON.mp4","LPT\u00b9.mp4"," trailing.mp4","bad.mp4 ","dots.mp4.","bad?.mp4","bad\ud800.mp4"})
        {
            using var invalid=NtfsRenameLease.TryAcquire(f.Source,name,expected);
            await Assert.That(invalid).IsNull();
        }
        var collision=Path.Combine(f.Parent,"Target.MP4");File.WriteAllBytes(collision,[42,43]);
        using(var lease=NtfsRenameLease.TryAcquire(f.Source,"target.mp4",expected))await Assert.That(lease).IsNull();
        await Assert.That(File.ReadAllBytes(collision).SequenceEqual(new byte[]{42,43})).IsTrue();File.Delete(collision);
        Directory.CreateDirectory(collision);
        using(var lease=NtfsRenameLease.TryAcquire(f.Source,"target.mp4",expected))await Assert.That(lease).IsNull();
        Directory.Delete(collision);
        var replacement=Path.Combine(f.Parent,"replacement.mp4");
        var stamp=File.GetLastWriteTimeUtc(f.Source);
        File.WriteAllBytes(replacement,Original.Reverse().ToArray());File.SetLastWriteTimeUtc(replacement,stamp);File.Move(replacement,f.Source,true);
        using(var lease=NtfsRenameLease.TryAcquire(f.Source,"target.mp4",expected))await Assert.That(lease).IsNull();
        await Assert.That(File.ReadAllBytes(f.Source).SequenceEqual(Original.Reverse())&&!File.Exists(Path.Combine(f.Parent,"target.mp4"))).IsTrue();
    }

    [Test]
    public async Task Ntfs_Rename_Late_Target_Collision_Is_Kernel_No_Replace_And_Consumed()
    {
        using var f=new Fixture();var expected=f.Proof();
        foreach(var kind in new[]{"exact","case-alias","directory"})
        {
            var name="late-"+kind+".mp4";
            var target=Path.Combine(f.Parent,kind=="case-alias"?name.ToUpperInvariant():name);
            using var lease=NtfsRenameLease.TryAcquire(f.Source,name,expected);
            if(!OperatingSystem.IsWindows()){await Assert.That(lease).IsNull();continue;}
            await Assert.That(lease).IsNotNull();
            if(kind=="directory")Directory.CreateDirectory(target);else File.WriteAllBytes(target,[123,45,67]);
            var result=lease!.Execute();
            Console.WriteLine($"NTFS late {kind}: outcome={result.Outcome}, native={result.NativeAttempted}, error={result.NativeError}, status={result.NativeStatus:X8}");
            await Assert.That(result.NativeAttempted&&result.Outcome==NtfsRenameOutcome.ReviewRequired&&(result.NativeError is 80 or 183)&&result.NativeStatus==unchecked((int)0xc0000035)).IsTrue();
            await Assert.That(lease.Execute().Outcome).IsEqualTo(NtfsRenameOutcome.AlreadyConsumed);
            lease.Dispose();
            await Assert.That(File.Exists(f.Source)&&File.ReadAllBytes(f.Source).SequenceEqual(Original)).IsTrue();
            if(kind=="directory"){await Assert.That(Directory.Exists(target)).IsTrue();Directory.Delete(target);}
            else{await Assert.That(File.ReadAllBytes(target).SequenceEqual(new byte[]{123,45,67})).IsTrue();File.Delete(target);}
            expected=f.Proof();
        }
    }

    [Test]
    public async Task Ntfs_Rename_Holds_Source_And_Ancestor_Delete_And_Write_Shares()
    {
        using var f=new Fixture();var expected=f.Proof();
        var name="locked.mp4";var target=Path.Combine(f.Parent,name);
        // A pre-existing data writer prevents acquiring the restrictive source handle.
        using(var writer=File.OpenHandle(f.Source,FileMode.Open,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete))
        using(var denied=NtfsRenameLease.TryAcquire(f.Source,name,expected))await Assert.That(denied).IsNull();
        using var lease=NtfsRenameLease.TryAcquire(f.Source,name,expected);
        if(!OperatingSystem.IsWindows()){await Assert.That(lease).IsNull();return;}
        await Assert.That(lease).IsNotNull();
        bool writeDenied=false,moveDenied=false,parentDenied=false,rootDenied=false;
        try{using var writer=File.OpenHandle(f.Source,FileMode.Open,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete);}
        catch(IOException){writeDenied=true;}catch(UnauthorizedAccessException){writeDenied=true;}
        try{File.Move(f.Source,Path.Combine(f.Parent,"unauthorized.mp4"));}
        catch(IOException){moveDenied=true;}catch(UnauthorizedAccessException){moveDenied=true;}
        try{Directory.Move(f.Parent,Path.Combine(f.Root,"unauthorized-parent"));}
        catch(IOException){parentDenied=true;}catch(UnauthorizedAccessException){parentDenied=true;}
        try{Directory.Move(f.Root,f.Root+"-moved");}
        catch(IOException){rootDenied=true;}catch(UnauthorizedAccessException){rootDenied=true;}
        await Assert.That(writeDenied&&moveDenied&&parentDenied&&rootDenied).IsTrue();
        var result=lease!.Execute();Console.WriteLine($"NTFS locked rename: {result.Outcome}, {result.NativeError}");
        await Assert.That(result.Outcome).IsEqualTo(NtfsRenameOutcome.RenamedAndVerified);
        lease.Dispose();await Assert.That(File.ReadAllBytes(target).SequenceEqual(Original)).IsTrue();
    }

    [Test]
    public async Task Ntfs_Rename_Refuses_Hard_Link_And_Reparse_At_Source_Or_Ancestor()
    {
        using var f=new Fixture();var expected=f.Proof();
        if(!OperatingSystem.IsWindows())
        {
            using var unsupported=NtfsRenameLease.TryAcquire(f.Source,"target.mp4",expected);await Assert.That(unsupported).IsNull();return;
        }
        var hard=Path.Combine(f.Parent,"same.mp4");
        await Assert.That(HardLink(hard,f.Source,IntPtr.Zero)).IsTrue();
        using(var lease=NtfsRenameLease.TryAcquire(f.Source,"target.mp4",expected))await Assert.That(lease).IsNull();
        using(var lease=NtfsRenameLease.TryAcquire(hard,"target.mp4",expected))await Assert.That(lease).IsNull();
        File.Delete(hard);expected=f.Proof();
        var link=Path.Combine(f.Root,"folder-link");
        try
        {
            Directory.CreateSymbolicLink(link,f.Parent);
            using(var lease=NtfsRenameLease.TryAcquire(Path.Combine(link,"source.mp4"),"target.mp4",expected))await Assert.That(lease).IsNull();
            Directory.Delete(link);
            var fileLink=Path.Combine(f.Parent,"file-link.mp4");
            File.CreateSymbolicLink(fileLink,f.Source);
            try{using var lease=NtfsRenameLease.TryAcquire(fileLink,"target.mp4",expected);await Assert.That(lease).IsNull();}
            finally{File.Delete(fileLink);}
        }
        finally{if(Directory.Exists(link))Directory.Delete(link);}
        await Assert.That(File.ReadAllBytes(f.Source).SequenceEqual(Original)&&!File.Exists(Path.Combine(f.Parent,"target.mp4"))).IsTrue();
    }

    [Test]
    public async Task Ntfs_Rename_Rejects_Case_Sensitive_Parent_And_Source_Aliases()
    {
        using var f=new Fixture();var expected=f.Proof();
        if(!OperatingSystem.IsWindows())
        {
            using var unsupported=NtfsRenameLease.TryAcquire(f.Source,"target.mp4",expected);await Assert.That(unsupported).IsNull();return;
        }
        using(var alias=NtfsRenameLease.TryAcquire(Path.Combine(f.Parent,"SOURCE.MP4"),"target.mp4",expected))
            await Assert.That(alias).IsNull();
        // Configure only a newly created empty synthetic directory, then
        // independently prove its actual case-sensitive behavior via two
        // distinct case variants (fsutil alone can return zero on failure).
        var caseDir=Path.Combine(f.Root,"case-sensitive");Directory.CreateDirectory(caseDir);
        var start=new ProcessStartInfo("fsutil.exe"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var arg in new[]{"file","setCaseSensitiveInfo",caseDir,"enable"})start.ArgumentList.Add(arg);
        using(var proc=Process.Start(start)??throw new InvalidOperationException("fsutil unavailable"))
        {
            if(!proc.WaitForExit(10000))throw new TimeoutException("case directory configuration");
            Console.WriteLine(proc.StandardOutput.ReadToEnd());Console.WriteLine(proc.StandardError.ReadToEnd());
        }
        var lower=Path.Combine(caseDir,"source.mp4");var upper=Path.Combine(caseDir,"SOURCE.MP4");
        File.WriteAllBytes(lower,Original);File.WriteAllBytes(upper,[42]);
        await Assert.That(File.ReadAllBytes(lower).SequenceEqual(Original)&&File.ReadAllBytes(upper).SequenceEqual(new byte[]{42})).IsTrue();
        var version=Read(lower);
        using(var rejected=NtfsRenameLease.TryAcquire(lower,"new.mp4",version))await Assert.That(rejected).IsNull();
        await Assert.That(File.ReadAllBytes(lower).SequenceEqual(Original)&&File.ReadAllBytes(upper).SequenceEqual(new byte[]{42})).IsTrue();
        File.Delete(upper);File.Delete(lower);Directory.Delete(caseDir);
    }

    [Test]
    public async Task Ntfs_Rename_Rejects_Version_Change_While_Holding_Handle_If_Permitted()
    {
        using var f=new Fixture();var expected=f.Proof();
        using var lease=NtfsRenameLease.TryAcquire(f.Source,"target.mp4",expected);
        if(!OperatingSystem.IsWindows()){await Assert.That(lease).IsNull();return;}
        await Assert.That(lease).IsNotNull();
        bool changed=false;
        var newWrite=File.GetLastWriteTimeUtc(f.Source).AddSeconds(-120);
        try{File.SetLastWriteTimeUtc(f.Source,newWrite);changed=File.GetLastWriteTimeUtc(f.Source)==newWrite;}
        catch(IOException){}catch(UnauthorizedAccessException){}
        Console.WriteLine($"NTFS late write-attribute change permitted={changed}");
        if(changed)
        {
            var result=lease!.Execute();
            await Assert.That(result.Outcome==NtfsRenameOutcome.RejectedBeforeRename&&!result.NativeAttempted).IsTrue();
        }
        lease!.Dispose();
        await Assert.That(File.Exists(f.Source)&&File.ReadAllBytes(f.Source).SequenceEqual(Original)&&!File.Exists(Path.Combine(f.Parent,"target.mp4"))).IsTrue();
    }

    [Test]
    public async Task Ntfs_Rename_Late_Hard_Link_Fails_Closed_If_Created_Or_Share_Rejects()
    {
        using var f=new Fixture();var expected=f.Proof();var hard=Path.Combine(f.Parent,"late-hard.mp4");
        using var lease=NtfsRenameLease.TryAcquire(f.Source,"target.mp4",expected);
        if(!OperatingSystem.IsWindows()){await Assert.That(lease).IsNull();return;}
        await Assert.That(lease).IsNotNull();
        bool linked=HardLink(hard,f.Source,IntPtr.Zero);int error=linked?0:Marshal.GetLastPInvokeError();
        Console.WriteLine($"NTFS late hard link created={linked}, error={error}");
        if(linked)
        {
            var result=lease!.Execute();await Assert.That(result.Outcome).IsEqualTo(NtfsRenameOutcome.RejectedBeforeRename);
            await Assert.That(result.NativeAttempted).IsFalse();
            lease.Dispose();File.Delete(hard);
        }
        else lease!.Dispose();
        await Assert.That(File.Exists(f.Source)&&File.ReadAllBytes(f.Source).SequenceEqual(Original)&&!File.Exists(Path.Combine(f.Parent,"target.mp4"))).IsTrue();
    }
}
