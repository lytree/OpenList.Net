using System.Buffers.Binary;
using System.Text;

namespace OpenList.Media.Endpoints;

internal static partial class LibraryRootDraftEndpoints
{
    // Read only bounded metadata and skip mdat using a seekable, independently
    // verified private snapshot. This is NOT a VFS path reader or authorization.
    internal const int LargeMovieMetadataMax=16*1024*1024;
    internal sealed record LargeMp4Profile(ProtectedTranscodeInput Input,long SourceBytes,int ChunkCount);
    internal static LargeMp4Profile? DescribeLargeMp4(Stream verified, CancellationToken ct)
    {
        if(!verified.CanSeek||!verified.CanRead)return null;
        try
        {
            long total=verified.Length;
            if(total<=TransportMaxBytes||total>BoundedNativeSourceHash.MaxBytes)return null;
            var payloads=new List<(long Start,long End)>();
            byte[]? movie=null;bool ftyp=false;
            long pos=0;int count=0;
            Span<byte> header=stackalloc byte[16];
            while(pos<total)
            {
                ct.ThrowIfCancellationRequested();
                if(++count>64||total-pos<8)return null;
                verified.Position=pos;verified.ReadExactly(header[..8]);
                ulong size=BinaryPrimitives.ReadUInt32BigEndian(header);
                var kind=Encoding.ASCII.GetString(header[4..8]);
                int head=8;
                if(size==1)
                {
                    if(total-pos<16)return null;
                    verified.ReadExactly(header[8..]);size=BinaryPrimitives.ReadUInt64BigEndian(header[8..]);head=16;
                }
                if(size<(ulong)head||size>(ulong)(total-pos))return null;
                long end=pos+(long)size;
                switch(kind)
                {
                    case "ftyp":
                        if(ftyp||movie!=null||payloads.Count!=0||size>4096||size<(ulong)(head+8))return null;
                        ftyp=true;break;
                    case "moov":
                        if(!ftyp||movie!=null||payloads.Count!=0||size>LargeMovieMetadataMax)return null;
                        int len=(int)size-head;
                        if(len<8)return null;
                        movie=new byte[len];verified.Position=pos+head;verified.ReadExactly(movie);break;
                    case "mdat":
                        if(movie==null||end<=pos+head||payloads.Count>=16)return null;
                        payloads.Add((pos+head,end));break;
                    case "free":case "skip":case "wide":break;
                    default:return null;
                }
                pos=end;
            }
            if(!ftyp||movie==null||payloads.Count==0||pos!=total)return null;
            var moov=new Mp4Box("moov",0,movie.Length);
            int budget=8192;
            if(!IsSelfContainedTransportMovie(movie,moov,ref budget))return null;
            var profile=DescribeProtectedTranscodeMovie(movie,moov,hls:true);
            if(profile==null)return null;
            var ranges=VerifyLargeChunkExtents(movie,moov,payloads,ct);
            return ranges>0?new(profile,total,ranges):null;
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException){return null;}
        finally{try{verified.Position=0;}catch{}}
    }

    // Decode stsc/stsz/stco/co64 exactly, never accept sample locations
    // outside the proven mdat payloads or overlapping another track.
    private static int VerifyLargeChunkExtents(ReadOnlySpan<byte> movie,Mp4Box moov,List<(long Start,long End)> payloads,CancellationToken ct)
    {
        int budget=8192;
        var boxes=Mp4Boxes(movie,moov.Start,moov.End,ref budget);
        if(boxes==null)return 0;
        var ranges=new List<(long Start,long End)>();
        foreach(var track in boxes.Where(b=>b.Type=="trak"))
        {
            var tk=Mp4Boxes(movie,track.Start,track.End,ref budget);var mdia=ExactlyOneBox(tk,"mdia");
            if(mdia==null)return 0;
            var md=Mp4Boxes(movie,mdia.Start,mdia.End,ref budget);var minf=ExactlyOneBox(md,"minf");
            if(minf==null)return 0;
            var mi=Mp4Boxes(movie,minf.Start,minf.End,ref budget);var stbl=ExactlyOneBox(mi,"stbl");
            if(stbl==null)return 0;
            var table=Mp4Boxes(movie,stbl.Start,stbl.End,ref budget);var stsc=ExactlyOneBox(table,"stsc");
            var stsz=ExactlyOneBox(table,"stsz");var stts=ExactlyOneBox(table,"stts");
            var stco=ExactlyOneBox(table,"stco");var co64=ExactlyOneBox(table,"co64");
            if(table==null||stsc==null||stsz==null||stts==null||(stco==null)==(co64==null))return 0;
            var offsets=stco??co64!;int offsetSize=stco==null?8:4;
            var c=movie[stsc.Start..stsc.End];var z=movie[stsz.Start..stsz.End];var o=movie[offsets.Start..offsets.End];
            var t=movie[stts.Start..stts.End];
            if(c.Length<8||z.Length<12||o.Length<8||t.Length<8||U32(c,0)!=0||U32(z,0)!=0||U32(o,0)!=0||U32(t,0)!=0)return 0;
            uint mappings=U32(c,4),chunks=U32(o,4),defaultSize=U32(z,4),sampleCount=U32(z,8),timeEntries=U32(t,4);
            if(mappings is 0 or >30000||chunks is 0 or >30000||sampleCount is 0 or >30000||timeEntries is 0 or >10000||
                c.Length!=8L+12L*mappings||o.Length!=8L+offsetSize*(long)chunks||
                z.Length!=12L+(defaultSize==0?4L*sampleCount:0)||t.Length!=8L+8L*timeEntries)return 0;
            ulong timedSamples=0;
            for(int k=0;k<timeEntries;k++)timedSamples+=U32(t,8+8*k);
            if(timedSamples!=sampleCount)return 0;
            uint previous=0;
            for(int k=0;k<mappings;k++)
            {
                int at=8+k*12;uint first=U32(c,at),per=U32(c,at+4);
                if(first<=previous||first>chunks||per==0||per>sampleCount||U32(c,at+8)!=1||k==0&&first!=1)return 0;
                previous=first;
            }
            int mapping=0,sample=0;
            for(int k=0;k<chunks;k++)
            {
                ct.ThrowIfCancellationRequested();
                while(mapping+1<mappings&&U32(c,8+(mapping+1)*12)==(uint)k+1)mapping++;
                uint per=U32(c,12+mapping*12);
                if((long)sample+per>sampleCount)return 0;
                ulong start=offsetSize==4?U32(o,8+k*4):BinaryPrimitives.ReadUInt64BigEndian(o[(8+k*8)..]);
                if(start>long.MaxValue)return 0;
                long offset=(long)start,bytes=0;
                for(int n=0;n<per;n++)
                {
                    uint size=defaultSize==0?U32(z,12+4*sample):defaultSize;
                    if(size==0||size>BoundedNativeSourceHash.MaxBytes||bytes>BoundedNativeSourceHash.MaxBytes-size)return 0;
                    bytes+=size;sample++;
                }
                if(bytes<=0||offset>long.MaxValue-bytes)return 0;
                long end=offset+bytes;
                if(!payloads.Any(m=>offset>=m.Start&&end<=m.End))return 0;
                ranges.Add((offset,end));if(ranges.Count>50000)return 0;
            }
            if(sample!=sampleCount)return 0;
        }
        long prev=0;
        foreach(var range in ranges.OrderBy(r=>r.Start))
        {
            if(range.Start<prev)return 0;
            prev=range.End;
        }
        return ranges.Count;
    }
}
