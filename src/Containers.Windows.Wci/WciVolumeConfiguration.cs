using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Containers.Windows.Wci;

/// <summary>Selects the WCIFS instance for a volume configuration request.</summary>
public enum WciFilterInstance : uint
{
    /// <summary>The inner WCIFS instance, which stores the volume option.</summary>
    Inner = 0,

    /// <summary>The outer WCIFS instance, whose handler leaves the volume option unchanged.</summary>
    Outer = 1,
}

public static partial class WciFilter
{
    private const int VolumeConfigurationHeaderSize = 124;
    private const uint ConfigureVolumeCommand = 6;
    private const string NativeVolumeGuidPrefix = @"\??\Volume";
    private const int BracedGuidLength = 38;
    private const int MaxVolumeRootNameLength = ushort.MaxValue / sizeof(char) + 1;

    /// <summary>Sets the WCIFS auto-attach option for an existing caller-controlled volume.</summary>
    /// <param name="volumeId">The Windows mount manager GUID of the volume.</param>
    /// <param name="enabled">Whether the volume metadata enables automatic attachment.</param>
    /// <param name="instance">The WCIFS instance mode. The option applies to the inner instance.</param>
    /// <returns>The signed HRESULT from the volume operation.</returns>
    public static int ConfigureVolumeAutoAttach(Guid volumeId, bool enabled, WciFilterInstance instance)
    {
        Span<char> volumeName = stackalloc char[NativeVolumeGuidPrefix.Length + BracedGuidLength + 1];
        NativeVolumeGuidPrefix.AsSpan().CopyTo(volumeName);
        volumeId.TryFormat(volumeName[NativeVolumeGuidPrefix.Length..^1], out _, "B");
        volumeName[^1] = '\\';
        return ConfigureVolumeAutoAttach(volumeName, enabled, instance);
    }

    /// <summary>Sets the WCIFS auto-attach option for an existing caller-controlled volume.</summary>
    /// <param name="volumeName">A volume name in Filter Manager syntax with a final backslash. The first NUL ends the input and the final character is omitted from the counted name.</param>
    /// <param name="enabled">Whether the volume metadata enables automatic attachment.</param>
    /// <param name="instance">The WCIFS instance mode. The option applies to the inner instance.</param>
    /// <returns>The signed HRESULT from the volume operation.</returns>
    public static int ConfigureVolumeAutoAttach(string? volumeName, bool enabled, WciFilterInstance instance) => ConfigureVolumeAutoAttach(volumeName.AsSpan(), enabled, instance);

    private static unsafe int ConfigureVolumeAutoAttach(ReadOnlySpan<char> volumeName, bool enabled, WciFilterInstance instance)
    {
        var instanceName = InstanceName((uint)instance);
        var terminator = volumeName.IndexOf('\0');
        if (terminator >= 0)
            volumeName = volumeName[..terminator];
        if (instanceName is null || volumeName.IsEmpty || volumeName.Length > MaxVolumeRootNameLength)
            return unchecked((int)0x80070057); // E_INVALIDARG

        var countedName = volumeName[..^1];

        // Reserve space for the final character and exclude it from the counted name.
        var volumeNameBytes = countedName.Length * sizeof(char);
        Span<byte> request;

        try
        {
            request = new byte[VolumeConfigurationHeaderSize + volumeNameBytes + sizeof(char)];
        }
        catch (OutOfMemoryException)
        {
            return unchecked((int)0x8007000E);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(request, ConfigureVolumeCommand);
        BinaryPrimitives.WriteUInt32LittleEndian(request[4..], (uint)request.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(request[8..], 120);
        BinaryPrimitives.WriteUInt32LittleEndian(request[12..], (uint)(request.Length - 8));

        BinaryPrimitives.WriteUInt32LittleEndian(request[16..], enabled ? 1u : 0u);
        BinaryPrimitives.WriteUInt16LittleEndian(request[120..], (ushort)(instanceName.Length * sizeof(char)));
        BinaryPrimitives.WriteUInt16LittleEndian(request[122..], (ushort)volumeNameBytes);
        MemoryMarshal.AsBytes(instanceName.AsSpan()).CopyTo(request[20..120]);

        MemoryMarshal.AsBytes(countedName).CopyTo(request[VolumeConfigurationHeaderSize..]);

        var port = InvalidHandle;
        try
        {
            fixed (char* portName = @"\WcifsPort")
            {
                var result = WciSdk.FilterConnectCommunicationPort(new PCWSTR(portName), 0, null, 0, null, &port).Value;
                if (result != 0)
                    return result;
            }

            uint returned = 0;
            fixed (byte* message = request)
            {
                var size = (uint)request.Length;
                var result = WciSdk.FilterSendMessage(port, message, size, message, size, &returned).Value;
                if (result != 0)
                    return result;
            }

            // Read the operation status from the shared request and reply buffer.
            var status = BinaryPrimitives.ReadInt32LittleEndian(request[8..]);
            return status < 0 ? FromWin32((int)WciSdk.RtlNtStatusToDosError(new NTSTATUS(status))) : 0;
        }
        finally
        {
            if (port != InvalidHandle)
                WciSdk.CloseHandle(port);
        }
    }
}
