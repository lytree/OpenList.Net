using System.Buffers.Binary;
using OpenList.Media.Endpoints;

namespace OpenList.Tests;

public class MediaLargeProtectedMp4Tests
{
    private const int Size=40*1024*1024;
    private static byte[] Fixture()
    {
        using var resource=typeof(MediaLargeProtectedMp4Tests).Assembly.GetManifestResourceStream("OpenList.Tests.Fixtures.SpriteSynthetic.mp4")!;
        using var output=new MemoryStream();resource.CopyTo(output);return output.ToArray();
    }
    private static void Populate(Stream stream,byte[] fixture)
    {
        stream.Position=0;
        stream.Write(fixture);
        Span<byte> header=stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header,(uint)(Size-fixture.Length));
        "free"u8.CopyTo(header[4..]);stream.Write(header);stream.SetLength(Size);stream.Flush();stream.Position=0;
    }
    [Test]
    public async Task Actual_Large_Source_Stream_Uses_Bounded_Pipe_And_Produces_Valid_Hls()
    {
        var exe=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_TRANSCODE_FFMPEG");
        var path=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_LARGE_SOURCE");
        if(string.IsNullOrWhiteSpace(exe)||string.IsNullOrWhiteSpace(path))return;
        using var source=File.OpenRead(path);
        var profile=LibraryRootDraftEndpoints.DescribeLargeMp4(source,default);
        await Assert.That(profile).IsNotNull();
        using var runner=new OpenList.Infrastructure.Thumbnails.FfmpegProcessRunner(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OpenList.Infrastructure.Thumbnails.FfmpegProcessRunner>.Instance);
        var args=LibraryRootDraftEndpoints.ProtectedTranscodeArguments(profile!.Input,hls:true);
        var rejected=await runner.RunBoundedPipeAsync(exe,args,source,source.Length-1,16*1024*1024,TimeSpan.FromSeconds(1),default);
        await Assert.That(rejected).IsNull();
        await Assert.That(source.Position).IsEqualTo(0L);
        var bytes=await runner.RunBoundedPipeAsync(exe,args,source,512L*1024*1024,16*1024*1024,TimeSpan.FromSeconds(90),default);
        await Assert.That(bytes).IsNotNull();
        var output=LibraryRootDraftEndpoints.InspectProtectedTranscodeFragment(bytes!,hls:true);
        await Assert.That(output).IsNotNull();
        await Assert.That(output!.VideoSamples>0).IsTrue();
        await Assert.That(Math.Abs(output.Seconds-profile.Input.Seconds)<=0.5).IsTrue();
        await Assert.That(output.Segments!.Length>1).IsTrue();
    }

    [Test]
    public async Task Bounded_Mp4_Metadata_Validates_Chunk_Extents_And_Rejects_Malformed_Container()
    {
        var path=Path.Combine(Path.GetTempPath(),"OpenListLargeProof_"+Guid.NewGuid().ToString("N")+".mp4");
        var fixture=Fixture();
        using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,4096,FileOptions.DeleteOnClose);
        Populate(stream,fixture);
        var valid=LibraryRootDraftEndpoints.DescribeLargeMp4(stream,default);
        await Assert.That(valid).IsNotNull();
        await Assert.That(valid!.SourceBytes).IsEqualTo((long)Size);
        await Assert.That(valid.Input.Width).IsEqualTo(32);
        await Assert.That(valid.ChunkCount>0).IsTrue();
        await Assert.That(stream.Position).IsEqualTo(0L);
        var offset=fixture.AsSpan().IndexOf("stco"u8);
        await Assert.That(offset>0).IsTrue();
        stream.Position=offset+12;
        stream.Write(new byte[4]);stream.Flush();
        await Assert.That(LibraryRootDraftEndpoints.DescribeLargeMp4(stream,default)).IsNull();
        Populate(stream,fixture);
        var url=fixture.AsSpan().IndexOf("url "u8);
        await Assert.That(url>0).IsTrue();
        stream.Position=url+7;stream.WriteByte(0);stream.Flush();
        await Assert.That(LibraryRootDraftEndpoints.DescribeLargeMp4(stream,default)).IsNull();
        Populate(stream,fixture);
        stream.SetLength(Size-1);
        await Assert.That(LibraryRootDraftEndpoints.DescribeLargeMp4(stream,default)).IsNull();
    }
}
