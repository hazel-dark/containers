using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Containers.Windows.WcStorage;

public sealed partial class WcStorageSandboxStubFiles
{
    private void CopyLayerEntry(byte[] sourceToken, string sourceName, byte[] targetToken, string targetName)
    {
        var sourcePath = PathBytes(sourceName);
        var targetPath = PathBytes(targetName);
        Span<byte> message = new byte[0x9a + sourceToken.Length - 2 + targetToken.Length - 2 + sourcePath.Length + targetPath.Length];
        WriteMessageHeader(message, selector: 4, initialStatus: 0x94);
        WriteInstance(message, nameOffset: 0x10, lengthOffset: 0x74);
        BinaryPrimitives.WriteUInt32LittleEndian(message[0x78..], nestingMode == 0 ? InnerTag : OuterTag);

        var cursor = 0x9a;
        WriteField(message, 0x7c, ref cursor, sourceToken.AsSpan(2));
        WriteField(message, 0x84, ref cursor, targetToken.AsSpan(2));
        WriteField(message, 0x8c, ref cursor, sourcePath);
        WriteField(message, 0x94, ref cursor, targetPath);
        Send(message, "Copy a WCIFS layer entry");
    }

    private void CopyLayerPlaceholder(byte[] sourceToken, string sourceName, byte[] targetToken, string targetName, WcStorageSandboxStub stub)
    {
        var sourcePath = PathBytes(sourceName);
        var targetPath = PathBytes(targetName);
        var stubName = PathBytes(stub.RelativeName);
        var stubSize = StubHeaderSize + stubName.Length;
        if (stubSize > MaxReparseBufferSize - ReparseHeaderSize)
            throw new IOException("The WCIFS stub name is too long.", InvalidArgument);

        Span<byte> message = new byte[0xac + sourceToken.Length - 2 + targetToken.Length - 2 + sourcePath.Length + targetPath.Length + stubSize];
        WriteMessageHeader(message, selector: 2, initialStatus: 0xa8);
        WriteInstance(message, nameOffset: 0x14, lengthOffset: 0x78);

        var tag = nestingMode == 0 ? InnerTag : OuterTag;
        BinaryPrimitives.WriteUInt32LittleEndian(message[0x7c..], tag);
        BinaryPrimitives.WriteUInt32LittleEndian(message[0x88..], tag);

        var cursor = 0xac;
        WriteField(message, 0x80, ref cursor, sourceToken.AsSpan(2));
        WriteField(message, 0x8c, ref cursor, targetToken.AsSpan(2));
        WriteField(message, 0x94, ref cursor, sourcePath);
        WriteField(message, 0x9c, ref cursor, targetPath);
        BinaryPrimitives.WriteInt32LittleEndian(message[0xa4..], cursor - 8);
        BinaryPrimitives.WriteInt32LittleEndian(message[0xa8..], stubSize);

        var payload = message[cursor..];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, stub.Version);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[4..], stub.Flags);
        stub.LayerId.TryWriteBytes(payload[8..24]);
        BinaryPrimitives.WriteUInt16LittleEndian(payload[24..], (ushort)stubName.Length);
        stubName.CopyTo(payload[StubHeaderSize..]);
        Send(message, "Create a WCIFS placeholder");
    }

    private static void WriteMessageHeader(Span<byte> message, uint selector, uint initialStatus)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(message, selector);
        BinaryPrimitives.WriteInt32LittleEndian(message[4..], message.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(message[8..], initialStatus);
        BinaryPrimitives.WriteInt32LittleEndian(message[0xc..], message.Length - 8);
    }

    private void WriteInstance(Span<byte> message, int nameOffset, int lengthOffset)
    {
        var name = PathBytes(nestingMode == 0 ? "wcifs Instance" : "wcifs Outer Instance");
        name.CopyTo(message[nameOffset..]);
        BinaryPrimitives.WriteUInt16LittleEndian(message[lengthOffset..], (ushort)name.Length);
    }

    private static void WriteField(Span<byte> message, int header, ref int cursor, ReadOnlySpan<byte> value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(message[header..], cursor - 8);
        BinaryPrimitives.WriteUInt16LittleEndian(message[(header + 4)..], checked((ushort)value.Length));
        value.CopyTo(message[cursor..]);
        cursor += value.Length;
    }

    private static ReadOnlySpan<byte> PathBytes(string value)
    {
        if (value.Length > ushort.MaxValue / sizeof(char))
            throw new IOException("The WCIFS path is too long.", InvalidArgument);

        return MemoryMarshal.AsBytes(value.AsSpan());
    }

    private unsafe void Send(Span<byte> message, string operation)
    {
        ObjectDisposedException.ThrowIf(port == default, this);
        uint returned;
        fixed (byte* buffer = message)
        {
            var size = (uint)message.Length;
            var result = WcStorageSdk.FilterSendMessage(port, buffer, size, buffer, size, &returned).Value;
            ThrowIfFailed(result, operation);
        }

        // A successful transport call can still carry an operation failure in the reply.
        var status = BinaryPrimitives.ReadInt32LittleEndian(message[8..]);
        if (status < 0)
            ThrowIfFailed(FromWin32(unchecked((int)WcStorageSdk.RtlNtStatusToDosError(new NTSTATUS(status)))), operation);
    }
}
