using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Xunit;

namespace Containers.Windows.Silos.Tests;

public sealed class WcifsWorkspace2019Tests
{
    [Fact]
    public void SparseHardRegistrationAddressesTheSingleLowerInsideTheSiloJob()
    {
        // WcSetUnionContext on 17763 reads offsets relative to the body following the port header.
        var layer = new Guid("12345678-1234-4321-abcd-001122334455");
        byte[] rootToken = [0x11, 0x22, 0x33];
        byte[] lowerToken = [0xaa, 0xbb];

        var message = WcifsWorkspace.BuildSetupMessage2019((nint)0x12345678, rootToken, lowerToken, layer);
        ReadOnlySpan<byte> body = message.AsSpan(8);

        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(message)); // Register union
        Assert.Equal(message.Length, BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(4)));
        Assert.Equal(0xa8, BinaryPrimitives.ReadInt32LittleEndian(body));
        Assert.Equal(body.Length, BinaryPrimitives.ReadInt32LittleEndian(body[4..]));
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(body[8..])); // Root plus lower

        var instanceLength = BinaryPrimitives.ReadUInt16LittleEndian(body[0x70..]);
        Assert.Equal("wcifs Instance", Encoding.Unicode.GetString(body.Slice(0x0c, instanceLength)));
        Assert.Equal(0x80000018u, BinaryPrimitives.ReadUInt32LittleEndian(body[0x74..]));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(body[0x78..])); // SparseHard wire mode
        Assert.Equal(0x12345678L, BinaryPrimitives.ReadInt64LittleEndian(body[0x80..]));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(body[0x98..]));

        Assert.Equal(layer, new Guid(body.Slice(0xa4, 16)));
        AssertToken(body, 0x9c, rootToken, 0);
        AssertToken(body, 0xb8, lowerToken, 4); // InheritSecurity, with the terminal sparse bit cleared
    }

    [Fact]
    public void NativeRegistrationDoesNotReuseAStalePooledStringPointer()
    {
        var pool = ArrayPool<nint>.Shared;
        var prior = pool.Rent(1);
        prior[0] = 1234;
        pool.Return(prior);

        using var strings = new NativeApi.NativeStrings(new string?[] { null });
        var pointers = strings.Pointers;
        var value = pointers[0];
        pointers[0] = 0;
        Assert.Equal((nint)0, value);
    }

    private static void AssertToken(ReadOnlySpan<byte> body, int descriptorOffset, byte[] expected, ushort flags)
    {
        var descriptor = body[descriptorOffset..];
        var offset = BinaryPrimitives.ReadInt32LittleEndian(descriptor);
        var length = BinaryPrimitives.ReadUInt16LittleEndian(descriptor[4..]);
        Assert.Equal(flags, BinaryPrimitives.ReadUInt16LittleEndian(descriptor[6..]));
        Assert.Equal(expected, body.Slice(offset, length).ToArray());
    }
}
