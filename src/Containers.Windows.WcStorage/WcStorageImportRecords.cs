using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Containers.Windows.WcStorage;

/// <summary>Restores backup records on a newly created ordinary file or directory in a caller-owned layer tree.</summary>
/// <remarks>The caller keeps exclusive control of the tree and supplies a synchronous handle with the
/// access required to restore file security. The backup context is released before the caller closes the file.</remarks>
[SupportedOSPlatform(WciPlatform.SupportedVersion)]
internal sealed unsafe class WcStorageImportRecords : IDisposable
{
    // The fixed serialized WIN32_STREAM_ID prefix ends before cStreamName[0].
    private const int HeaderSize = 20;
    private const string DataStreamSuffix = ":$DATA";
    private const int MaxStreamNameBytes = 65536; // MS-BKUP WIN32_STREAM_ID.
    private const int NativeBatchSize = 64 * 1024;
    private const int Unsupported = unchecked((int)0x80004001);
    private const int Unexpected = unchecked((int)0x8000ffff);

    // winbase.h BACKUP_* and STREAM_* constants.
    private const uint Data = 1;
    private const uint ExtendedAttributes = 2;
    private const uint Security = 3;
    private const uint AlternateData = 4;
    private const uint PropertyData = 6;
    private const uint ObjectId = 7;
    private const uint SparseBlock = 9;
    private const uint TxfsData = 10;
    private const uint ContainsGhostedFileExtents = 0x10;

    private readonly SafeFileHandle file;
    // Only layer import restores ACLs.
    private readonly bool processSecurity;
    private byte[] prefix = new byte[HeaderSize];
    private void* context;
    private byte[]? nativeBuffer;
    private int nativeBuffered;
    private int prefixSize = HeaderSize;
    private int prefixRead;
    private uint recordType;
    private long recordSize;
    private long remaining;
    private bool disposed;

    internal WcStorageImportRecords(SafeFileHandle newEntry, bool processSecurity = true)
    {
        ArgumentNullException.ThrowIfNull(newEntry);
        if (newEntry.IsInvalid)
            throw new ArgumentException("A valid handle to a newly created layer entry is required.", nameof(newEntry));

        this.processSecurity = processSecurity;
        file = newEntry;

        var acquired = false;
        file.DangerousAddRef(ref acquired);
    }

    internal void Write(ReadOnlySpan<byte> bytes)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try
        {
            while (!bytes.IsEmpty)
            {
                if (remaining == 0)
                {
                    ReadPrefix(ref bytes);
                    continue;
                }

                var count = (int)Math.Min(remaining, bytes.Length);
                Append(bytes[..count]);
                bytes = bytes[count..];
                remaining -= count;
            }

            // An incomplete record prefix stays buffered until it can be checked.
            Flush();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // The standalone writer checks the framing of caller-supplied hive streams.
    internal void CompleteData()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (prefixRead != 0 || remaining != 0)
            throw InvalidRecord("The backup stream ends in a partial record.");

        Flush();
    }

    private void ReadPrefix(ref ReadOnlySpan<byte> bytes)
    {
        var count = Math.Min(bytes.Length, prefixSize - prefixRead);
        bytes[..count].CopyTo(prefix.AsSpan(prefixRead));
        bytes = bytes[count..];
        prefixRead += count;
        if (prefixRead != prefixSize)
            return;

        try
        {
            if (prefixSize == HeaderSize)
            {
                ReadHeader();
                if (prefixSize != HeaderSize)
                    return;
            }

            if (recordType == AlternateData)
                ValidateStreamName(prefix.AsSpan(HeaderSize, prefixSize - HeaderSize));
        }
        catch (IOException)
        {
            // A later unapproved header must not discard the preceding records from this read.
            // Any Windows failure on those earlier bytes takes precedence.
            Flush();
            throw;
        }

        Append(prefix.AsSpan(0, prefixSize));
        remaining = recordSize;
        prefixSize = HeaderSize;
        prefixRead = 0;
    }

    private void ReadHeader()
    {
        recordType = BinaryPrimitives.ReadUInt32LittleEndian(prefix);

        // LINK and REPARSE_DATA streams can change path resolution.
        if (recordType is not (Data or ExtendedAttributes or Security or AlternateData or PropertyData or ObjectId or SparseBlock or TxfsData))
            throw new IOException($"Backup record type {recordType} is unsupported for an ordinary layer entry.", Unsupported);

        var attributes = BinaryPrimitives.ReadUInt32LittleEndian(prefix.AsSpan(4));
        if ((attributes & ContainsGhostedFileExtents) != 0)
            throw new IOException("A backup stream backed by ghosted file extents is unsupported.", Unsupported);

        recordSize = BinaryPrimitives.ReadInt64LittleEndian(prefix.AsSpan(8));

        var nameBytes = BinaryPrimitives.ReadUInt32LittleEndian(prefix.AsSpan(16));
        if (recordSize < 0 || (recordType != AlternateData && nameBytes != 0))
            throw InvalidRecord("The backup record size or name field is invalid.");

        if (recordType == AlternateData)
        {
            if (nameBytes < 2 * sizeof(char) || nameBytes > MaxStreamNameBytes || (nameBytes & 1) != 0)
                throw InvalidRecord("The alternate data stream name length is invalid.");

            prefixSize += (int)nameBytes;
            if (prefixSize > prefix.Length)
                Array.Resize(ref prefix, prefixSize);
        }
    }

    private static void ValidateStreamName(ReadOnlySpan<byte> name)
    {
        // Windows x64 represents the stream name as a nonterminated UTF-16LE sequence.
        var text = MemoryMarshal.Cast<byte, char>(name);
        var hasDataSuffix = text.Length > DataStreamSuffix.Length && text.EndsWith(DataStreamSuffix, StringComparison.OrdinalIgnoreCase);
        var streamName = hasDataSuffix ? text[1..^DataStreamSuffix.Length] : text[1..];
        if (text[0] != ':' || streamName.IndexOfAny('\0', '\\', '/') >= 0 || streamName.Contains(':'))
            throw InvalidRecord("An alternate data record must name one NTFS $DATA stream on the current entry.");
    }

    private void Append(ReadOnlySpan<byte> bytes)
    {
        nativeBuffer ??= ArrayPool<byte>.Shared.Rent(NativeBatchSize);
        while (!bytes.IsEmpty)
        {
            var count = Math.Min(bytes.Length, NativeBatchSize - nativeBuffered);
            bytes[..count].CopyTo(nativeBuffer.AsSpan(nativeBuffered));
            bytes = bytes[count..];
            nativeBuffered += count;
            if (nativeBuffered == NativeBatchSize)
                Flush();
        }
    }

    private void Flush()
    {
        if (nativeBuffered == 0)
            return;

        uint written = 0;
        fixed (byte* bytes = nativeBuffer)
        fixed (void** backupContext = &context)
        {
            if (!WcStorageSdk.BackupWrite(new HANDLE(file.DangerousGetHandle()), bytes, (uint)nativeBuffered, &written, false, processSecurity, backupContext))
            {
                var error = Marshal.GetLastPInvokeError();
                var hresult = error > 0 ? unchecked((int)(0x80070000u | ((uint)error & 0xffff))) : error;

                // A failed BOOL needs a failure even if the native call omitted its error code.
                throw new IOException("BackupWrite failed while restoring the layer entry.", hresult == 0 ? Unexpected : hresult);
            }
        }

        if (written < (uint)nativeBuffered)
            throw new IOException("BackupWrite accepted only part of the layer entry's backup stream.", Unexpected);

        nativeBuffered = 0;
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;

        try
        {
            // Aborting the backup context releases its stream handles.
            if (context != null)
            {
                fixed (void** backupContext = &context)
                    _ = WcStorageSdk.BackupWrite(new HANDLE(file.DangerousGetHandle()), null, 0, null, true, true, backupContext);
            }
        }
        finally
        {
            context = null;
            file.DangerousRelease();
            if (nativeBuffer is not null)
            {
                ArrayPool<byte>.Shared.Return(nativeBuffer, clearArray: true);
                nativeBuffer = null;
            }
        }
    }

    private static IOException InvalidRecord(string message) => new IOException(message, Unexpected);
}
