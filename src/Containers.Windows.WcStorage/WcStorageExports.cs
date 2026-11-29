using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;

namespace Containers.Windows.WcStorage;

/// <summary>The managed entry points for the Windows Server 2022 and 2025 WC Storage exports.</summary>
/// <remarks>
/// A descriptor span supplies the layer descriptors and their count. Each method
/// returns zero on success or a signed failure HRESULT. Path strings end at their first NUL.
/// Keep the supplied paths and trees stable during the call. A failure can leave filesystem, registry, or filter changes in place.
/// </remarks>
[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public static class WcStorageExports
{
    private const int InvalidArgument = unchecked((int)0x80070057);

    /// <summary>Attaches WCIFS and registers a layer union, borrowing the supplied job handle.</summary>
    /// <remarks>A null job forwards zero. Isolation modes are 0 through 3. Nesting modes 0 and 1 select the inner and outer instances.</remarks>
    public static int WcAttachFilterEx(SafeHandle? job, uint isolationMode, string? scratchRoot, ReadOnlySpan<WcStorageLayerDescriptor> parentLayers, uint nestingMode)
    {
        try
        {
            return WcStorageFilter.Attach(job, isolationMode, NativePath(scratchRoot), NativeLayers(parentLayers), (WcStorageFilterInstance)nestingMode);
        }
        catch (Exception error) when (IsOperationFailure(error))
        {
            return OperationHResult(error);
        }
    }

    /// <summary>Populates a target stub directory and marks it populated on success.</summary>
    /// <remarks>Supply the source directory in the first prepared layer and the target directory beneath the sandbox root.</remarks>
    public static int WcCreateSandboxStubFiles(string? sandboxRoot, ReadOnlySpan<WcStorageLayerDescriptor> parentLayers, string? sourceDirectory, string? targetDirectory, bool expandDirectories, uint nestingMode)
    {
        try
        {
            return WcStorageSandboxStubFiles.Create(NativePath(sandboxRoot), NativeLayers(parentLayers), NativePath(sourceDirectory), NativePath(targetDirectory), expandDirectories, nestingMode);
        }
        catch (Exception error) when (IsOperationFailure(error))
        {
            return OperationHResult(error);
        }
    }

    /// <summary>Removes the selected layer beneath a caller-owned local NTFS image directory.</summary>
    /// <param name="layerPath">The full path to the layer directory.</param>
    /// <param name="recursive">Zero skips directory descent. Any nonzero value enables it.</param>
    public static int WcDestroyLayer(string layerPath, int recursive)
    {
        try
        {
            WcStorageLayerCleanup.DestroyLayer(layerPath, recursive != 0);
            return 0;
        }
        catch (Exception error) when (IsOperationFailure(error))
        {
            return OperationHResult(error);
        }
    }

    /// <summary>Detaches the named WCIFS instance from the volume identified by the mount point.</summary>
    /// <remarks>The mount point ends with a backslash. Nesting modes 0 and 1 select the inner and outer instances.</remarks>
    public static int WcDetachFilterEx(string? volumeMountPoint, uint nestingMode) => WcStorageFilter.Detach(volumeMountPoint, nestingMode);

    /// <summary>Exports filesystem and offline registry data into a separate transport directory.</summary>
    /// <remarks>A null or empty scratch path selects the layer's Files directory. Use parent descriptors in precedence order.</remarks>
    public static int WcExportLayerEx(string layerRoot, string? scratchRoot, string transportDirectory, ReadOnlySpan<WcStorageLayerDescriptor> parentLayers, uint nestingMode)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(layerRoot);
            WcStorageLayerExport.ExportLayer(NativePath(layerRoot), NativePath(scratchRoot), NativePath(transportDirectory), NativeLayers(parentLayers), nestingMode);
            return 0;
        }
        catch (Exception error) when (IsOperationFailure(error))
        {
            return OperationHResult(error);
        }
    }

    /// <summary>Imports a transport into an existing layer directory using the ordered image parents.</summary>
    /// <remarks>Format 0 runs both finalizers. Format 1 extracts the transport and runs only registry finalization.</remarks>
    public static int WcImportLayerEx(string transportDirectory, string layerRoot, ReadOnlySpan<WcStorageLayerDescriptor> parentLayers, uint layerFormat, uint nestingMode)
    {
        try
        {
            WcStorageLayerImport.ImportLayer(NativePath(transportDirectory), NativePath(layerRoot), NativeLayers(parentLayers), layerFormat, nestingMode);
            return 0;
        }
        catch (Exception error) when (IsOperationFailure(error))
        {
            return OperationHResult(error);
        }
    }

    /// <summary>Populates an existing sandbox filesystem root on the calling thread.</summary>
    public static int WcInitializeSandbox(string? sandboxRoot, ReadOnlySpan<WcStorageLayerDescriptor> parentLayers, uint nestingMode)
    {
        try
        {
            return WcStorageInitializeSandbox.Initialize(NativePath(sandboxRoot), NativeLayers(parentLayers), nestingMode);
        }
        catch (Exception error) when (IsOperationFailure(error))
        {
            return OperationHResult(error);
        }
    }

    /// <summary>Populates the sandbox filesystem and initializes offline hives under the separate registry root.</summary>
    /// <remarks>Waits for both workers. Filesystem and registry operation failures are logged by their callbacks. Dispatch failures return a failure HRESULT.</remarks>
    public static int WcInitializeSandboxEx(string? sandboxRoot, string? registryRoot, ReadOnlySpan<WcStorageLayerDescriptor> parentLayers, uint nestingMode)
    {
        try
        {
            return WcStorageInitializeSandboxEx.Initialize(NativePath(sandboxRoot), NativePath(registryRoot), NativeLayers(parentLayers), nestingMode);
        }
        catch (Exception error) when (IsOperationFailure(error))
        {
            return OperationHResult(error);
        }
    }

    [return: NotNullIfNotNull(nameof(path))]
    private static string? NativePath(string? path)
    {
        var end = path?.IndexOf('\0') ?? -1;
        return end < 0 ? path : path![..end];
    }

    private static ReadOnlySpan<WcStorageLayerDescriptor> NativeLayers(ReadOnlySpan<WcStorageLayerDescriptor> layers)
    {
        WcStorageLayerDescriptor[]? copy = null;
        for (var i = 0; i < layers.Length; i++)
        {
            var path = NativePath(layers[i].Path);
            if (ReferenceEquals(path, layers[i].Path))
                continue;

            copy ??= layers.ToArray();
            copy[i] = layers[i] with { Path = path };
        }

        return copy ?? layers;
    }

    private static bool IsOperationFailure(Exception error) => error is ArgumentException or IOException
        or InvalidDataException or UnauthorizedAccessException or ExternalException or SecurityException or OutOfMemoryException;

    private static int OperationHResult(Exception error) => error is ArgumentException ? InvalidArgument : error.HResult;
}
