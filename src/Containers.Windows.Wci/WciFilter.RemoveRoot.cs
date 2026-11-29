using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Windows.Win32;

namespace Containers.Windows.Wci;

public static partial class WciFilter
{
    /// <summary>Removes the WCIFS root registration selected by the path and filter instance.</summary>
    /// <param name="job">The native job argument. Pass zero for ordinary volume-root registration removal.
    /// A nonzero handle is borrowed and forwarded unchanged. Keep it open until the call returns.</param>
    /// <param name="rootPath">The existing root path whose identity WCIFS should resolve.</param>
    /// <param name="instance">The inner or outer WCIFS instance on the containing volume.</param>
    /// <returns>The signed HRESULT from path discovery, filter communication, or the removal reply.</returns>
    public static int RemoveRoot(nint job, string? rootPath, WciFilterInstance instance)
    {
        var instanceName = InstanceName((uint)instance);
        if (instanceName is null || rootPath is null)
            return FromWin32(87); // E_INVALIDARG

        try
        {
            var useNtFacility = !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100);
            var status = ReadSetupPath(rootPath, RootIdentitySelector, instanceName, useNtFacility, ReadSetupIdentityRecord, out byte[]? root);
            if (status < 0)
                return status;

            var message = BuildRemoveRootMessage(job, root!, instance, instanceName);
            return SendFilterMessage(message, checkReplyOperation: false);
        }
        catch (OutOfMemoryException)
        {
            return FromWin32(14); // E_OUTOFMEMORY
        }
    }

    internal static byte[] BuildRemoveRootMessage(nint job, ReadOnlySpan<byte> root, WciFilterInstance instance, string instanceName)
    {
        const uint removeRootOperation = 8;
        const int fixedBodySize = 0xa0;
        const int tokenReferenceOffset = 0x9c;
        const int tokenOffset = ConfigurationMessageHeaderSize + fixedBodySize;

        var buffer = new byte[tokenOffset + root.Length - IdentityLengthSize];
        Span<byte> message = buffer;
        BinaryPrimitives.WriteUInt32LittleEndian(message, removeRootOperation);
        BinaryPrimitives.WriteInt32LittleEndian(message[4..], message.Length);
        BinaryPrimitives.WriteInt32LittleEndian(message[8..], fixedBodySize);
        BinaryPrimitives.WriteInt32LittleEndian(message[0xc..], message.Length - ConfigurationMessageHeaderSize);

        var name = MemoryMarshal.AsBytes(instanceName.AsSpan());
        name.CopyTo(message[0x14..0x78]);
        BinaryPrimitives.WriteUInt16LittleEndian(message[0x78..], (ushort)name.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(message[0x7c..], instance == WciFilterInstance.Outer ? WciSdk.IO_REPARSE_TAG_WCI_1 : WciSdk.IO_REPARSE_TAG_WCI);
        BinaryPrimitives.WriteInt64LittleEndian(message[0x80..], job);
        BinaryPrimitives.WriteUInt32LittleEndian(message[0x98..], 1);
        WriteFilterConfigurationToken(message, tokenReferenceOffset, tokenOffset, root, flags: 0);
        return buffer;
    }
}
