using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Wdk.Foundation;
using Windows.Wdk.Storage.FileSystem;
using Windows.Wdk.System.Threading;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.Storage.InstallableFileSystems;
using Windows.Win32.System.IO;
using Nt = Windows.Wdk.WcStorageSdk;

namespace Containers.Windows.WcStorage;

/// <summary>Selects the named WCIFS instance to attach to a volume.</summary>
public enum WcStorageFilterInstance : uint
{
    /// <summary>The inner instance.</summary>
    Inner = 0,

    /// <summary>The outer instance.</summary>
    Outer = 1,
}

public static partial class WcStorageFilter
{
    private const int FilterNotFound = unchecked((int)0x801F0013);
    private const int FilterNotReady = unchecked((int)0x801F0008);
    private const int InstanceNameCollision = unchecked((int)0x801F0012);
    private const int InvalidData = unchecked((int)0x8007000D);
    private static readonly HANDLE InvalidHandle = new HANDLE(-1);
    private static readonly HANDLE CurrentThread = new HANDLE(-2);

    /// <summary>Ensures the selected WCIFS instance is attached to the volume containing an existing path.</summary>
    /// <param name="path">An existing file or directory path, ending at the first NUL. The final component is opened with reparse traversal disabled.</param>
    /// <param name="instance">The inner or outer WCIFS instance.</param>
    /// <param name="created">True if this call attached a new volume instance.</param>
    /// <returns>A signed HRESULT.</returns>
    public static unsafe int AttachInstance(string? path, WcStorageFilterInstance instance, out bool created)
    {
        created = false;

        var instanceName = instance switch
        {
            WcStorageFilterInstance.Inner => "wcifs Instance",
            WcStorageFilterInstance.Outer => "wcifs Outer Instance",
            _ => null,
        };
        if (instanceName is null)
            return unchecked((int)0x80070057);

        fixed (char* name = path, selectedInstance = instanceName)
        {
            var file = WcStorageSdk.CreateFile(new PCWSTR(name), (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES,
                FILE_SHARE_MODE.FILE_SHARE_READ, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT,
                default);
            if (file == InvalidHandle)
                return FromWin32(Marshal.GetLastPInvokeError());

            try
            {
                var useFilterHResult = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100);
                return AttachInstanceFromFile(file, new PCWSTR(selectedInstance), useFilterHResult, out created);
            }
            catch (OutOfMemoryException)
            {
                return unchecked((int)0x8007000E);
            }
            finally
            {
                WcStorageSdk.CloseHandle(file);
            }
        }
    }

    internal static unsafe int AttachInstanceFromFile(HANDLE file, PCWSTR instance, bool useFilterHResult, out bool created)
    {
        created = false;
        const int initialVolumeBytes = 0x800;
        const int initialObjectBytes = 0x810;
        const OBJECT_INFORMATION_CLASS nameInformation = (OBJECT_INFORMATION_CLASS)1;
        uint volumeBytes = initialVolumeBytes;
        byte* volume = null;
        byte* objectName = null;

        try
        {
            volume = (byte*)NativeMemory.Alloc(volumeBytes);
            objectName = (byte*)NativeMemory.Alloc(initialObjectBytes);
            uint returned = 0;

            var status = Nt.NtQueryObject(file, nameInformation, objectName, initialObjectBytes, &returned).Value;
            if (returned == 0)
                return FromNtStatus(status, useFilterHResult);

            if (returned > initialObjectBytes)
            {
                var required = returned;
                volumeBytes = required - (uint)sizeof(UNICODE_STRING) + sizeof(char);
                NativeMemory.Free(volume);
                volume = null;
                volume = (byte*)NativeMemory.Alloc(volumeBytes);
                NativeMemory.Free(objectName);
                objectName = null;
                objectName = (byte*)NativeMemory.Alloc(required);

                returned = 0;
                status = Nt.NtQueryObject(file, nameInformation, objectName, required, &returned).Value;
                if (status != 0 || returned == 0)
                    return FromNtStatus(status, useFilterHResult);
                if (returned > required)
                    return InvalidData;
            }
            else if (status < 0)
            {
                return FromNtStatus(status, useFilterHResult);
            }

            // ObjectNameInformation returns a counted string backed by the same allocation.
            if (returned < sizeof(UNICODE_STRING))
                return InvalidData;

            var name = (UNICODE_STRING*)objectName;
            var offset = (nuint)((byte*)name->Buffer.Value - objectName);
            if (name->Length == 0 || (name->Length & 1) != 0 || offset < (nuint)sizeof(UNICODE_STRING) || (offset & 1) != 0 || offset > returned || name->Length > returned - offset)
                return InvalidData;

            var length = Math.Min(name->Length / sizeof(char), (int)(volumeBytes / sizeof(char)) - 1);
            var characters = new ReadOnlySpan<char>(name->Buffer.Value, length);

            var terminator = characters.IndexOf('\0');
            if (terminator >= 0)
                length = terminator;

            IO_STATUS_BLOCK io = default;
            ulong relativeName = 0;
            status = Nt.NtQueryInformationFile(file, &io, &relativeName, sizeof(ulong), FILE_INFORMATION_CLASS.FileNameInformation).Value;
            if (status is not (0 or unchecked((int)0x80000005)))
                return FromNtStatus(status, useFilterHResult);

            var relativeBytes = (uint)relativeName;
            if (relativeBytes != 0 && (char)(relativeName >> 32) == '\\' && relativeBytes < name->Length)
                length = Math.Min(length, (int)((name->Length - relativeBytes) / sizeof(char)));

            var volumeName = new Span<char>(volume, length + 1);
            characters[..length].CopyTo(volumeName);
            volumeName[length] = '\0';
            return AttachFilterInstance(new PCWSTR((char*)volume), instance, useFilterHResult, out created);
        }
        finally
        {
            NativeMemory.Free(volume);
            NativeMemory.Free(objectName);
        }
    }

    private static unsafe int AttachFilterInstance(PCWSTR volume, PCWSTR instance, bool useFilterHResult, out bool created)
    {
        created = false;
        fixed (char* filterName = "wcifs")
        {
            var filter = new PCWSTR(filterName);
            HFILTER_INSTANCE existing = default;

            var result = WcStorageSdk.FilterInstanceCreate(filter, volume, instance, &existing).Value;
            if (result == 0)
            {
                WcStorageSdk.FilterInstanceClose(existing);
                return 0;
            }

            for (var attempt = 0; attempt < 20; attempt++)
            {
                result = WcStorageSdk.FilterAttach(filter, volume, instance, 0, default).Value;
                switch (result)
                {
                    case InstanceNameCollision:
                        return 0;

                    case FilterNotFound:
                        var loadResult = LoadFilterWithPrivilege(filter, useFilterHResult);
                        if (loadResult < 0 && loadResult is not (unchecked((int)0x800700B7) or unchecked((int)0x80070420)))
                            return result;

                        break;

                    case FilterNotReady:
                        long interval = -1_000_000; // 100 ms in 100 ns units.
                        NtDelayExecution(0, &interval);
                        break;

                    default:
                        created = result == 0;
                        return result;
                }
            }

            return result;
        }
    }

    private static int LoadFilterWithPrivilege(PCWSTR filter, bool useFilterHResult)
    {
        var result = WcStorageSdk.FilterLoad(filter).Value;
        const int privilegeNotHeld = unchecked((int)0xC0000061);
        if (result >= 0 || (result != unchecked((int)0x80070522) && result != FromNtStatus(privilegeNotHeld, useFilterHResult)))
            return result;

        // Restore the caller's security context before any caller exception filter can run.
        try
        {
            return LoadWithThreadPrivilege(filter, useFilterHResult);
        }
        catch
        {
            throw;
        }
    }

    private static unsafe int LoadWithThreadPrivilege(PCWSTR filter, bool useFilterHResult)
    {
        var token = InvalidHandle;
        var impersonating = false;
        var privilegeChanged = false;

        try
        {
            const uint queryAndAdjustPrivileges = 0x28;

            var status = Nt.NtOpenThreadToken(CurrentThread, queryAndAdjustPrivileges, default, &token).Value;
            if (status == unchecked((int)0xC000007C)) // STATUS_NO_TOKEN
            {
                status = RtlImpersonateSelf(2); // SecurityImpersonation
                if (status < 0)
                    return FromNtStatus(status, useFilterHResult);

                impersonating = true;
                status = Nt.NtOpenThreadToken(CurrentThread, queryAndAdjustPrivileges, default, &token).Value;
            }

            if (status != 0)
                return FromNtStatus(status, useFilterHResult);

            status = AdjustLoadPrivilege(token, true, out privilegeChanged);
            return status == 0 ? WcStorageSdk.FilterLoad(filter).Value : FromNtStatus(status, useFilterHResult);
        }
        finally
        {
            if (!impersonating && privilegeChanged && AdjustLoadPrivilege(token, false, out _) != 0)
                Debug.Fail("Could not restore the WCIFS caller's thread privilege.");
            if (token != InvalidHandle)
                Nt.NtClose(token);

            if (impersonating)
            {
                nint noToken = 0;
                if (Nt.NtSetInformationThread(CurrentThread, (THREADINFOCLASS)5, &noToken, (uint)sizeof(nint)).Value != 0)
                    Debug.Fail("Could not revert WCIFS thread impersonation.");
            }
        }
    }

    private static unsafe int AdjustLoadPrivilege(HANDLE token, bool enable, out bool changed)
    {
        TOKEN_PRIVILEGES request = default;
        request.PrivilegeCount = 1;
        request.Privileges[0].Luid.LowPart = 10; // SE_LOAD_DRIVER_PRIVILEGE
        if (enable)
            request.Privileges[0].Attributes = TOKEN_PRIVILEGES_ATTRIBUTES.SE_PRIVILEGE_ENABLED;

        TOKEN_PRIVILEGES previous = default;
        uint returned;

        var status = Nt.NtAdjustPrivilegesToken(token, default, &request, (uint)sizeof(TOKEN_PRIVILEGES), &previous, &returned).Value;
        changed = enable && status >= 0 && previous.PrivilegeCount != 0;
        return status == 0x106 ? unchecked((int)0xc0070514) : status;
    }

    private static int FromWin32(int error) => error <= 0 ? error : unchecked((int)0x80070000) | (error & 0xFFFF);

    private static int FromNtStatus(int status, bool useFilterHResult)
    {
        if (!useFilterHResult)
            return status | 0x10000000; // HRESULT_FROM_NT

        var facility = (status >> 16) & 0xFFF;
        return facility switch
        {
            0 when status == 0x102 => unchecked((int)0x80070102),
            0 => FromWin32((int)WcStorageSdk.RtlNtStatusToDosError(new NTSTATUS(status))),
            0x1C when status == unchecked((int)0x801C0001) => unchecked((int)0x8007007A),
            0x1C => (status & unchecked((int)0x801FFFFF)) | 0x001F0000,
            _ => unchecked((int)0x80004005),
        };
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ntdll.dll")]
    private static partial int RtlImpersonateSelf(int impersonationLevel);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtDelayExecution(byte alertable, long* interval);
}
