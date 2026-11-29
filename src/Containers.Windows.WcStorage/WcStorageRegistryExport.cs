using System.Diagnostics.Tracing;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using static Containers.Windows.WcStorage.WcStorageOfflineRegistry;

namespace Containers.Windows.WcStorage;

/// <summary>Exports the offline registry directory and delta hives of a Windows container layer.</summary>
[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public static class WcStorageRegistryExport
{
    private const int MaximumPath = 260;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;

    /// <summary>Writes the Hives directory and its five normalized delta hives to the callback's backup stream handles.</summary>
    /// <remarks>Callbacks receive the empty name for Hives and a name beginning with a backslash for each hive file.
    /// Each callback transfers ownership of a writable handle to the exporter.</remarks>
    public static void ExportLayerStream(string layerRoot, WcStorageExportTarget openTarget) => ExportLayerStream(layerRoot, openTarget, requireOrdinarySource: false);

    internal static unsafe void ExportLayerStream(string layerRoot, WcStorageExportTarget openTarget, bool requireOrdinarySource)
    {
        ArgumentException.ThrowIfNullOrEmpty(layerRoot);
        ArgumentNullException.ThrowIfNull(openTarget);
        if (layerRoot.Contains('\0'))
            throw new ArgumentException("The layer directory contains a NUL character.", nameof(layerRoot));

        var hiveDirectory = layerRoot + @"\Hives";
        var tempDirectory = stackalloc char[MaximumPath + 4];
        new Span<char>(tempDirectory, MaximumPath + 4).Clear();

        // CsWin32 exposes the wide name and does not capture last error for this API.
        Marshal.SetLastSystemError(0);

        var tempLength = WcStorageSdk.GetTempPath2W(MaximumPath, new PWSTR(tempDirectory));
        if (tempLength == 0)
            throw RegistryError((uint)Marshal.GetLastSystemError(), "GetTempPath2W");
        if (tempLength > MaximumPath)
            throw RegistryError(0x8000ffff, "GetTempPath2W");

        ExportEntry(hiveDirectory, "", tempDirectory, openTarget, requireOrdinarySource);
        foreach (var name in WcStorageRegistryLayer.HiveNames)
            ExportEntry(hiveDirectory, "\\" + name + "_Delta", tempDirectory, openTarget, requireOrdinarySource);
    }

    private static unsafe void ExportEntry(string hiveDirectory, string relativeName, char* tempDirectory, WcStorageExportTarget openTarget, bool requireOrdinarySource)
    {
        var path = hiveDirectory + relativeName;
        if (requireOrdinarySource)
            WcStorageFileSystemExport.RejectRedirectedPath(path);

        var original = OpenRegistryFile(path, GenericRead, FILE_CREATION_DISPOSITION.OPEN_EXISTING, FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS);
        try
        {
            if (relativeName.Length == 0)
                WcStorageExportFile.Write(relativeName, (nint)original, -1, openTarget);
            else
                ExportHive(relativeName, (nint)original, tempDirectory, openTarget);
        }
        finally
        {
            _ = WcStorageSdk.CloseHandle(original);
        }
    }

    private static unsafe void ExportHive(string relativeName, nint original, char* tempDirectory, WcStorageExportTarget openTarget)
    {
        var tempPath = stackalloc char[MaximumPath + 4];
        var created = false;
        HANDLE temp = default;

        try
        {
            CheckOfflineStatus(OpenHiveByHandle(original, out var hive), "OROpenHiveByHandle");
            try
            {
                fixed (char* prefix = "hiveexport")
                {
                    if (WcStorageSdk.GetTempFileName(new PCWSTR(tempDirectory), new PCWSTR(prefix), 0, new PWSTR(tempPath)) == 0)
                        throw RegistryError((uint)Marshal.GetLastPInvokeError(), "GetTempFileNameW");
                }

                created = true;

                temp = OpenRegistryFile(new string(tempPath), GenericRead | GenericWrite, FILE_CREATION_DISPOSITION.TRUNCATE_EXISTING, 0);
                CheckOfflineStatus(SaveHiveToHandle(hive, (nint)temp, 10, 0, DeltaHiveFormat), "ORSaveHiveToHandle");
            }
            finally
            {
                CloseHive(hive);
            }

            WcStorageExportFile.Write(relativeName, original, (nint)temp, openTarget);
        }
        finally
        {
            if ((nint)temp != 0)
                _ = WcStorageSdk.CloseHandle(temp);

            if (created && !WcStorageSdk.DeleteFile(new PCWSTR(tempPath)))
            {
                var error = Marshal.GetLastPInvokeError();
                RegistryExportEvents.Log.TemporaryHiveDeleteFailed(new string(tempPath), error);
            }
        }
    }

    [EventSource(Name = "Containers-Windows-WcStorage-RegistryExport")]
    private sealed class RegistryExportEvents : EventSource
    {
        internal static readonly RegistryExportEvents Log = new RegistryExportEvents();

        [Event(1, Level = EventLevel.Warning)]
        public void TemporaryHiveDeleteFailed(string path, int error) => WriteEvent(1, path, error);
    }
}
