using System.Buffers.Binary;
using Windows.Win32.Foundation;

namespace Containers.Windows.Wci;

internal static partial class WciReparsePointWriter
{
    // WC Storage has already read and validated the existing record before opening for write.
    internal static int MarkExistingSandboxDirectoryPopulated(HANDLE file, Span<byte> payload, int targetPayloadSize, uint nestingMode)
    {
        var status = ReadBasicInfo(file, out var original);
        if (status < 0)
            return status;
        if (!TrySetSandboxDirectoryPopulated(payload, targetPayloadSize))
            return InvalidArgument;

        status = SetMarkerData(file, payload, SelectTag(kind: 0, version: nestingMode));
        return status < 0 ? status : RestoreBasicInfo(file, original);
    }

    internal static int RecoverSandboxDirectoryPopulated(string path, Span<byte> payload, int targetPayloadSize, uint nestingMode)
    {
        // Validate the complete record before starting file-ID recovery.
        if (!TrySetSandboxDirectoryPopulated(payload, targetPayloadSize))
            return InvalidArgument;

        return WciLayerEntryRecovery.SetTyped(path, SelectTag(kind: 0, version: nestingMode), payload);
    }

    private static bool TrySetSandboxDirectoryPopulated(Span<byte> payload, int targetPayloadSize)
    {
        // The write size must equal the header size plus the stored name length.
        if (payload.Length < PayloadHeaderSize || payload.Length != targetPayloadSize || PayloadHeaderSize + BinaryPrimitives.ReadUInt16LittleEndian(payload[NameSizeOffset..]) != targetPayloadSize)
            return false;

        var flags = payload[FlagsOffset..];
        BinaryPrimitives.WriteUInt32LittleEndian(flags, BinaryPrimitives.ReadUInt32LittleEndian(flags) | 4u);
        return true;
    }
}
