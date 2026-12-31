using System.Buffers.Binary;
using System.Globalization;
using OpenList.Infrastructure.Thumbnails;

namespace OpenList.Media.Endpoints;

internal static partial class LibraryRootDraftEndpoints
{
    // First short compatibility-transcode slice. An ordinary media path or a
    // DTO hint cannot authorize this helper; callers must supply an already
    // verified immutable publication snapshot from the transport consumer.
    internal const int ProtectedTranscodeMaxSeconds=60, ProtectedHlsMaxSeconds=180;
    internal const int ProtectedTranscodeMaxOutput=16*1024*1024;
    internal sealed record ProtectedTranscodeInput(double Seconds,int Width,int Height,bool HasAudio);
    private static (uint Scale,ulong Duration)? ReadTranscodeClock(ReadOnlySpan<byte> bytes,Mp4Box box)
    {
        var b=bytes[box.Start..box.End];
        if(b.Length<20)return null;
        if(b[0]==0)
            return (BinaryPrimitives.ReadUInt32BigEndian(b[12..]),BinaryPrimitives.ReadUInt32BigEndian(b[16..]));
        if(b[0]==1&&b.Length>=32)
            return (BinaryPrimitives.ReadUInt32BigEndian(b[20..]),BinaryPrimitives.ReadUInt64BigEndian(b[24..]));
        return null;
    }
    internal static ProtectedTranscodeInput? DescribeProtectedTranscodeInput(ReadOnlySpan<byte> bytes,bool hls=false)
    {
        if(!IsSelfContainedTransportMp4(bytes))return null;
        int budget=8192;
        var top=Mp4Boxes(bytes,0,bytes.Length,ref budget);
        var moov=ExactlyOneBox(top,"moov");
        return moov==null?null:DescribeProtectedTranscodeMovie(bytes,moov,hls);
    }

    private static ProtectedTranscodeInput? DescribeProtectedTranscodeMovie(ReadOnlySpan<byte> bytes,Mp4Box moov,bool hls)
    {
        int maxSeconds=hls?ProtectedHlsMaxSeconds:ProtectedTranscodeMaxSeconds;
        int budget=8192;
        var movie=Mp4Boxes(bytes,moov.Start,moov.End,ref budget);
        var mvhd=ExactlyOneBox(movie,"mvhd");
        if(movie==null||mvhd==null)return null;
        var clock=ReadTranscodeClock(bytes,mvhd);
        if(clock==null||clock.Value.Scale==0)return null;
        double seconds=(double)clock.Value.Duration/clock.Value.Scale;
        if(!double.IsFinite(seconds)||seconds<0.1||seconds>maxSeconds)return null;
        int width=0,height=0,videoTracks=0,audioTracks=0;
        foreach(var track in movie.Where(x=>x.Type=="trak"))
        {
            var tk=Mp4Boxes(bytes,track.Start,track.End,ref budget);
            var mdia=ExactlyOneBox(tk,"mdia");
            if(mdia==null)return null;
            var md=Mp4Boxes(bytes,mdia.Start,mdia.End,ref budget);
            var header=ExactlyOneBox(md,"mdhd");var minf=ExactlyOneBox(md,"minf");
            if(header==null||minf==null)return null;
            var time=ReadTranscodeClock(bytes,header);
            if(time==null||time.Value.Scale==0||time.Value.Duration==0||
                (double)time.Value.Duration/time.Value.Scale>seconds+1)return null;
            var mi=Mp4Boxes(bytes,minf.Start,minf.End,ref budget);
            var stbl=ExactlyOneBox(mi,"stbl");
            if(stbl==null)return null;
            var tbl=Mp4Boxes(bytes,stbl.Start,stbl.End,ref budget);
            var stsd=ExactlyOneBox(tbl,"stsd");var stts=ExactlyOneBox(tbl,"stts");
            if(stsd==null||stts==null||stts.End-stts.Start<8)return null;
            var descriptions=Mp4Boxes(bytes,stsd.Start+8,stsd.End,ref budget);
            if(descriptions==null||descriptions.Count!=1)return null;
            var sample=descriptions[0];bool video=sample.Type is "avc1" or "avc3";
            if(video)
            {
                if(++videoTracks!=1||sample.End-sample.Start<28)return null;
                width=BinaryPrimitives.ReadUInt16BigEndian(bytes[(sample.Start+24)..]);
                height=BinaryPrimitives.ReadUInt16BigEndian(bytes[(sample.Start+26)..]);
                if(width is <2 or >4096||height is <2 or >4096||(long)width*height>16_000_000)return null;
            }
            else if(sample.Type!="mp4a"||++audioTracks!=1)return null;
            uint entries=BinaryPrimitives.ReadUInt32BigEndian(bytes[(stts.Start+4)..]);
            if(entries==0||entries>10_000||stts.End-stts.Start!=8+8L*entries)return null;
            ulong frames=0,ticks=0;
            for(int i=0;i<entries;i++)
            {
                int offset=stts.Start+8+i*8;
                uint count=BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
                uint delta=BinaryPrimitives.ReadUInt32BigEndian(bytes[(offset+4)..]);
                if(count==0||delta==0)return null;
                frames+=count;
                if(frames>(video?(hls?10800u:3600u):(hls?30000u:10000u)))return null;
                ticks+=(ulong)count*delta;
            }
            if((double)ticks/time.Value.Scale>seconds+1||ticks!=time.Value.Duration)return null;
        }
        return videoTracks==1?new(seconds,width,height,audioTracks==1):null;
    }

    internal static string[] ProtectedTranscodeArguments(ProtectedTranscodeInput input,bool hls=false)
    {
        List<string> args=
    [
        "-hide_banner","-loglevel","error","-nostdin","-max_alloc","67108864","-threads","1",
        "-protocol_whitelist","pipe","-f","mov","-enable_drefs","0","-use_absolute_path","0","-i","pipe:0",
        "-map","0:v:0","-map","0:a:0?","-sn","-dn","-map_metadata","-1",
        "-filter_threads","1","-vf","bwdif=mode=send_field:parity=auto:deint=interlaced,scale=min(640\\,iw):min(640\\,ih):force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos,format=yuv420p",
        "-t",(input.Seconds+1).ToString("0.###",CultureInfo.InvariantCulture),
        "-c:v","libx264","-preset","fast","-crf","25","-threads","1","-c:a","aac","-b:a","96k",
        "-movflags","frag_keyframe+empty_moov+default_base_moof","-f","mp4","pipe:1"
    ];
        if(hls)args.InsertRange(args.IndexOf("-movflags"),["-sc_threshold","0","-force_key_frames","expr:gte(t,n_forced*4)"]);
        return args.ToArray();
    }

    private sealed record OutputTrack(uint Id,uint Scale,bool Video,int Width,int Height,uint DefaultDuration,uint DefaultSize,uint DefaultFlags);
    internal sealed record ProtectedHlsPart(int Offset,int Length,double Seconds);
    internal sealed record ProtectedTranscodeOutput(double Seconds,int Width,int Height,bool HasAudio,int VideoSamples,
        int InitLength=0,ProtectedHlsPart[]? Segments=null);
    private static uint U32(ReadOnlySpan<byte> b,int at)=>BinaryPrimitives.ReadUInt32BigEndian(b[at..]);

    // Validate the finite local fMP4 result, including track descriptions, time
    // and sample extents. An otherwise valid box header is not enough to prove
    // an output is complete. Never interpret arbitrary external references.
    internal static ProtectedTranscodeOutput? InspectProtectedTranscodeFragment(ReadOnlySpan<byte> data,bool hls=false)
    {
        int maxSeconds=hls?ProtectedHlsMaxSeconds:ProtectedTranscodeMaxSeconds;
        if(data.Length==0||data.Length>ProtectedTranscodeMaxOutput)return null;
        int budget=8192;
        var top=Mp4Boxes(data,0,data.Length,ref budget);
        if(top==null||top.Count<4||top[0].Type!="ftyp"||top[1].Type!="moov")return null;
        var movie=Mp4Boxes(data,top[1].Start,top[1].End,ref budget);
        var mvex=ExactlyOneBox(movie,"mvex");
        if(movie==null||mvex==null||movie.Any(b=>b.Type is not ("mvhd" or "trak" or "mvex" or "udta" or "free")))return null;
        var ext=Mp4Boxes(data,mvex.Start,mvex.End,ref budget);
        if(ext==null||ext.Any(b=>b.Type!="trex"))return null;
        var tracks=new Dictionary<uint,OutputTrack>();
        foreach(var t in movie.Where(b=>b.Type=="trak"))
        {
            var tk=Mp4Boxes(data,t.Start,t.End,ref budget);var tkhd=ExactlyOneBox(tk,"tkhd");var mdia=ExactlyOneBox(tk,"mdia");
            if(tkhd==null||mdia==null)return null;
            var th=data[tkhd.Start..tkhd.End];
            int idOffset=th.Length>0&&th[0]==1?20:12;
            if(th.Length<idOffset+4||th[0]>1)return null;
            uint id=U32(th,idOffset);
            if(id==0||tracks.ContainsKey(id))return null;
            var md=Mp4Boxes(data,mdia.Start,mdia.End,ref budget);var mh=ExactlyOneBox(md,"mdhd");var minf=ExactlyOneBox(md,"minf");
            if(mh==null||minf==null)return null;
            var clock=ReadTranscodeClock(data,mh);
            if(clock==null||clock.Value.Scale==0)return null;
            var mi=Mp4Boxes(data,minf.Start,minf.End,ref budget);var di=ExactlyOneBox(mi,"dinf");var stbl=ExactlyOneBox(mi,"stbl");
            if(di==null||stbl==null)return null;
            var drefs=Mp4Boxes(data,di.Start,di.End,ref budget);var dref=ExactlyOneBox(drefs,"dref");
            if(drefs==null||drefs.Count!=1||dref==null||dref.End-dref.Start!=20||U32(data,dref.Start)!=0||
                U32(data,dref.Start+4)!=1||U32(data,dref.Start+8)!=12||
                !data.Slice(dref.Start+12,4).SequenceEqual("url "u8)||U32(data,dref.Start+16)!=1)return null;
            var table=Mp4Boxes(data,stbl.Start,stbl.End,ref budget);var stsd=ExactlyOneBox(table,"stsd");
            if(table==null||stsd==null||stsd.End-stsd.Start<8||U32(data,stsd.Start)!=0||U32(data,stsd.Start+4)!=1)return null;
            var sample=Mp4Boxes(data,stsd.Start+8,stsd.End,ref budget);
            if(sample==null||sample.Count!=1||sample[0].End-sample[0].Start<8||
                BinaryPrimitives.ReadUInt16BigEndian(data[(sample[0].Start+6)..])!=1)return null;
            bool video=sample[0].Type is "avc1" or "avc3";
            int w=0,h=0;
            if(video)
            {
                if(sample[0].End-sample[0].Start<28)return null;
                w=BinaryPrimitives.ReadUInt16BigEndian(data[(sample[0].Start+24)..]);
                h=BinaryPrimitives.ReadUInt16BigEndian(data[(sample[0].Start+26)..]);
                if(w is <2 or >640||h is <2 or >640||(w&1)!=0||(h&1)!=0)return null;
            }
            else if(sample[0].Type!="mp4a")return null;
            Mp4Box? tr=null;
            foreach(var candidate in ext)
            {
                if(candidate.End-candidate.Start!=24||U32(data,candidate.Start+4)!=id)continue;
                if(tr!=null)return null;tr=candidate;
            }
            if(tr==null||U32(data,tr.Start)!=0||U32(data,tr.Start+8)!=1)return null;
            tracks.Add(id,new(id,clock.Value.Scale,video,w,h,U32(data,tr.Start+12),U32(data,tr.Start+16),U32(data,tr.Start+20)));
        }
        if(tracks.Count is <1 or >2||tracks.Values.Count(t=>t.Video)!=1||ext.Count!=tracks.Count)return null;
        var end=new Dictionary<uint,ulong>();var samples=new Dictionary<uint,long>();
        int index=2,pairs=0;
        var segments=new List<ProtectedHlsPart>();
        while(index+1<top.Count&&top[index].Type=="moof"&&top[index+1].Type=="mdat")
        {
            var moof=top[index];var mdat=top[index+1];int moofStart=top[index-1].End;
            var frag=Mp4Boxes(data,moof.Start,moof.End,ref budget);var mfhd=ExactlyOneBox(frag,"mfhd");
            if(frag==null||mfhd==null||frag.Any(b=>b.Type is not ("mfhd" or "traf"))||
                mfhd.End-mfhd.Start!=8||U32(data,mfhd.Start)!=0||U32(data,mfhd.Start+4)!=(uint)(pairs+1))return null;
            var spans=new List<(long Start,long End)>();var seen=new HashSet<uint>();double partSeconds=0;
            foreach(var traf in frag.Where(b=>b.Type=="traf"))
            {
                var boxes=Mp4Boxes(data,traf.Start,traf.End,ref budget);
                var tfhd=ExactlyOneBox(boxes,"tfhd");var tfdt=ExactlyOneBox(boxes,"tfdt");var trun=ExactlyOneBox(boxes,"trun");
                if(boxes==null||boxes.Count!=3||tfhd==null||tfdt==null||trun==null||tfhd.End-tfhd.Start<8||
                    tfdt.End-tfdt.Start<8||trun.End-trun.Start<12)return null;
                var hd=data[tfhd.Start..tfhd.End];uint hf=U32(hd,0),id=U32(hd,4);
                if((hf&~0x02003au)!=0||(hf&0x020000)==0||!tracks.TryGetValue(id,out var track)||!seen.Add(id))return null;
                uint duration=track.DefaultDuration,size=track.DefaultSize,defaultFlags=track.DefaultFlags;
                int off=8;
                int expectedLength=8+4*((hf&2)!=0?1:0)+4*((hf&8)!=0?1:0)+4*((hf&16)!=0?1:0)+4*((hf&32)!=0?1:0);
                if(hd.Length!=expectedLength)return null;
                if((hf&2)!=0){if(U32(hd,off)!=1)return null;off+=4;}
                if((hf&8)!=0){duration=U32(hd,off);off+=4;}
                if((hf&16)!=0){size=U32(hd,off);off+=4;}
                if((hf&32)!=0){defaultFlags=U32(hd,off);off+=4;}
                var dt=data[tfdt.Start..tfdt.End];uint ver=U32(dt,0);
                if(ver!=0&&ver!=0x01000000||dt.Length!=(ver==0?8:12))return null;
                ulong timestamp=ver==0?U32(dt,4):BinaryPrimitives.ReadUInt64BigEndian(dt[4..]);
                if(timestamp!=end.GetValueOrDefault(id))return null;
                ulong fragmentStart=timestamp;
                var run=data[trun.Start..trun.End];uint rf=U32(run,0),count=U32(run,4);
                if((rf&~0x01000f05u)!=0||(rf&1)==0||count==0||count>12000||((rf&4)!=0&&(rf&0x400)!=0))return null;
                int position=12+((rf&4)!=0?4:0),fields=0;
                for(uint bit=0x100;bit<=0x800;bit<<=1)if((rf&bit)!=0)fields++;
                if(run.Length!=position+4L*fields*count)return null;
                long start=(long)moofStart+BinaryPrimitives.ReadInt32BigEndian(run[8..]),length=0;
                if(start<mdat.Start||start>=mdat.End)return null;
                long accumulated=samples.GetValueOrDefault(id)+count;
                if(accumulated>(track.Video?(hls?21600:7200):(hls?30000:12000)))return null;
                uint firstFlags=(rf&4)!=0?U32(run,12):defaultFlags;
                for(int i=0;i<count;i++)
                {
                    uint dur=duration,sz=size;
                    if((rf&0x100)!=0){dur=U32(run,position);position+=4;}
                    if((rf&0x200)!=0){sz=U32(run,position);position+=4;}
                    if((rf&0x400)!=0){if(i==0)firstFlags=U32(run,position);position+=4;}
                    if((rf&0x800)!=0)position+=4;
                    if(dur==0||sz==0)return null;
                    timestamp+=dur;length+=sz;
                    if((double)timestamp/track.Scale>maxSeconds+1||length>mdat.End-start)return null;
                }
                if(hls&&track.Video)
                {
                    // Each HLS fragment must start with a known independent
                    // video sample. Never infer sync from its filename.
                    if((firstFlags&0x00010000)!=0||(firstFlags&0x03000000)!=0x02000000)return null;
                    partSeconds=(double)(timestamp-fragmentStart)/track.Scale;
                }
                end[id]=timestamp;samples[id]=accumulated;spans.Add((start,start+length));
            }
            long byteEnd=mdat.Start;
            foreach(var span in spans.OrderBy(x=>x.Start))
            {
                if(span.Start!=byteEnd)return null;
                byteEnd=span.End;
            }
            if(spans.Count==0||byteEnd!=mdat.End)return null;
            if(hls)
            {
                if(partSeconds<=0||partSeconds>6||segments.Count>=46)return null;
                segments.Add(new(moofStart,mdat.End-moofStart,partSeconds));
            }
            pairs++;index+=2;
        }
        if(pairs==0||end.Count!=tracks.Count||!(index==top.Count||index==top.Count-1&&top[index].Type=="mfra"))return null;
        var v=tracks.Values.Single(t=>t.Video);
        return new((double)end[v.Id]/v.Scale,v.Width,v.Height,tracks.Count==2,(int)samples[v.Id],
            hls?top[1].End:0,hls?segments.ToArray():null);
    }

    internal static string? BuildProtectedHlsPlaylist(ProtectedTranscodeOutput output,string token)
        =>token.Length!=64||token.Any(c=>!(c is >= '0' and <= '9' or >= 'a' and <= 'f'))?null:
            BuildProtectedPlaylistCore(output,"?grant="+token);

    // Device extension requires both credentials in headers, never a query
    // capability in the manifest or any cross-origin / absolute segment URL.
    internal static string? BuildProtectedDeviceHlsPlaylist(ProtectedTranscodeOutput output)
        =>BuildProtectedPlaylistCore(output,"");

    private static string? BuildProtectedPlaylistCore(ProtectedTranscodeOutput output,string suffix)
    {
        var parts=output.Segments;
        if(parts==null||parts.Length is <1 or >46||output.InitLength<=0||
            parts.Any(p=>p.Seconds<=0||p.Seconds>6||!double.IsFinite(p.Seconds)))return null;
        var sb=new System.Text.StringBuilder();
        sb.Append("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-INDEPENDENT-SEGMENTS\n#EXT-X-TARGETDURATION:")
            .Append((int)Math.Ceiling(parts.Max(p=>p.Seconds))).Append('\n');
        sb.Append("#EXT-X-MAP:URI=\"init.mp4").Append(suffix).Append("\"\n");
        for(int i=0;i<parts.Length;i++)
            sb.Append("#EXTINF:").Append(parts[i].Seconds.ToString("0.000000",CultureInfo.InvariantCulture)).Append(",\ns")
                .Append(i.ToString(CultureInfo.InvariantCulture)).Append(".m4s").Append(suffix).Append('\n');
        sb.Append("#EXT-X-ENDLIST\n");
        return sb.ToString();
    }

    internal static bool IsProtectedTranscodeFragment(ReadOnlySpan<byte> data)=>InspectProtectedTranscodeFragment(data)!=null;

    internal static async Task<byte[]?> GenerateProtectedTranscodeAsync(byte[] input,FfmpegProcessRunner runner,string executable,CancellationToken ct,bool hls=false)
    {
        var profile=DescribeProtectedTranscodeInput(input,hls);
        if(profile==null)return null;
        var result=await runner.RunBoundedPipeAsync(executable,ProtectedTranscodeArguments(profile,hls),input,
            ProtectedTranscodeMaxOutput,TimeSpan.FromSeconds(hls?90:40),ct);
        if(result==null)return null;
        var decoded=InspectProtectedTranscodeFragment(result,hls);
        return decoded!=null&&Math.Abs(decoded.Seconds-profile.Seconds)<=0.5&&decoded.HasAudio==profile.HasAudio?result:null;
    }
}
