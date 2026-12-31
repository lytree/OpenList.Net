using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// VFS path disjointness alone is not physical disjointness. Map a local
// address to its underlying device + relative filesystem path, including
// Linux bind mounts and Windows duplicate drive letters. Unknown layouts
// are not eligible for the isolated mixed compatibility slice.
internal sealed class JellyfinPhysicalNamespace
{
    internal sealed record Location(string Device,string Path,ulong? MountId)
    {
        internal bool Overlaps(Location other)
        {
            if(!Device.Equals(other.Device,StringComparison.OrdinalIgnoreCase))return false;
            bool windows=MountId==null&&other.MountId==null;
            var comparison=windows?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
            string sep=windows?"\\":"/";
            bool Contains(string parent,string child)=>child.Equals(parent,comparison)||
                child.StartsWith(parent.EndsWith(sep,StringComparison.Ordinal)?parent:parent+sep,comparison);
            return Contains(Path,other.Path)||Contains(other.Path,Path);
        }

        internal bool MatchesNative(NativeSourceVersion native)
        {
            if(MountId==null)return native.Platform=="ntfs";
            if(native.Platform!="ext")return false;
            var fields=native.Volume.Split(':');
            return fields.Length==3&&uint.TryParse(fields[0],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out var major)&&
                uint.TryParse(fields[1],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out var minor)&&
                ulong.TryParse(fields[2],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out var id)&&
                id==MountId&&Device==$"{major}:{minor}";
        }
    }
    private sealed record LinuxMount(ulong Id,string Device,string Root,string Point);
    private readonly LinuxMount[]? _linux;
    private JellyfinPhysicalNamespace(LinuxMount[]? linux) => _linux=linux;

    internal static JellyfinPhysicalNamespace? Capture()
    {
        if(OperatingSystem.IsWindows())return new(null);
        if(!OperatingSystem.IsLinux())return null;
        try{return ParseLinux(File.ReadLines("/proc/self/mountinfo"));}
        catch(Exception ex) when(ex is not OutOfMemoryException){return null;}
    }

    internal static JellyfinPhysicalNamespace? ParseLinux(IEnumerable<string> lines)
    {
        var mounts=new List<LinuxMount>();
        foreach(var line in lines)
        {
            if(mounts.Count>=4096||line.Length>32768)return null;
            var fields=line.Split(' ',StringSplitOptions.RemoveEmptyEntries);
            var separator=Array.IndexOf(fields,"-");
            if(fields.Length<10||separator<6||separator+3>=fields.Length||
                !ulong.TryParse(fields[0],out var id)||id==0)return null;
            var dev=fields[2].Split(':');
            if(dev.Length!=2||!uint.TryParse(dev[0],out var major)||!uint.TryParse(dev[1],out var minor))return null;
            var root=Decode(fields[3]);var point=Decode(fields[4]);
            if(root==null||point==null||!MediaScanRootPlan.IsCanonicalPath(root)||!MediaScanRootPlan.IsCanonicalPath(point))return null;
            mounts.Add(new(id,$"{major}:{minor}",root,point));
        }
        return mounts.Count==0?null:new(mounts.ToArray());
    }

    private static string? Decode(string value)
    {
        // mountinfo escapes whitespace and backslash in octal; unknown
        // escape forms or noncanonical paths are not usable.
        var result=new StringBuilder(value.Length);
        for(int i=0;i<value.Length;i++)
        {
            if(value[i]!='\\'){result.Append(value[i]);continue;}
            if(i+3>=value.Length)return null;
            var code=value.Substring(i+1,3);
            char decoded=code switch{"040"=>' ',"011"=>'\t',"012"=>'\n',"134"=>'\\',_=>'\0'};
            if(decoded=='\0')return null;
            result.Append(decoded);i+=3;
        }
        return result.ToString();
    }

    internal Location? Resolve(string path)
    {
        if(_linux!=null)
        {
            if(!MediaScanRootPlan.IsCanonicalPath(path))return null;
            var matches=_linux.Where(m=>MediaRootPathContains(m.Point,path)).OrderByDescending(m=>m.Point.Length).Take(2).ToArray();
            if(matches.Length==0||matches.Length>1&&matches[0].Point.Length==matches[1].Point.Length)return null;
            var m=matches[0];
            var suffix=path==m.Point?"":path[(m.Point=="/"?1:m.Point.Length+1)..];
            var actual=suffix.Length==0?m.Root:m.Root=="/"?"/"+suffix:m.Root+"/"+suffix;
            return new(m.Device,actual,m.Id);
        }
        if(!OperatingSystem.IsWindows())return null;
        try
        {
            var full=Path.GetFullPath(path);
            if(full.Length<3||!char.IsAsciiLetter(full[0])||full[1]!=':'||full[2]!='\\')return null;
            var target=new StringBuilder(32768);
            if(QueryDosDevice(full[..2],target,target.Capacity)==0)return null;
            var names=target.ToString().Split('\0',StringSplitOptions.RemoveEmptyEntries);
            const string prefix=@"\Device\HarddiskVolume";
            // Refuse SUBST/UNC/redirected disks and ambiguous mappings.
            if(names.Length!=1||!names[0].StartsWith(prefix,StringComparison.OrdinalIgnoreCase)||
                names[0].Length==prefix.Length||!names[0][prefix.Length..].All(char.IsAsciiDigit))return null;
            var relative=full[2..].TrimEnd('\\');
            return new(names[0],relative.Length==0?"\\":relative,null);
        }
        catch(Exception ex) when(ex is not OutOfMemoryException){return null;}
    }

    private static bool MediaRootPathContains(string root,string path)=>
        root=="/"||root==path||path.StartsWith(root+"/",StringComparison.Ordinal);

    [DllImport("kernel32.dll",EntryPoint="QueryDosDeviceW",SetLastError=true,CharSet=CharSet.Unicode)]
    private static extern uint QueryDosDevice(string name,StringBuilder target,int length);
}
