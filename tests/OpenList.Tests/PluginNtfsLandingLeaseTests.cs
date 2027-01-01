using System.Security.Cryptography;
using OpenList.Media.Endpoints;

namespace OpenList.Tests;

public sealed class PluginNtfsLandingLeaseTests
{
    private static string NewDirectory(){var path=Path.Combine(Path.GetTempPath(),"ol-ntfs-landing-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(path);return path;}
    private static bool Supported()=>OperatingSystem.IsWindows()&&System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture==System.Runtime.InteropServices.Architecture.X64;
    private static readonly byte[] Bytes=[1,13,27,49,103];
    private static readonly string Digest=Convert.ToHexString(SHA256.HashData(Bytes));

    [Test]
    public async Task Actual_Native_Part_No_Replace_Rename_Preserves_New_Object_And_Full_Sha()
    {
        if(!Supported())return;var root=NewDirectory();
        try
        {
            var name="sample.mp4";var target=Path.Combine(root,name);
            using var lease=NtfsRenameLease.LandingLease.TryAcquire(root,name,Guid.NewGuid());
            await Assert.That(lease).IsNotNull();await Assert.That(File.Exists(target)).IsFalse();
            using var input=new MemoryStream(Bytes);var result=lease!.Execute(input,Bytes.Length,Digest);
            await Assert.That(result.Outcome).IsEqualTo(NtfsLandingOutcome.LandedAndVerified);
            await Assert.That(result.CreateAttempted&&result.RenameAttempted).IsTrue();await Assert.That(result.Sha256).IsEqualTo(Digest);
            await Assert.That((await File.ReadAllBytesAsync(target)).SequenceEqual(Bytes)).IsTrue();
            await Assert.That(File.Exists(Path.Combine(root,lease.StageName))).IsFalse();
            using(var file=File.OpenRead(target))await Assert.That(NativeSourceVersionReader.Capture(file.SafeFileHandle)).IsEqualTo(result.Native);
            using var again=new MemoryStream(Bytes);await Assert.That(lease.Execute(again,Bytes.Length,Digest).Outcome).IsEqualTo(NtfsLandingOutcome.AlreadyConsumed);
        }
        finally{Directory.Delete(root,true);}
    }

    [Test]
    public async Task Kernel_Competition_After_Final_Check_Never_Overwrites_And_Preserves_Part()
    {
        if(!Supported())return;var root=NewDirectory();
        try
        {
            var name="collision.mp4";var target=Path.Combine(root,name);byte[] rival=[8,9];
            using var lease=NtfsRenameLease.LandingLease.TryAcquire(root,name,Guid.NewGuid());await Assert.That(lease).IsNotNull();
            using var input=new MemoryStream(Bytes);var result=lease!.Execute(input,Bytes.Length,Digest,fixtureRaceAfterFinalCheck:()=>File.WriteAllBytes(target,rival));
            await Assert.That(result.Outcome).IsEqualTo(NtfsLandingOutcome.ReviewRequired);
            await Assert.That(result.CreateAttempted&&result.RenameAttempted).IsTrue();
            await Assert.That((await File.ReadAllBytesAsync(target)).SequenceEqual(rival)).IsTrue();
            await Assert.That((await File.ReadAllBytesAsync(Path.Combine(root,lease.StageName))).SequenceEqual(Bytes)).IsTrue();
            using var again=new MemoryStream(Bytes);await Assert.That(lease.Execute(again,Bytes.Length,Digest).Outcome).IsEqualTo(NtfsLandingOutcome.AlreadyConsumed);
            await Assert.That(NtfsRenameLease.LandingLease.TryAcquire(root,name,Guid.NewGuid())).IsNull();
        }
        finally{Directory.Delete(root,true);}
    }

    [Test]
    public async Task Bad_Content_And_Preexisting_Part_Quarantine_No_Final_File_No_Implicit_Retry()
    {
        if(!Supported())return;var root=NewDirectory();
        try
        {
            var name="bad.mp4";var target=Path.Combine(root,name);var attempt=Guid.NewGuid();
            using(var lease=NtfsRenameLease.LandingLease.TryAcquire(root,name,attempt))
            {
                await Assert.That(lease).IsNotNull();using var wrong=new MemoryStream(new byte[]{9,9,9,9,9});
                var result=lease!.Execute(wrong,Bytes.Length,Digest);await Assert.That(result.Outcome).IsEqualTo(NtfsLandingOutcome.ReviewRequired);
                await Assert.That(result.CreateAttempted).IsTrue();await Assert.That(result.RenameAttempted).IsFalse();await Assert.That(File.Exists(target)).IsFalse();
                await Assert.That(File.Exists(Path.Combine(root,lease.StageName))).IsTrue();
            }
            await Assert.That(NtfsRenameLease.LandingLease.TryAcquire(root,name,attempt)).IsNull();
            await Assert.That(NtfsRenameLease.LandingLease.TryAcquire(root,"../bad.mp4",Guid.NewGuid())).IsNull();
            await Assert.That(NtfsRenameLease.LandingLease.TryAcquire(root,"CON.mp4",Guid.NewGuid())).IsNull();
        }
        finally{Directory.Delete(root,true);}
    }
    [Test]
    public async Task Reparse_Parent_And_Alias_Refused_And_Exclusive_Part_Not_Readable_During_Copy()
    {
        if(!Supported())return;var root=NewDirectory();var direct=Path.Combine(root,"direct");Directory.CreateDirectory(direct);
        var link=Path.Combine(root,"link");
        try
        {
            Directory.CreateSymbolicLink(link,direct);
            await Assert.That(NtfsRenameLease.LandingLease.TryAcquire(link,"test.mp4",Guid.NewGuid())).IsNull();
            await Assert.That(NtfsRenameLease.LandingLease.TryAcquire(direct.ToUpperInvariant(),"test.mp4",Guid.NewGuid())).IsNull();
            using var lease=NtfsRenameLease.LandingLease.TryAcquire(direct,"test.mp4",Guid.NewGuid());await Assert.That(lease).IsNotNull();
            using var source=new MemoryStream(Bytes);bool readDenied=false,parentMoveDenied=false;
            var result=lease!.Execute(source,Bytes.Length,Digest,fixtureRaceAfterFinalCheck:()=>{
                try{using var reader=File.OpenRead(Path.Combine(direct,lease.StageName));}catch(IOException){readDenied=true;}catch(UnauthorizedAccessException){readDenied=true;}
                try{Directory.Move(direct,Path.Combine(root,"moved"));}catch(IOException){parentMoveDenied=true;}catch(UnauthorizedAccessException){parentMoveDenied=true;}
            });
            await Assert.That(readDenied&&parentMoveDenied).IsTrue();await Assert.That(result.Outcome).IsEqualTo(NtfsLandingOutcome.LandedAndVerified);
        }
        finally{if(Directory.Exists(link))Directory.Delete(link);Directory.Delete(root,true);}
    }
}