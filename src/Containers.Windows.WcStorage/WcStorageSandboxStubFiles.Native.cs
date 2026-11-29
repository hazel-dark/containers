using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Containers.Windows.Wci;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.WcStorage;

public sealed partial class WcStorageSandboxStubFiles
{
    private const int ReparseHeaderSize = 8;
    private const int StubHeaderSize = 26;
    private const int MaxReparseBufferSize = 0x4000;
    private const uint TombstoneTag = 0xa000001f;
    private const uint FileReadAttributes = (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES;
    private const FILE_SHARE_MODE ReadWrite = FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE;
    private static readonly HANDLE BadHandle = new HANDLE(-1);
    private HANDLE port;

    private static unsafe Guid CreateLayerId()
    {
        Guid id;

        var result = (int)WcStorageSdk.UuidCreate(&id);
        if (result != 0)
            ThrowIfFailed(FromWin32(result), "Create the WCIFS sandbox layer ID");

        return id;
    }

    private static unsafe HANDLE Connect()
    {
        HANDLE connection = default;
        fixed (char* name = @"\WcifsPort")
            ThrowIfFailed(WcStorageSdk.FilterConnectCommunicationPort(new PCWSTR(name), 0, null, 0, null, &connection).Value, "Connect to WCIFS");
        if (connection == default || connection == BadHandle)
            throw new IOException("WCIFS returned an invalid communication handle.", InvalidData);

        return connection;
    }

    void IDisposable.Dispose()
    {
        if (port == default)
            return;

        WcStorageSdk.CloseHandle(port);
        port = default;
        if (ownsAttachment)
            Detach(detachPath, nestingMode);
    }

    private unsafe void MarkPopulated(string path)
    {
        var suppliedPath = path;
        var hasTrailingSeparator = path.EndsWith('\\');
        path = NormalizePath(path);

        // A trailing separator identifies the sandbox root when the relative name is empty.
        if (!hasTrailingSeparator && path == target.Path)
            throw new IOException("The WCIFS target root requires a trailing separator.", UnexpectedFailure);

        _ = RelativePath(target.Path, path, allowRoot: hasTrailingSeparator);

        var targetPayloadSize = GetFinalTargetPayloadSize(detachPath, suppliedPath);
        RequireDirectoryPath(ParentDirectory(path), ValidateStubReference);
        Span<byte> data = stackalloc byte[MaxReparseBufferSize];
        int payloadSize;
        using (var reader = OpenPath(path, FileReadAttributes, ReadWrite))
        {
            var handle = new HANDLE(reader.DangerousGetHandle());
            RequireDirectory(handle, path);
            payloadSize = ReadStubPayload(handle, path, data, targetPayloadSize).Length;
        }

        var payload = data.Slice(ReparseHeaderSize, payloadSize);

        // WcCreateSandboxStubFiles changes the existing marker's flag in place. Its counted
        // layer ID and name are opaque here because the finalizer never opens their backing path.
        SafeFileHandle writer;
        try
        {
            writer = OpenPath(path, (uint)FILE_ACCESS_RIGHTS.FILE_WRITE_ATTRIBUTES, FILE_SHARE_MODE.FILE_SHARE_READ);
        }
        catch (IOException error) when (error.HResult == WciLayerEntryRecovery.AccessDenied)
        {
            var recovery = WciReparsePointWriter.RecoverSandboxDirectoryPopulated(path, payload, targetPayloadSize, nestingMode);
            ThrowIfFailed(recovery, $"Mark WCIFS directory '{path}' populated");
            return;
        }

        int result;
        using (writer)
            result = WciReparsePointWriter.MarkExistingSandboxDirectoryPopulated(new HANDLE(writer.DangerousGetHandle()), payload, targetPayloadSize, nestingMode);
        ThrowIfFailed(result, $"Mark WCIFS directory '{path}' populated");
    }

    private static int GetFinalTargetPayloadSize(string root, string path)
    {
        var rootLength = root.EndsWith('\\') ? root.Length - 1 : root.Length;
        var relativeOffset = rootLength + 1;
        if (relativeOffset > path.Length)
            throw new IOException("The WCIFS target path is shorter than the package prefix.", UnexpectedFailure);
        if (root.StartsWith(ExtendedPathPrefix, StringComparison.Ordinal))
            relativeOffset -= ExtendedPathPrefix.Length;
        if (path.StartsWith(ExtendedPathPrefix, StringComparison.Ordinal))
            relativeOffset += ExtendedPathPrefix.Length;
        if (relativeOffset > path.Length)
            throw new IOException("The WCIFS target path is shorter than the package prefix.", UnexpectedFailure);

        var nameLength = path.Length - relativeOffset;
        if (nameLength > (ushort.MaxValue - StubHeaderSize) / sizeof(char))
            throw new IOException("The WCIFS target name is too long.", InvalidArgument);

        return StubHeaderSize + nameLength * sizeof(char);
    }

    internal static WcStorageSandboxStub ReadStub(string path)
    {
        using var file = OpenPath(path, (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES, ReadWrite);
        return ReadStub(new HANDLE(file.DangerousGetHandle()), path);
    }

    private static WcStorageSandboxStub ReadStub(HANDLE file, string path)
    {
        Span<byte> data = stackalloc byte[MaxReparseBufferSize];
        ReadOnlySpan<byte> payload = ReadStubPayload(file, path, data, MaxReparseBufferSize - ReparseHeaderSize);
        return DecodeStub(BinaryPrimitives.ReadUInt32LittleEndian(data), payload);
    }

    private static unsafe Span<byte> ReadStubPayload(HANDLE file, string path, Span<byte> data, int maxPayloadSize)
    {
        uint returned;
        fixed (byte* raw = data)
        {
            if (!WcStorageSdk.DeviceIoControl(file, WcStorageSdk.FSCTL_GET_REPARSE_POINT, null, 0, raw, (uint)data.Length, &returned, null))
                throw LastError($"Read WCIFS stub '{path}'");
        }

        if (returned > data.Length)
            throw CorruptStub(path);

        var length = ValidateStubRecord(data[..(int)returned], path, maxPayloadSize);
        return data.Slice(ReparseHeaderSize, length);
    }

    private static int ValidateStubRecord(ReadOnlySpan<byte> data, string path, int maxPayloadSize)
    {
        if (data.Length < ReparseHeaderSize)
            throw CorruptStub(path);

        var tag = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (tag == TombstoneTag)
            throw new IOException($"'{path}' is a WCIFS tombstone.", unchecked((int)0x800703fa));
        if (!IsWciStub(tag))
            throw new IOException($"'{path}' is not a WCIFS stub.", unchecked((int)0x800700a1));

        int length = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
        if (length < StubHeaderSize || length > data.Length - ReparseHeaderSize)
            throw CorruptStub(path);

        var stub = data.Slice(ReparseHeaderSize, length);
        var version = BinaryPrimitives.ReadUInt32LittleEndian(stub);
        int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(stub[24..]);
        if (version > 1 || (nameLength & 1) != 0 || nameLength > length - StubHeaderSize)
            throw CorruptStub(path);
        if (length > maxPayloadSize)
            throw new IOException($"WCIFS stub data is too large for '{path}'.", InvalidArgument);

        return length;
    }

    private static WcStorageSandboxStub DecodeStub(uint tag, ReadOnlySpan<byte> payload)
    {
        int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(payload[24..]);
        return new WcStorageSandboxStub(tag, BinaryPrimitives.ReadUInt32LittleEndian(payload), BinaryPrimitives.ReadUInt32LittleEndian(payload[4..]),
            new Guid(payload.Slice(8, 16)), new string(MemoryMarshal.Cast<byte, char>(payload.Slice(StubHeaderSize, nameLength))));
    }

    private static IOException CorruptStub(string path) => new IOException($"'{path}' has malformed WCIFS stub data.", FileCorrupt);

    private static unsafe SafeFileHandle OpenPath(string path, uint access, FILE_SHARE_MODE share, bool allowMissing = false)
    {
        var extended = WcStorageSandboxStubSelection.WithExtendedPrefix(path);
        HANDLE file;
        fixed (char* name = extended)
            file = WcStorageSdk.CreateFile(new PCWSTR(name), access, share, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS,
                default);
        if (file == BadHandle || file == default)
        {
            var error = Marshal.GetLastPInvokeError();
            if (!allowMissing || error is not (2 or 3))
                throw new IOException($"Could not open '{path}'.", FromWin32(error));

            file = BadHandle;
        }

        try
        {
            return new SafeFileHandle((nint)file, ownsHandle: true);
        }
        catch
        {
            if (file != BadHandle)
                WcStorageSdk.CloseHandle(file);

            throw;
        }
    }

    private static uint RequireDirectoryPath(string path, Action<HANDLE, string>? validateReparse = null, bool allowUnresolvedLeaf = false)
    {
        // Check one component at a time so an unrecognized junction can never become an ancestor.
        var length = 3;
        while (true)
        {
            var current = path[..length];
            using var file = OpenPath(current, (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES, ReadWrite);
            var handle = new HANDLE(file.DangerousGetHandle());

            var tag = RequireDirectory(handle, current);
            var isLeaf = length == path.Length;
            CheckReparse(tag, handle, current, validateReparse, requireKnownBacking: !isLeaf || !allowUnresolvedLeaf);
            if (isLeaf)
                return tag;

            var next = path.IndexOf('\\', Math.Max(length + 1, 4));
            length = next < 0 ? path.Length : next;
        }
    }

    private static uint RequireDirectory(HANDLE file, string path)
    {
        var (attributes, tag) = ReadAttributes(file, path);
        if ((attributes & FileAttributes.Directory) == 0)
            throw new IOException($"'{path}' is not a directory.", unchecked((int)0x8007010b));

        return tag;
    }

    private static void RequireSourceEntry(string path, Action<HANDLE, string>? validateReparse = null)
    {
        RequireDirectoryPath(ParentDirectory(path), validateReparse);

        using var file = OpenPath(path, (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES, ReadWrite);
        var handle = new HANDLE(file.DangerousGetHandle());

        var (_, tag) = ReadAttributes(handle, path);
        CheckReparse(tag, handle, path, validateReparse);
    }

    private static void RequireSourceTag(SafeFileHandle file, string path, uint expectedTag)
    {
        var (_, tag) = ReadAttributes(new HANDLE(file.DangerousGetHandle()), path);
        if (tag != expectedTag)
            throw new IOException($"The source entry '{path}' changed before WCIFS copy.", CantAccessFile);
    }

    private void RequireDestinationIfPresent(string path)
    {
        using var file = OpenPath(path, (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES, ReadWrite, allowMissing: true);
        if (file.IsInvalid)
            return;

        var handle = new HANDLE(file.DangerousGetHandle());

        var (attributes, tag) = ReadAttributes(handle, path);
        if ((attributes & FileAttributes.Directory) == 0)
            throw new IOException($"The target entry '{path}' already exists.", unchecked((int)0x80070050));

        CheckReparse(tag, handle, path, ValidateStubReference);
    }

    private static unsafe (FileAttributes Attributes, uint Tag) ReadAttributes(HANDLE file, string path)
    {
        FILE_ATTRIBUTE_TAG_INFO info;
        if (!WcStorageSdk.GetFileInformationByHandleEx(file, FILE_INFO_BY_HANDLE_CLASS.FileAttributeTagInfo, &info, (uint)sizeof(FILE_ATTRIBUTE_TAG_INFO)))
            throw LastError($"Read the attributes of '{path}'");

        var attributes = (FileAttributes)info.FileAttributes;
        if ((attributes & FileAttributes.ReparsePoint) != 0 && info.ReparseTag == 0)
            throw CorruptStub(path);

        return (attributes, info.ReparseTag);
    }

    private static void CheckReparse(uint tag, HANDLE file, string path, Action<HANDLE, string>? validateReparse, bool requireKnownBacking = true)
    {
        if (tag == 0)
            return;
        if (!IsWciStub(tag) || (requireKnownBacking && validateReparse is null))
            throw new IOException($"'{path}' is outside the supported WCIFS path domain.", CantAccessFile);
        if (requireKnownBacking)
            validateReparse!(file, path);
    }

    private void ValidateStubReference(HANDLE file, string path)
    {
        var stub = ReadStub(file, path);
        ValidateReference(GetLayer(stub.LayerId), stub.RelativeName);
    }

    private static int FromWin32(int error) => error switch
    {
        0 => UnexpectedFailure,
        < 0 => error,
        _ => unchecked((int)0x80070000) | (error & 0xffff),
    };

    private static IOException LastError(string operation) => new IOException(operation + " failed.", FromWin32(Marshal.GetLastPInvokeError()));

    private static void ThrowIfFailed(int result, string operation)
    {
        if (result < 0)
            throw new IOException(operation + " failed.", result);
    }
}

public static partial class WcStorageFilter
{
    // Use the same attribute-read handle to attach the instance and query the root identity.
    internal static unsafe byte[] AcquireSandboxRootToken(string path, uint nestingMode, bool isLayer, out bool created)
    {
        created = false;

        var instance = nestingMode == 0 ? "wcifs Instance" : "wcifs Outer Instance";
        fixed (char* name = path, instanceName = instance)
        {
            var file = WcStorageSdk.CreateFile(new PCWSTR(name), (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES,
                FILE_SHARE_MODE.FILE_SHARE_READ, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT,
                default);
            if (file == InvalidHandle || file == default)
            {
                var error = Marshal.GetLastPInvokeError();
                throw new IOException($"Could not open WCIFS token root '{path}'.", error == 0 ? unchecked((int)0x80004005) : FromWin32(error));
            }

            try
            {
                var result = AttachInstanceFromFile(file, new PCWSTR(instanceName), OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100), out created);
                if (result < 0)
                    throw new IOException($"Could not attach the WCIFS instance for '{path}'.", result);

                result = WciFilter.ReadSetupToken(file, isLayer, out var token);
                if (result < 0 || token is null)
                    throw new IOException($"Could not get the WCIFS root token for '{path}'.", result < 0 ? result : InvalidData);

                return token;
            }
            finally
            {
                WcStorageSdk.CloseHandle(file);
            }
        }
    }
}
