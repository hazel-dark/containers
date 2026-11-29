using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.Wci;

/// <summary>The normalized file or directory name and its volume prefix as returned by WCIFS.</summary>
internal readonly record struct WciSetupPathIdentity(string NormalizedPath, string VolumeName);

/// <summary>The path identities collected for the root and layers of a WCIFS setup.</summary>
internal sealed class WciSetupPaths
{
    internal WciSetupPaths(WciSetupPathIdentity? root, WciSetupPathIdentity[] layers)
    {
        Root = root;
        Layers = Array.AsReadOnly(layers);
    }

    public WciSetupPathIdentity? Root { get; }
    public IReadOnlyList<WciSetupPathIdentity> Layers { get; }
}

internal static partial class WciFilter
{
    private const uint SetupIdentityControlCode = 0x90394;
    private const uint RootIdentitySelector = 1;
    private const uint LayerIdentitySelector = 2;
    private const int IdentityLengthSize = sizeof(ushort);
    private const int IdentityHeaderSize = 4 * sizeof(ushort);
    private const int ErrorMoreData = 234;

    private delegate int SetupIdentityReader<T>(HANDLE file, uint selector, out T identity);

    /// <summary>Attaches the selected WCIFS instance and reads the identity of each supplied path.</summary>
    /// <param name="rootPath">The optional existing setup root.</param>
    /// <param name="layerPaths">Existing layer paths in setup order.</param>
    /// <param name="instance">The named WCIFS instance to acquire on each volume.</param>
    /// <param name="paths">The discovered paths on success, or null if a stage fails.</param>
    /// <returns>A signed HRESULT from instance acquisition or path discovery.</returns>
    /// <remarks>
    /// This is the discovery stage of WciSetupFilter. It acquires the instance and queries the identity
    /// for the root first, when provided, then for each layer. Attachments remain in place after a later failure.
    /// </remarks>
    public static int DiscoverSetupPaths(string? rootPath, ReadOnlySpan<string> layerPaths, WciFilterInstance instance, out WciSetupPaths? paths) => CollectSetupPaths(rootPath, layerPaths, instance, out paths);

    /// <summary>Reads the root and layer identities used by WciGenerateFilterConfiguration on Server 2025.</summary>
    /// <param name="rootPath">The existing setup root on a volume with an attached WCIFS instance.</param>
    /// <param name="layerPaths">Existing layer paths in setup order on volumes with attached WCIFS instances.</param>
    /// <param name="paths">The collected paths on success, or null if a query fails.</param>
    /// <returns>A signed HRESULT. Server 2022 returns the HRESULT for ERROR_PROC_NOT_FOUND.</returns>
    /// <remarks>Queries WCIFS through each open path handle. This method does not acquire volume instances or submit a registration.</remarks>
    public static int ReadAttachedSetupPaths(string? rootPath, ReadOnlySpan<string> layerPaths, out WciSetupPaths? paths)
    {
        paths = null;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
            return unchecked((int)0x8007007F);

        return CollectSetupPaths(rootPath, layerPaths, instance: null, out paths);
    }

    private static int CollectSetupPaths(string? rootPath, ReadOnlySpan<string?> layerPaths, WciFilterInstance? instance, out WciSetupPaths? paths)
    {
        paths = null;
        try
        {
            var result = CollectSetupPaths(rootPath, layerPaths, instance, ReadSetupIdentity, out var root, out WciSetupPathIdentity[]? layers);
            if (result < 0)
                return result;

            paths = new WciSetupPaths(rootPath is not null || instance is null ? root : null, layers!);
            return 0;
        }
        catch (OutOfMemoryException)
        {
            return unchecked((int)0x8007000E);
        }
    }

    private static int CollectSetupPaths<T>(string? rootPath, ReadOnlySpan<string?> layerPaths, WciFilterInstance? instance, SetupIdentityReader<T> readIdentity, out T root, out T[]? identities)
    {
        root = default!;
        identities = null;

        var useNtFacility = !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100);
        try
        {
            var layers = new T[layerPaths.Length];
            string? instanceName = null;
            if (instance is { } selector)
            {
                instanceName = InstanceName((uint)selector);
                if (instanceName is null)
                    return FromWin32(87); // E_INVALIDARG
            }

            // Setup skips an absent root in its discovery walk. Generate always opens its root argument.
            if (rootPath is not null || instanceName is null)
            {
                var result = ReadSetupPath(rootPath, RootIdentitySelector, instanceName, useNtFacility, readIdentity, out root);
                if (result < 0)
                    return result;
            }

            for (var i = 0; i < layers.Length; i++)
            {
                var result = ReadSetupPath(layerPaths[i], LayerIdentitySelector, instanceName, useNtFacility, readIdentity!, out layers[i]);
                if (result < 0)
                    return result;
            }

            identities = layers;
            return 0;
        }
        catch (OutOfMemoryException)
        {
            return unchecked((int)0x8007000E);
        }
    }

    private static int ReadSetupPath<T>(string? path, uint selector, string? instanceName, bool useNtFacility, SetupIdentityReader<T> readIdentity, out T identity)
    {
        identity = default!;

        // The first NUL terminates the path.
        var result = OpenExistingPath(path, (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES, out var file);
        if (result < 0)
            return result;

        try
        {
            if (instanceName is not null)
            {
                result = AttachFileVolume(file, instanceName, useNtFacility, out _);
                if (result < 0)
                    return result;
            }

            return readIdentity(file, selector, out identity);
        }
        finally
        {
            WcStorageSdk.CloseHandle(file);
        }
    }

    private static int ReadSetupIdentity(HANDLE file, uint selector, out WciSetupPathIdentity identity)
    {
        var result = ReadSetupIdentityRecord(file, selector, out var token);
        if (result < 0)
        {
            identity = default;
            return result;
        }

        return DecodeSetupIdentity(token, out identity);
    }

    internal static int DecodeSetupIdentity(ReadOnlySpan<byte> record, out WciSetupPathIdentity identity)
    {
        identity = default;
        if (record.Length < IdentityHeaderSize)
            return InvalidData;

        int innerLength = BinaryPrimitives.ReadUInt16LittleEndian(record[IdentityLengthSize..]);
        int volumeNameLength = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
        int pathLength = BinaryPrimitives.ReadUInt16LittleEndian(record[6..]);
        if (innerLength > record.Length - IdentityLengthSize || pathLength > innerLength - (IdentityHeaderSize - IdentityLengthSize) || volumeNameLength > pathLength || ((volumeNameLength | pathLength) & 1) != 0)
            return InvalidData;

        // Copy the counted UTF-16 code units without changing their spelling or encoding.
        var path = new string(MemoryMarshal.Cast<byte, char>(record.Slice(IdentityHeaderSize, pathLength)));
        identity = new WciSetupPathIdentity(path, path[..(volumeNameLength / sizeof(char))]);
        return 0;
    }

    // The caller owns the attribute-read handle and any volume attachment.
    internal static int ReadSetupToken(HANDLE file, bool isLayer, out byte[]? token)
    {
        try
        {
            return ReadSetupIdentityRecord(file, isLayer ? LayerIdentitySelector : RootIdentitySelector, out token);
        }
        catch (OutOfMemoryException)
        {
            token = null;
            return unchecked((int)0x8007000E);
        }
    }

    private static int ReadSetupIdentityRecord(HANDLE file, uint selector, out byte[]? token)
    {
        token = null;
        Span<byte> firstReply = stackalloc byte[4];
        firstReply.Clear();
        if (QuerySetupIdentity(file, selector, firstReply, out var returned, out var error))
            return CopySetupIdentityRecord(firstReply, returned, out token);
        if (error != ErrorMoreData)
            return FromFailedWin32(error);
        if (returned < IdentityLengthSize || returned > firstReply.Length)
            return InvalidData;

        var required = BinaryPrimitives.ReadUInt16LittleEndian(firstReply) + IdentityLengthSize;
        var output = new byte[required];
        if (!QuerySetupIdentity(file, selector, output, out returned, out error))
            return FromFailedWin32(error);

        return CopySetupIdentityRecord(output, returned, out token);
    }

    // Keep the counted identity record opaque through registration, including when the first query succeeds.
    internal static int CopySetupIdentityRecord(ReadOnlySpan<byte> output, uint returned, out byte[]? token)
    {
        token = null;
        if (returned < IdentityLengthSize || returned > output.Length)
            return InvalidData;

        var size = BinaryPrimitives.ReadUInt16LittleEndian(output) + IdentityLengthSize;
        if (size > returned)
            return InvalidData;

        token = output[..size].ToArray();
        return 0;
    }

    private static unsafe bool QuerySetupIdentity(HANDLE file, uint selector, Span<byte> output, out uint returned, out int error)
    {
        uint bytes = 0;
        fixed (byte* reply = output)
        {
            bool success = WcStorageSdk.DeviceIoControl(file, SetupIdentityControlCode, &selector, sizeof(uint), reply, (uint)output.Length, &bytes, null);
            error = success ? 0 : Marshal.GetLastPInvokeError();
            returned = bytes;
            return success;
        }
    }
}
