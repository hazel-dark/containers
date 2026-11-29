using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Wdk.System.OfflineRegistry;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using OfflineRegistrySdk = Windows.Wdk.WcStorageSdk;
using static Containers.Windows.WcStorage.WcStorageOfflineRegistry;

namespace Containers.Windows.WcStorage;

public static partial class WcStorageRegistryLayer
{
    /// <summary>Imports registry data already extracted into a layer's Hives directory.</summary>
    /// <param name="layerRoot">The directory containing this layer's Hives folder.</param>
    /// <param name="parentDirectories">Native parent order, immediate parent first and base image last.</param>
    [SupportedOSPlatform(WciPlatform.SupportedVersion)]
    public static void Import(string layerRoot, ReadOnlySpan<string> parentDirectories) => Import(layerRoot, parentDirectories, existingDestination: null);

    [SupportedOSPlatform(WciPlatform.SupportedVersion)]
    internal static void Import(string layerRoot, ReadOnlySpan<string> parentDirectories, WcStorageImportDirectory? existingDestination)
    {
        if (parentDirectories.IsEmpty)
        {
            ImportBaseHives(layerRoot, existingDestination);
            return;
        }

        Import(layerRoot, parentDirectories[0], parentDirectories[^1], existingDestination, ValidateParent);
    }

    private static string ValidateParent(string? path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (path.Contains('\0'))
            throw new ArgumentException("A parent directory contains a NUL character.", nameof(path));

        return path;
    }

    [SupportedOSPlatform(WciPlatform.SupportedVersion)]
    internal static unsafe void Import(string layerRoot, string? immediateParent, string? baseParent, WcStorageImportDirectory? existingDestination, Func<string?, string> resolveParent)
    {
        ArgumentException.ThrowIfNullOrEmpty(layerRoot);
        if (layerRoot.Contains('\0'))
            throw new ArgumentException("The layer directory contains a NUL character.", nameof(layerRoot));

        // Only the 2025 policy probe consumes the last descriptor, before building the immediate parent path.
        var materialize = !ShouldProbeBaseLayer() || !WcStorageLayerCompatibility.SupportsDeltaHives(resolveParent(baseParent));
        var parent = resolveParent(immediateParent);
        foreach (var name in HiveNames)
        {
            var parentBase = parent + @"\Hives\" + name + "_Base";
            var current = layerRoot + @"\Hives\" + name;
            var deltaPath = current + "_Delta";
            ORHKEY delta = default;
            existingDestination?.ValidateExistingHive(layerRoot, name + "_Delta");
            fixed (char* path = deltaPath)
            {
                var status = OfflineRegistrySdk.OROpenHive(new PCWSTR(path), &delta);
                if (status is WIN32_ERROR.ERROR_FILE_NOT_FOUND or WIN32_ERROR.ERROR_PATH_NOT_FOUND)
                {
                    CheckOfflineStatus(WcStorageOfflineRegistry.CreateHive(out var empty, 1), "ORCreateHiveEx");
                    delta = (ORHKEY)empty;
                }
                else
                {
                    CheckOfflineStatus((uint)status, "OROpenHive");
                }
            }

            try
            {
                if (materialize)
                {
                    existingDestination?.ValidateExistingHive(layerRoot, name + "_Base");
                    ImportParentHive(parentBase, current + "_Base", delta);
                }
            }
            finally
            {
                WcStorageOfflineRegistry.CloseHive((nint)delta);
            }
        }
    }

    [SupportedOSPlatform(WciPlatform.SupportedVersion)]
    private static unsafe void ImportParentHive(string parentBase, string destination, ORHKEY delta)
    {
        uint subkeys = 0, values = 0;
        CheckOfflineStatus((uint)OfflineRegistrySdk.ORQueryInfoKey(delta, default, null, &subkeys, null, null, &values, null, null, null, null), "ORQueryInfoKey");
        fixed (char* source = parentBase, target = destination)
        {
            if (subkeys == 0 && values == 0 && WcStorageSdk.CreateHardLink(new PCWSTR(target), new PCWSTR(source), null))
                return;

            const uint genericRead = 0x80000000;

            var file = WcStorageSdk.CreateFile(new PCWSTR(source), genericRead, FILE_SHARE_MODE.FILE_SHARE_READ, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING, 0, default);
            if ((nint)file is 0 or -1)
                throw RegistryError((uint)Marshal.GetLastPInvokeError(), "CreateFileW", parentBase);

            try
            {
                CheckOfflineStatus(WcStorageOfflineRegistry.OpenHiveByHandle((nint)file, out var merged), "OROpenHiveByHandle");
                try
                {
                    WcStorageOfflineMerge.Merge(merged, (nint)delta);
                    if (!WcStorageSdk.DeleteFile(new PCWSTR(target)))
                    {
                        var error = (uint)Marshal.GetLastPInvokeError();
                        if (error != (uint)WIN32_ERROR.ERROR_FILE_NOT_FOUND)
                            throw RegistryError(error, "DeleteFileW", destination);
                    }

                    CheckOfflineStatus(SaveMergedHive(merged, destination, 10, 0, 0), "ORSaveHiveEx");
                }
                finally
                {
                    WcStorageOfflineRegistry.CloseHive(merged);
                }
            }
            finally
            {
                WcStorageSdk.CloseHandle(file);
            }
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("offreg.dll", EntryPoint = "ORSaveHiveEx", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint SaveMergedHive(nint hive, string path, uint major, uint minor, uint flags);
}
