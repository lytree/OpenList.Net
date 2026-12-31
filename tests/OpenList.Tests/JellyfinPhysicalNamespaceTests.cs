using OpenList.Media.Endpoints;
namespace OpenList.Tests;

public sealed class JellyfinPhysicalNamespaceTests
{
    [Test]
    public async Task Linux_Bind_And_Escaped_Mounts_Resolve_To_Underlying_Device_Path()
    {
        var ns=JellyfinPhysicalNamespace.ParseLinux([
            "25 1 8:1 / / rw - ext4 /dev/sda1 rw",
            "30 25 8:1 /media/protected/sub /srv/bind rw - ext4 /dev/sda1 rw",
            @"31 25 8:1 /media/protected /srv/alias\040files rw - ext4 /dev/sda1 rw",
            "32 25 8:2 / /other rw - ext4 /dev/sdb1 rw"]);
        await Assert.That(ns).IsNotNull();
        var protectedRoot=ns!.Resolve("/media/protected")!;
        var bind=ns.Resolve("/srv/bind/clip.mp4")!;
        await Assert.That(protectedRoot.Overlaps(bind)).IsTrue();
        await Assert.That(protectedRoot.Overlaps(ns.Resolve("/srv/alias files/clip.mp4")!)).IsTrue();
        await Assert.That(protectedRoot.Overlaps(ns.Resolve("/media/protected-other/clip.mp4")!)).IsFalse();
        await Assert.That(protectedRoot.Overlaps(ns.Resolve("/other/media/protected/clip.mp4")!)).IsFalse();
        await Assert.That(bind.MatchesNative(new NativeSourceVersion("ext","00000008:00000001:000000000000001E","1",1,1,0,1,0))).IsTrue();
        await Assert.That(bind.MatchesNative(new NativeSourceVersion("ext","00000008:00000001:0000000000000019","1",1,1,0,1,0))).IsFalse();
    }

    [Test]
    public async Task Ambiguous_Stacked_Or_Malformed_Linux_Mounts_Fail_Closed()
    {
        var ns=JellyfinPhysicalNamespace.ParseLinux([
            "25 1 8:1 / / rw - ext4 /dev/sda1 rw",
            "30 25 8:1 /x /mount rw - ext4 /dev/sda1 rw",
            "31 25 8:2 /y /mount rw - ext4 /dev/sdb1 rw"]);
        await Assert.That(ns).IsNotNull();
        await Assert.That(ns!.Resolve("/mount/clip.mp4")).IsNull();
        await Assert.That(JellyfinPhysicalNamespace.ParseLinux([@"30 25 8:1 /x /mount\111 rw - ext4 /dev/sda1 rw"])).IsNull();
    }

    [Test]
    public async Task Windows_Duplicate_Drive_Letters_Compare_Device_And_Component_Boundaries()
    {
        var protectedRoot=new JellyfinPhysicalNamespace.Location(@"\Device\HarddiskVolume7",@"\Media\Private",null);
        var same=new JellyfinPhysicalNamespace.Location(@"\Device\harddiskvolume7",@"\media\private\clip.mp4",null);
        var sibling=new JellyfinPhysicalNamespace.Location(@"\Device\HarddiskVolume7",@"\Media\Private-other",null);
        var otherVolume=new JellyfinPhysicalNamespace.Location(@"\Device\HarddiskVolume8",@"\Media\Private",null);
        await Assert.That(protectedRoot.Overlaps(same)).IsTrue();
        await Assert.That(protectedRoot.Overlaps(sibling)).IsFalse();
        await Assert.That(protectedRoot.Overlaps(otherVolume)).IsFalse();
    }
}
