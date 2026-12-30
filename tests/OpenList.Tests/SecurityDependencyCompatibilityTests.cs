using System.Formats.Cbor;

namespace OpenList.Tests;

public class SecurityDependencyCompatibilityTests
{
    [Test]
    public async Task Cbor_Ordinary_Credential_Map_RoundTrip()
    {
        // A normal bounded CBOR map (the shape used by authenticators).
        var writer = new CborWriter();
        writer.WriteStartMap(2);
        writer.WriteInt32(1);
        writer.WriteInt32(2);
        writer.WriteInt32(3);
        writer.WriteInt32(-7);
        writer.WriteEndMap();

        var reader = new CborReader(writer.Encode());
        await Assert.That(reader.ReadStartMap()).IsEqualTo(2);
        await Assert.That(reader.ReadInt32()).IsEqualTo(1);
        await Assert.That(reader.ReadInt32()).IsEqualTo(2);
        await Assert.That(reader.ReadInt32()).IsEqualTo(3);
        await Assert.That(reader.ReadInt32()).IsEqualTo(-7);
        reader.ReadEndMap();
        await Assert.That(reader.BytesRemaining).IsEqualTo(0);
    }
}
