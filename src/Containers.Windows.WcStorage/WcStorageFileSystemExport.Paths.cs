using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Containers.Windows.WcStorage;

public static partial class WcStorageFileSystemExport
{
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    // Full-path calls operate in stable caller-owned trees. Check each ancestor
    // before issuing the next lookup. Only the relative filesystem traversal can
    // enter a physical WCI directory, through its already-open directory handle.
    internal static void RejectRedirectedPath(string path, bool includeLeaf = true)
    {
        ValidatePath(path);
        const string extendedPrefix = @"\\?\";

        var drive = path.StartsWith(extendedPrefix, StringComparison.Ordinal) ? extendedPrefix.Length : 0;
        if (path.Length < drive + 3 || !char.IsAsciiLetter(path[drive]) || path[drive + 1] != ':' || path[drive + 2] != '\\' || path.Contains('/'))
            throw new ArgumentException("A local drive path is required for layer export.", nameof(path));

        var rootLength = drive + 3;
        var end = path.Length;
        while (end > rootLength && path[end - 1] == '\\')
            end--;

        var components = path.AsSpan(rootLength, end - rootLength);
        foreach (var range in components.Split('\\'))
        {
            var component = components[range];
            if (!component.IsEmpty && !IsOrdinaryComponent(component))
                throw new ArgumentException("The export path contains an invalid Windows path component.", nameof(path));
        }

        try
        {
            _ = WcStorageLocalDrive.GetDeviceName(path.AsSpan(drive, 2));
        }
        catch (IOException error) when (error.HResult == unchecked((int)0x80070002))
        {
            // Let the original operation report an unmapped drive.
            return;
        }

        // Win32 collapses repeated separators. Check each component even when the joined path contains a doubled
        // separator.
        var prefix = ToSearchPath(path[..rootLength]);
        if ((!components.IsEmpty || includeLeaf) && !CheckForReparsePoint(prefix))
            return;

        foreach (var range in components.Split('\\'))
        {
            var component = components[range];
            if (component.IsEmpty)
                continue;
            if (!includeLeaf && range.End.Value == components.Length)
                return;

            prefix = Join(prefix, component.ToString());
            if (!CheckForReparsePoint(prefix))
                return;
        }
    }

    private static unsafe bool CheckForReparsePoint(string path)
    {
        uint attributes;
        fixed (char* name = path)
            attributes = (uint)WcStorageSdk.GetFileAttributes(new PCWSTR(name));
        if (attributes == uint.MaxValue)
        {
            var error = Marshal.GetLastPInvokeError();

            // The original open or enumeration reports the missing path with its own error.
            if (error is (int)WIN32_ERROR.ERROR_FILE_NOT_FOUND or (int)WIN32_ERROR.ERROR_PATH_NOT_FOUND)
                return false;

            throw FileError("Could not inspect the layer path", error);
        }

        if ((attributes & (uint)FileAttributes.ReparsePoint) != 0)
            throw FileError("The layer path traverses a reparse point", (int)WIN32_ERROR.ERROR_CANT_ACCESS_FILE);

        return true;
    }

    private static bool IsOrdinaryComponent(ReadOnlySpan<char> component) =>
        !component.IsEmpty && component[^1] is not ('.' or ' ') && component.IndexOfAny(InvalidFileNameChars) < 0 && !WcStorageLayerTransportWriter.IsDeviceName(component);
}
