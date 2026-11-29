using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.WcStorage;

/// <summary>An entry selected by the sandbox directory scan.</summary>
/// <param name="Name">The filename spelling returned by Windows.</param>
/// <param name="SourcePath">The entry in the source directory.</param>
/// <param name="TargetPath">The corresponding name in the target directory.</param>
/// <param name="SourceAttributes">The attributes returned by the source scan.</param>
/// <param name="TargetOpenHResult">The failed target open's HRESULT, or null when the scan bypassed the open for a directory.</param>
public readonly record struct WcStorageSandboxStubCandidate(
    string Name, string SourcePath, string TargetPath, FileAttributes SourceAttributes, int? TargetOpenHResult);

[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public static class WcStorageSandboxStubSelection
{
    private const string ExtendedPathPrefix = @"\\?\";

    /// <summary>Selects matching source and target names for one level of sandbox population, in Windows enumeration order.</summary>
    /// <param name="sourceDirectory">The existing directory to scan for stub candidates.</param>
    /// <param name="targetDirectory">The corresponding target directory supplied as argument five.</param>
    /// <param name="expandDirectories">Whether to expand directories.</param>
    /// <param name="sourceLayerFlags">Flags from the first prepared filesystem layer descriptor.</param>
    /// <param name="onCandidate">Receives each selected entry synchronously before the scan advances.</param>
    /// <remarks>Use stable caller-owned directories with ordinary path components on directly mapped local drives.
    /// The scan reads names and probes target entries using the caller's access. A target probe can fail for access
    /// or sharing reasons as well as for a missing entry. The visitor receives selections before entry processing.</remarks>
    public static void ScanDirectory(string sourceDirectory, string targetDirectory, bool expandDirectories, uint sourceLayerFlags, Action<WcStorageSandboxStubCandidate> onCandidate)
    {
        ArgumentNullException.ThrowIfNull(onCandidate);
        VisitDirectory(sourceDirectory, targetDirectory, expandDirectories, (sourceLayerFlags & WcStorageFileLayers.ExcludeRecycleBin) != 0, (candidate, _) => onCandidate(candidate));
    }

    internal static void VisitDirectory(
        string sourceDirectory,
        string targetDirectory,
        bool expandDirectories,
        bool excludeRecycleBin,
        Action<WcStorageSandboxStubCandidate, uint> onCandidate,
        Action? beforeTargetProbe = null)
    {
        ValidateDirectoryPath(sourceDirectory, nameof(sourceDirectory));
        ValidateDirectoryPath(targetDirectory, nameof(targetDirectory));

        WcStorageDirectoryEntries.VisitStandard(sourceDirectory, entry =>
        {
            var name = entry.Name;
            if (excludeRecycleBin && IsRecycleBin(name))
                return;
            if (!IsOrdinaryName(name))
                throw new IOException($"The source entry '{name}' is outside the ordinary Windows path domain.", unchecked((int)0x8007007b)); // ERROR_INVALID_NAME

            var target = AppendName(targetDirectory, name);
            int? targetOpenHResult = null;
            if (!expandDirectories || (entry.Attributes & FileAttributes.Directory) == 0)
            {
                beforeTargetProbe?.Invoke();
                beforeTargetProbe = null;

                var result = ProbeTarget(target);
                if (result >= 0)
                    return;

                targetOpenHResult = result;
            }

            onCandidate(new WcStorageSandboxStubCandidate(name, AppendName(sourceDirectory, name), target, entry.Attributes, targetOpenHResult), entry.ReparseTag);
        });
    }

    private static unsafe int ProbeTarget(string target)
    {
        // Prefix DOS paths of 248 UTF-16 code units or more.
        var path = target.Length < 248 ? target : WithExtendedPrefix(target);
        const FILE_SHARE_MODE share = FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE;
        const FILE_FLAGS_AND_ATTRIBUTES flags = FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT;
        HANDLE handle;
        fixed (char* name = path)
            handle = WcStorageSdk.CreateFile(new PCWSTR(name), (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES, share, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING, flags, default);
        if ((nint)handle is -1 or 0)
            return HResultFromError(Marshal.GetLastPInvokeError());

        WcStorageSdk.CloseHandle(handle);
        return 0;
    }

    private static bool IsRecycleBin(string name)
    {
        // Fold ASCII letters using the default C locale.
        const string recycleBin = "$recycle.bin";
        if (name.Length != recycleBin.Length)
            return false;

        for (var i = 0; i < name.Length; i++)
        {
            var character = name[i];
            if (character is >= 'A' and <= 'Z')
                character = (char)(character + ('a' - 'A'));
            if (character != recycleBin[i])
                return false;
        }

        return true;
    }

    internal static string WithExtendedPrefix(string path) => path.StartsWith(ExtendedPathPrefix, StringComparison.Ordinal) ? path : ExtendedPathPrefix + path;

    internal static string AppendName(string directory, string name) => directory.EndsWith('\\') ? directory + name : directory + '\\' + name;

    internal static void ValidateDirectoryPath(string directory, string argument)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory, argument);
        ReadOnlySpan<char> path = directory;
        if (path.StartsWith(ExtendedPathPrefix, StringComparison.Ordinal))
            path = path[ExtendedPathPrefix.Length..];
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            throw new ArgumentException("Use a fully qualified local drive path.", argument);

        var components = path[3..].TrimEnd('\\');
        if (!components.IsEmpty)
        {
            foreach (var range in components.Split('\\'))
            {
                if (!IsOrdinaryName(components[range]))
                    throw new ArgumentException("The directory path must contain ordinary Windows path components.", argument);
            }
        }

        WcStorageLocalDrive.GetDeviceName(path[..2]);
    }

    internal static bool IsOrdinaryName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty || name[^1] is '.' or ' ' || name.IndexOfAny("\\/:*?\"<>|") >= 0 || WcStorageLayerTransportWriter.IsDeviceName(name))
            return false;

        foreach (var character in name)
        {
            if (character < ' ')
                return false;
        }

        return true;
    }

    private static int HResultFromError(int error) => error > 0 ? unchecked((int)0x80070000) | (error & 0xffff) : error == 0 ? unchecked((int)0x80004005) : error;
}
