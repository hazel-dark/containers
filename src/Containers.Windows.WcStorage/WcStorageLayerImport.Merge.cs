using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.WcStorage;

public static partial class WcStorageLayerImport
{
    private static void ImportParentFiles(string ownedFilesRoot, ReadOnlySpan<WcStorageLayerDescriptor> fileSystemLayers, uint nestingMode)
    {
        if (nestingMode > 1)
            throw new IOException("The WCIFS nesting mode must be zero or one.", InvalidArgument);

        using var target = WcStorageImportDirectory.OpenRoot(ownedFilesRoot);
        using var package = WcStorageSandboxStubFiles.Attach(ownedFilesRoot, fileSystemLayers, nestingMode, detachTargetOnDispose: false);
        var parent = fileSystemLayers[0];
        MergeDirectory(package, parent.Path!, ownedFilesRoot, target, parent.Id);
    }

    private static void MergeDirectory(WcStorageSandboxStubFiles package, string sourceDirectory, string targetDirectory, SafeFileHandle target, Guid sourceLayerId)
    {
        // The package uses paths to enumerate and create stubs. Hold ordinary source and target
        // directories open before either operation. The caller keeps their ancestors and mapping stable.
        using var source = WcStorageImportDirectory.OpenRoot(sourceDirectory, permitVolumeRoot: true);
        WcStorageDirectoryEntries.VisitStandard(targetDirectory, entry =>
        {
            if ((entry.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                return;

            WcStorageImportDirectory.ValidateComponent(entry.Name, targetDirectory);

            // This lookup uses a Win32 search API. A literal directory component must
            // never select another entry by becoming a search expression.
            if (entry.Name.AsSpan().IndexOfAny("*?<>\"") >= 0)
                throw WcStorageOfflineRegistry.RegistryError((uint)WIN32_ERROR.ERROR_INVALID_NAME, "FindFirstFileW", entry.Name);

            var sourcePath = Path.Join(sourceDirectory, entry.Name);
            var original = FindOriginalDirectory(package, sourcePath, sourceLayerId);
            if (original is { } directory)
            {
                var targetPath = Path.Join(targetDirectory, entry.Name);
                using var child = WcStorageImportDirectory.OpenChildDirectory(target, entry.Name, targetPath);
                MergeDirectory(package, directory.Path, targetPath, child, directory.LayerId);
            }
        });

        package.PopulateDirectory(sourceDirectory, targetDirectory, sourceLayerId, expandDirectories: false, excludeRecycleBin: false);
    }

    private static unsafe (string Path, Guid LayerId)? FindOriginalDirectory(WcStorageSandboxStubFiles package, string sourcePath, Guid sourceLayerId)
    {
        var nativePath = sourcePath.StartsWith(@"\\?\", StringComparison.Ordinal) ? sourcePath : @"\\?\" + sourcePath;
        WIN32_FIND_DATAW entry;
        HANDLE search;
        fixed (char* path = nativePath)
            search = WcStorageSdk.FindFirstFileEx(new PCWSTR(path), FINDEX_INFO_LEVELS.FindExInfoStandard, &entry, FINDEX_SEARCH_OPS.FindExSearchNameMatch, null, default);
        if ((nint)search is 0 or -1)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == (int)WIN32_ERROR.ERROR_FILE_NOT_FOUND)
                return null;

            throw WcStorageOfflineRegistry.RegistryError((uint)error, "FindFirstFileW", sourcePath);
        }

        try
        {
            var attributes = (FileAttributes)entry.dwFileAttributes;

            // Resolve the backing entry before checking whether it is a directory.
            var original = (attributes & FileAttributes.ReparsePoint) != 0 && WcStorageSandboxStubFiles.IsWciStub(entry.dwReserved0) ? package.FindOriginalFileFromStubFile(sourcePath) : (sourcePath, sourceLayerId);
            return (attributes & FileAttributes.Directory) != 0 ? original : null;
        }
        finally
        {
            _ = WcStorageSdk.FindClose(search);
        }
    }
}
