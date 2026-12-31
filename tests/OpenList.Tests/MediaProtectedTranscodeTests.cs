using System.Buffers.Binary;
using Microsoft.Extensions.Logging.Abstractions;
using OpenList.Infrastructure.Thumbnails;
using OpenList.Media.Endpoints;

namespace OpenList.Tests;

public class MediaProtectedTranscodeTests
{
    private static byte[] Fixture()
    {
        using var resource=typeof(MediaProtectedTranscodeTests).Assembly.GetManifestResourceStream("OpenList.Tests.Fixtures.SpriteSynthetic.mp4")!;
        using var output=new MemoryStream();resource.CopyTo(output);return output.ToArray();
    }

    [Test]
    public async Task Exact_Transport_Clock_And_Sample_Budget()
    {
        var bytes=Fixture();var profile=LibraryRootDraftEndpoints.DescribeProtectedTranscodeInput(bytes);
        await Assert.That(profile).IsNotNull();
        await Assert.That(profile!.Width).IsEqualTo(32);await Assert.That(profile.Height).IsEqualTo(32);
        await Assert.That(profile.Seconds).IsEqualTo(10d);
        var duration=bytes.ToArray();var mvhd=duration.AsSpan().IndexOf("mvhd"u8);
        BinaryPrimitives.WriteUInt32BigEndian(duration.AsSpan(mvhd+20),uint.MaxValue);
        await Assert.That(LibraryRootDraftEndpoints.DescribeProtectedTranscodeInput(duration)).IsNull();
        var frames=bytes.ToArray();var stts=frames.AsSpan().IndexOf("stts"u8);
        BinaryPrimitives.WriteUInt32BigEndian(frames.AsSpan(stts+12),uint.MaxValue);
        await Assert.That(LibraryRootDraftEndpoints.DescribeProtectedTranscodeInput(frames)).IsNull();
        var reference=bytes.ToArray();var url=reference.AsSpan().IndexOf("url "u8);reference[url+7]=0;
        await Assert.That(LibraryRootDraftEndpoints.DescribeProtectedTranscodeInput(reference)).IsNull();
        await Assert.That(LibraryRootDraftEndpoints.DescribeProtectedTranscodeInput(bytes[..^1])).IsNull();
        var args=LibraryRootDraftEndpoints.ProtectedTranscodeArguments(profile);
        await Assert.That(args).Contains("pipe:0");await Assert.That(args[^1]).IsEqualTo("pipe:1");
        await Assert.That(args).Contains("-protocol_whitelist");await Assert.That(args).Contains("pipe");
        await Assert.That(args.Any(a=>a.Contains("bwdif=mode=send_field"))).IsTrue();
    }

    [Test]
    public async Task Older_Transport_Evidence_Does_Not_Activate_Transcode()
    {
        const string json="""{"ItemId":1,"ItemRevision":0,"FileId":2,"FileRevision":0,"Path":"/test/a.mp4","Size":100,"WriteTicksUtc":1,"Hash":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}""";
        var old=System.Text.Json.JsonSerializer.Deserialize<LibraryRootDraftEndpoints.TransportEvidence>(json);
        await Assert.That(old).IsNotNull();
        await Assert.That(old!.TranscodeEligible).IsFalse();
        await Assert.That(old.HlsEligible).IsFalse();
    }

    [Test]
    public async Task Actual_Fragmented_Hls_Uses_Independent_Segments_And_Exact_Manifest()
    {
        var executable=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_TRANSCODE_FFMPEG");
        if(string.IsNullOrWhiteSpace(executable))return;
        var path=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_HLS_SOURCE");
        var bytes=string.IsNullOrWhiteSpace(path)?Fixture():File.ReadAllBytes(path);
        var profile=LibraryRootDraftEndpoints.DescribeProtectedTranscodeInput(bytes,hls:true);
        await Assert.That(profile).IsNotNull();
        using var runner=new FfmpegProcessRunner(NullLogger<FfmpegProcessRunner>.Instance);
        var result=await LibraryRootDraftEndpoints.GenerateProtectedTranscodeAsync(bytes,runner,executable,default,hls:true);
        await Assert.That(result).IsNotNull();
        var info=LibraryRootDraftEndpoints.InspectProtectedTranscodeFragment(result!,hls:true);
        await Assert.That(info).IsNotNull();
        await Assert.That(info!.Segments).IsNotNull();
        await Assert.That(info.Segments!.Length).IsGreaterThan(1);
        await Assert.That(Math.Abs(info.Segments.Sum(p=>p.Seconds)-profile!.Seconds)<=0.5).IsTrue();
        await Assert.That(info.Segments.All(p=>p.Seconds>0&&p.Seconds<=6)).IsTrue();
        await Assert.That(info.Segments[0].Offset).IsEqualTo(info.InitLength);
        var token=new string('a',64);
        var list=LibraryRootDraftEndpoints.BuildProtectedHlsPlaylist(info,token);
        await Assert.That(list).IsNotNull();
        await Assert.That(list!.Contains("#EXT-X-MAP:URI=\"init.mp4?grant="+token+"\"")).IsTrue();
        await Assert.That(list.Contains("s0.m4s?grant="+token)).IsTrue();
        await Assert.That(list.EndsWith("#EXT-X-ENDLIST\n")).IsTrue();
        await Assert.That(LibraryRootDraftEndpoints.BuildProtectedHlsPlaylist(info,"invalid")).IsNull();
        var corrupted=result!.ToArray();var trun=corrupted.AsSpan().IndexOf("trun"u8);
        BinaryPrimitives.WriteUInt32BigEndian(corrupted.AsSpan(trun+16),0x01010000);
        await Assert.That(LibraryRootDraftEndpoints.InspectProtectedTranscodeFragment(corrupted,hls:true)).IsNull();
    }

    [Test]
    public async Task Actual_Bounded_Ffmpeg_Produces_Complete_Fragment_When_Available()
    {
        var executable=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_TRANSCODE_FFMPEG");
        if(string.IsNullOrWhiteSpace(executable))return;
        await Assert.That(File.Exists(executable)).IsTrue();
        using var runner=new FfmpegProcessRunner(NullLogger<FfmpegProcessRunner>.Instance);
        var result=await LibraryRootDraftEndpoints.GenerateProtectedTranscodeAsync(Fixture(),runner,executable,default);
        await Assert.That(result).IsNotNull();
        await Assert.That(LibraryRootDraftEndpoints.IsProtectedTranscodeFragment(result!)).IsTrue();
        var info=LibraryRootDraftEndpoints.InspectProtectedTranscodeFragment(result!);
        await Assert.That(info!.Seconds).IsEqualTo(10d);
        await Assert.That(info.Width).IsEqualTo(32);await Assert.That(info.Height).IsEqualTo(32);
        await Assert.That(info.HasAudio).IsFalse();
        var wrongRef=result!.ToArray();var url=wrongRef.AsSpan().IndexOf("url "u8);wrongRef[url+7]=0;
        await Assert.That(LibraryRootDraftEndpoints.IsProtectedTranscodeFragment(wrongRef)).IsFalse();
        var wrongTime=result!.ToArray();var tfdt=wrongTime.AsSpan().IndexOf("tfdt"u8);wrongTime[tfdt+11]=1;
        await Assert.That(LibraryRootDraftEndpoints.IsProtectedTranscodeFragment(wrongTime)).IsFalse();
        var wrongOffset=result!.ToArray();var trun=wrongOffset.AsSpan().IndexOf("trun"u8);
        BinaryPrimitives.WriteInt32BigEndian(wrongOffset.AsSpan(trun+12),int.MaxValue);
        await Assert.That(LibraryRootDraftEndpoints.IsProtectedTranscodeFragment(wrongOffset)).IsFalse();
        await Assert.That(LibraryRootDraftEndpoints.IsProtectedTranscodeFragment(result![..^1])).IsFalse();
        await Assert.That(LibraryRootDraftEndpoints.IsProtectedTranscodeFragment(Fixture())).IsFalse();
    }
}
