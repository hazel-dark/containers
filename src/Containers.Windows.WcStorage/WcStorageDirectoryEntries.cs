using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.WcStorage;

internal readonly record struct NativeDirectoryEntry(string Name, FileAttributes Attributes, uint ReparseTag);

[SupportedOSPlatform(WciPlatform.SupportedVersion)]
internal sealed class WcStorageDirectoryEntries : IDisposable
{
    private HANDLE search = new HANDLE(-1);
    private WIN32_FIND_DATAW current;

    internal unsafe WcStorageDirectoryEntries(string directory)
    {
        var pattern = directory.Length == 0 || directory[^1] == '\\' ? directory + "*" : directory + @"\*";
        WIN32_FIND_DATAW found = default;
        fixed (char* path = pattern)
            search = WcStorageSdk.FindFirstFileEx(new PCWSTR(path), FINDEX_INFO_LEVELS.FindExInfoBasic, &found, FINDEX_SEARCH_OPS.FindExSearchNameMatch, null, (FIND_FIRST_EX_FLAGS)2); // FIND_FIRST_EX_LARGE_FETCH
        if ((nint)search is 0 or -1)
        {
            return;
        }

        current = found;
        try
        {
            while ((nint)search != -1 && current.cFileName.ToString() is "." or "..")
                Advance();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // Visit the current directory entry before advancing the search handle.
    internal static unsafe void VisitStandard(string directory, Action<NativeDirectoryEntry> visit)
    {
        const string extendedPrefix = @"\\?\";

        var extended = directory.StartsWith(extendedPrefix, StringComparison.Ordinal) ? directory : extendedPrefix + directory;
        var pattern = extended + @"\*";
        WIN32_FIND_DATAW data;
        HANDLE cursor;
        fixed (char* path = pattern)
            cursor = WcStorageSdk.FindFirstFileEx(new PCWSTR(path), FINDEX_INFO_LEVELS.FindExInfoStandard, &data, FINDEX_SEARCH_OPS.FindExSearchNameMatch, null, default);
        if ((nint)cursor is 0 or -1)
            throw DirectoryError(Marshal.GetLastPInvokeError(), directory);

        try
        {
            do
            {
                var name = data.cFileName.ToString();
                if (name is not ("." or ".."))
                    visit(new NativeDirectoryEntry(name, (FileAttributes)data.dwFileAttributes, data.dwReserved0));
            } while (WcStorageSdk.FindNextFile(cursor, &data));

            var error = Marshal.GetLastPInvokeError();
            if (error != (int)WIN32_ERROR.ERROR_NO_MORE_FILES)
                throw DirectoryError(error, directory);
        }
        finally
        {
            WcStorageSdk.FindClose(cursor);
        }
    }

    internal bool TryTake(out NativeDirectoryEntry entry)
    {
        if ((nint)search is 0 or -1)
        {
            entry = default;
            return false;
        }

        entry = new NativeDirectoryEntry(current.cFileName.ToString(), (FileAttributes)current.dwFileAttributes, current.dwReserved0);
        Advance();
        return true;
    }

    private unsafe void Advance()
    {
        WIN32_FIND_DATAW found;
        if (WcStorageSdk.FindNextFile(search, &found))
        {
            current = found;
            return;
        }

        var error = Marshal.GetLastPInvokeError();
        if (error != (int)WIN32_ERROR.ERROR_NO_MORE_FILES)
            throw DirectoryError(error);

        Dispose();
    }

    private static IOException DirectoryError(int error, string? directory = null) => new IOException(directory is null ? "Could not enumerate layer directory entries." : $"Could not enumerate '{directory}'.", error > 0 ? unchecked((int)0x80070000) | (error & 0xffff) : error == 0 ? unchecked((int)0x80004005) : error);

    public void Dispose()
    {
        if ((nint)search is not (0 or -1))
            WcStorageSdk.FindClose(search);

        search = new HANDLE(-1);
    }
}
