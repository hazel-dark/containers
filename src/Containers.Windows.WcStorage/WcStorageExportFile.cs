using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.WcStorage;

/// <summary>Native file times are signed counts of 100-nanosecond intervals since 1601 UTC.</summary>
public readonly record struct WcStorageExportFileInfo(long CreationTime, long LastAccessTime, long LastWriteTime,
    long ChangeTime, FileAttributes Attributes, long AllocationSize, long EndOfFile, uint NumberOfLinks,
    bool DeletePending, bool IsDirectory);

/// <summary>Returns an owned writable handle for one entry's Windows backup stream.</summary>
public delegate SafeFileHandle WcStorageExportTarget(string relativeName, WcStorageExportFileInfo info);

[SupportedOSPlatform(WciPlatform.SupportedVersion)]
internal static unsafe class WcStorageExportFile
{
    private enum StreamSelection { All, WithoutReparse, Metadata, Data }

    internal static void Write(string relativeName, nint source, nint alternateData, WcStorageExportTarget openTarget, bool omitReparse = false)
    {
        var replaceData = alternateData != 0 && alternateData != -1;
        var original = new HANDLE(source);

        var data = replaceData ? new HANDLE(alternateData) : original;

        // FILE_BASIC_INFO and FILE_STANDARD_INFO are 40 and 24 bytes respectively on x64.
        var basic = stackalloc byte[40];
        var standard = stackalloc byte[24];
        if (!WcStorageSdk.GetFileInformationByHandleEx(original, FILE_INFO_BY_HANDLE_CLASS.FileBasicInfo, basic, 40) || !WcStorageSdk.GetFileInformationByHandleEx(data, FILE_INFO_BY_HANDLE_CLASS.FileStandardInfo, standard, 24))
            throw LastError("GetFileInformationByHandleEx");

        var info = new WcStorageExportFileInfo(*(long*)basic, *(long*)(basic + 8), *(long*)(basic + 16),
            *(long*)(basic + 24), (FileAttributes)(*(uint*)(basic + 32)), *(long*)standard,
            *(long*)(standard + 8), *(uint*)(standard + 16), standard[20] != 0, standard[21] != 0);

        using var destination = openTarget(relativeName, info);
        var acquired = false;

        try
        {
            destination.DangerousAddRef(ref acquired);

            var output = new HANDLE(destination.DangerousGetHandle());

            var buffer = new byte[64 * 1024];
            fixed (byte* scratch = buffer)
            {
                var selection = replaceData ? StreamSelection.Metadata : omitReparse ? StreamSelection.WithoutReparse : StreamSelection.All;
                CopyBackupStreams(original, output, selection, scratch, buffer.Length);
                if (replaceData)
                    CopyBackupStreams(data, output, StreamSelection.Data, scratch, buffer.Length);
            }
        }
        catch (IOException error) when (error.HResult is unchecked((int)0x800700e8) or unchecked((int)0x8007006d))
        {
            // A reader may close its export pipe early.
            return;
        }
        finally
        {
            if (acquired)
                destination.DangerousRelease();
        }
    }

    private static void CopyBackupStreams(HANDLE input, HANDLE output, StreamSelection selection, byte* scratch, int size)
    {
        // WIN32_STREAM_ID's serialized prefix ends before cStreamName[0].
        const int headerLength = 20;

        var header = stackalloc byte[headerLength];
        void* context = null;

        try
        {
            while (true)
            {
                uint read;
                if (!WcStorageSdk.BackupRead(input, header, headerLength, &read, false, true, &context))
                    throw LastError("BackupRead");
                if (read == 0)
                    return;
                if (read != headerLength)
                    throw InvalidStream();

                var record = new ReadOnlySpan<byte>(header, headerLength);

                var copy = BinaryPrimitives.ReadUInt32LittleEndian(record) switch
                {
                    1 or 9 => selection != StreamSelection.Metadata,  // BACKUP_DATA, BACKUP_SPARSE_BLOCK
                    >= 2 and <= 6 => selection != StreamSelection.Data,
                    7 or 10 => false,  // BACKUP_OBJECT_ID, BACKUP_TXFS_DATA
                    8 => selection == StreamSelection.All,  // BACKUP_REPARSE_DATA
                    _ => throw InvalidStream()
                };
                if (copy)
                    WriteBytes(output, header, headerLength);

                var remaining = unchecked(BinaryPrimitives.ReadUInt64LittleEndian(record[8..]) + BinaryPrimitives.ReadUInt32LittleEndian(record[16..]));
                while (remaining > 0)
                {
                    var count = (uint)Math.Min((ulong)size, remaining);
                    if (!WcStorageSdk.BackupRead(input, scratch, count, &read, false, true, &context))
                        throw LastError("BackupRead");
                    if (read == 0 || read > count)
                        throw InvalidStream();
                    if (copy)
                        WriteBytes(output, scratch, read);

                    remaining -= read;
                }
            }
        }
        finally
        {
            if (context != null)
                _ = WcStorageSdk.BackupRead(input, null, 0, null, true, true, &context);
        }
    }

    private static void WriteBytes(HANDLE output, byte* bytes, uint count)
    {
        uint written;
        if (!WcStorageSdk.WriteFile(output, bytes, count, &written, null))
            throw LastError("WriteFile");
    }

    private static IOException InvalidStream() => new IOException("Unexpected Windows backup stream.", unchecked((int)0x8000ffff));

    private static IOException LastError(string operation)
    {
        var hr = Marshal.GetHRForLastWin32Error();
        return new IOException($"{operation} failed while exporting the layer entry.", hr != 0 ? hr : unchecked((int)0x80004005));
    }
}
