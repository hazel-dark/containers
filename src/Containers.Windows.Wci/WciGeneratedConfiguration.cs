using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Windows.Win32;

namespace Containers.Windows.Wci;

/// <summary>The WCIFS isolation modes used by setup and configuration generation.</summary>
public enum WciIsolationMode : uint
{
    Hard = 0,
    Soft = 1,
    SparseSoft = 2,
    SparseHard = 3,
}

/// <summary>The layer descriptor flags used by WCIFS setup.</summary>
[Flags]
public enum WciSetupLayerFlags : uint
{
    None = 0,
    Dirty = 1,
    Base = 2,
    Host = 4,
    Sparse = 8,
    InheritSecurity = 16,
}

/// <summary>A layer ID, descriptor flags, and existing layer path supplied in lookup order.</summary>
public readonly record struct WciSetupLayer(Guid Id, WciSetupLayerFlags Flags, string? Path);

/// <summary>An owned WCIFS configuration.</summary>
/// <remarks>Submit it in the generating process and keep any borrowed job handle open through submission.</remarks>
public sealed class WciGeneratedConfiguration
{
    private int? replyNtStatus;

    internal WciGeneratedConfiguration(byte[] message, SafeHandle? job)
    {
        Message = message;
        Job = job;
    }

    /// <summary>Copies the generated message, including any changes WCIFS made during the latest submission.</summary>
    public byte[] ToArray()
    {
        lock (Message)
            return (byte[])Message.Clone();
    }

    /// <summary>The signed NTSTATUS inspected on the latest submission, or null when no status was read.</summary>
    public int? ReplyNtStatus
    {
        get
        {
            lock (Message)
                return replyNtStatus;
        }
        internal set => replyNtStatus = value;
    }

    internal byte[] Message { get; }
    internal SafeHandle? Job { get; }
}

public static partial class WciFilter
{
    private const int ConfigurationMessageHeaderSize = 8;
    private const int ConfigurationRootReferenceOffset = 0xa4;
    private const int ConfigurationLayerTableOffset = 0xac;
    private const int ConfigurationLayerSize = 28;

    /// <summary>Generates a WCIFS configuration for an existing root and ordered layers on attached volumes.</summary>
    /// <param name="siloJob">The caller-owned job handle to forward to WCIFS. Null encodes zero for volume registration.</param>
    /// <param name="mode">The WCIFS isolation mode.</param>
    /// <param name="rootPath">The existing root path whose identity WCIFS should resolve.</param>
    /// <param name="layers">The existing layer paths and metadata in lookup order.</param>
    /// <param name="instance">The named WCIFS instance for the configuration.</param>
    /// <param name="configuration">The owned configuration on success.</param>
    /// <returns>A signed HRESULT. Server 2022 returns the HRESULT for ERROR_PROC_NOT_FOUND.</returns>
    /// <remarks>Keep the job open and the root and layer paths stable through submission.</remarks>
    public static int GenerateFilterConfiguration(SafeHandle? siloJob, WciIsolationMode mode, string? rootPath, ReadOnlySpan<WciSetupLayer> layers, WciFilterInstance instance, out WciGeneratedConfiguration? configuration)
    {
        uint size = 0;
        return GenerateFilterConfiguration(siloJob, mode, rootPath, layers, instance, ref size, out configuration);
    }

    /// <summary>Generates a configuration and reports the native allocation size in bytes.</summary>
    /// <remarks>The builder writes <paramref name="configurationSize"/> after allocating the message, before
    /// validating the instance. Earlier failures preserve the caller's value.</remarks>
    public static int GenerateFilterConfiguration(
        SafeHandle? siloJob,
        WciIsolationMode mode,
        string? rootPath,
        ReadOnlySpan<WciSetupLayer> layers,
        WciFilterInstance instance,
        ref uint configurationSize,
        out WciGeneratedConfiguration? configuration)
    {
        configuration = null;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
            return FromWin32(127); // ERROR_PROC_NOT_FOUND

        var jobRetained = false;
        try
        {
            var descriptors = layers.ToArray();
            var layerPaths = new string?[descriptors.Length];
            for (var i = 0; i < descriptors.Length; i++)
                layerPaths[i] = descriptors[i].Path;

            var result = CollectSetupPaths(rootPath, layerPaths, instance: null, ReadSetupIdentityRecord, out var root, out byte[]?[]? tokens);
            if (result != 0)
                return result;
            if ((uint)mode > (uint)WciIsolationMode.SparseHard)
                return FromWin32(87); // E_INVALIDARG

            siloJob?.DangerousAddRef(ref jobRetained);

            var job = siloJob?.DangerousGetHandle() ?? 0;
            result = BuildFilterConfiguration(job, (uint)mode, root, tokens, descriptors, instance, ref configurationSize, out var request);
            if (result != 0)
                return result;

            configuration = new WciGeneratedConfiguration(request!, siloJob);
            return 0;
        }
        catch (ObjectDisposedException)
        {
            return FromWin32(6); // ERROR_INVALID_HANDLE
        }
        catch (OutOfMemoryException)
        {
            return FromWin32(14); // E_OUTOFMEMORY
        }
        finally
        {
            if (jobRetained)
                siloJob!.DangerousRelease();
        }
    }

    // The request borrows the caller's handle.
    internal static int BuildFilterConfiguration(
        nint job,
        uint mode,
        byte[]? root,
        ReadOnlySpan<byte[]?> tokens,
        ReadOnlySpan<WciSetupLayer> layers,
        WciFilterInstance instance,
        ref uint configurationSize,
        out byte[]? message)
    {
        message = null;
        if (mode > (uint)WciIsolationMode.SparseHard || root is null || tokens.Length != layers.Length)
            return FromWin32(87); // E_INVALIDARG

        var tokenStart = ConfigurationLayerTableOffset + (long)layers.Length * ConfigurationLayerSize;
        var size = tokenStart + root.Length - IdentityLengthSize;
        foreach (var token in tokens)
            size += token!.Length - IdentityLengthSize;

        if (size > Array.MaxLength)
            return FromWin32(14); // E_OUTOFMEMORY

        try
        {
            var payload = new byte[(int)size];
            configurationSize = (uint)payload.Length;

            var instanceName = InstanceName((uint)instance);
            if (instanceName is null)
                return FromWin32(87); // E_INVALIDARG

            Span<byte> request = payload;
            WriteFilterConfigurationHeader(request, job, (WciIsolationMode)mode, layers.Length, instance, instanceName);

            var tokenOffset = WriteFilterConfigurationToken(request, ConfigurationRootReferenceOffset, (int)tokenStart, root, flags: 0);
            var descriptorOffset = ConfigurationLayerTableOffset;
            for (var i = 0; i < layers.Length; i++)
            {
                var layer = layers[i];
                layer.Id.TryWriteBytes(request.Slice(descriptorOffset, 16));

                var flags = mode >= (uint)WciIsolationMode.SparseSoft ? (ushort)2 : (ushort)0;
                if ((layer.Flags & WciSetupLayerFlags.Base) != 0)
                    flags |= 1;
                if ((layer.Flags & WciSetupLayerFlags.Sparse) != 0)
                    flags |= 2;
                if ((layer.Flags & WciSetupLayerFlags.InheritSecurity) != 0)
                    flags |= 4;
                if (i == layers.Length - 1)
                    flags &= 0xfffd;

                // Skip the GUID and four reserved bytes before writing the descriptor's token reference.
                tokenOffset = WriteFilterConfigurationToken(request, descriptorOffset + 20, tokenOffset, tokens[i], flags);
                descriptorOffset += ConfigurationLayerSize;
            }

            message = payload;
            return 0;
        }
        catch (OutOfMemoryException)
        {
            return FromWin32(14); // E_OUTOFMEMORY
        }
    }

    private static void WriteFilterConfigurationHeader(Span<byte> request, nint job, WciIsolationMode mode, int layerCount, WciFilterInstance instance, string instanceName)
    {
        var soft = mode == WciIsolationMode.Soft;
        var outer = instance == WciFilterInstance.Outer;
        BinaryPrimitives.WriteUInt32LittleEndian(request, soft ? 10u : 0u);
        BinaryPrimitives.WriteInt32LittleEndian(request[4..], request.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(request[8..], soft ? 1u : 0xa8u);
        BinaryPrimitives.WriteInt32LittleEndian(request[0xc..], request.Length - ConfigurationMessageHeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(request[0x10..], layerCount + 1);

        var name = MemoryMarshal.AsBytes(instanceName.AsSpan());
        name.CopyTo(request[0x14..0x78]);
        BinaryPrimitives.WriteUInt16LittleEndian(request[0x78..], (ushort)name.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(request[0x7c..], outer ? WciSdk.IO_REPARSE_TAG_WCI_1 : WciSdk.IO_REPARSE_TAG_WCI);

        if (soft)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(request[0x80..], outer ? WciSdk.IO_REPARSE_TAG_WCI_LINK_1 : WciSdk.IO_REPARSE_TAG_WCI_LINK);
            BinaryPrimitives.WriteUInt32LittleEndian(request[0x84..], 1);
        }
        else if (mode == WciIsolationMode.SparseSoft)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(request[0x80..], 2);
        }

        BinaryPrimitives.WriteInt64LittleEndian(request[0x88..], job);
        BinaryPrimitives.WriteUInt32LittleEndian(request[0xa0..], 1);
    }

    private static int WriteFilterConfigurationToken(Span<byte> request, int referenceOffset, int tokenOffset, ReadOnlySpan<byte> record, ushort flags)
    {
        // The record came from the fixed setup identity query. Copy the bytes after its outer count.
        var token = record[IdentityLengthSize..];
        var reference = request.Slice(referenceOffset, 8);
        BinaryPrimitives.WriteInt32LittleEndian(reference, tokenOffset - ConfigurationMessageHeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(reference[4..], (ushort)token.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(reference[6..], flags);
        token.CopyTo(request[tokenOffset..]);
        return tokenOffset + token.Length;
    }
}
