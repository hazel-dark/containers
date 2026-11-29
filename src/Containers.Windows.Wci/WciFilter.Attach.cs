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
using Nt = Windows.Wdk.WciSdk;

namespace Containers.Windows.Wci;

public static partial class WciFilter
{
    private const int FilterNotFound = unchecked((int)0x801F0013);
    private const int FilterNotReady = unchecked((int)0x801F0008);
    private const int InstanceNameCollision = unchecked((int)0x801F0012);
    private const int PrivilegeNotHeld = unchecked((int)0x80070522);
    private const int InvalidData = unchecked((int)0x8007000D);
    private static readonly HANDLE InvalidHandle = new HANDLE(-1);
    private static readonly HANDLE CurrentThread = new HANDLE(-2);

    /// <summary>Ensures that the named WCIFS instance is attached to the volume containing an existing path.</summary>
    /// <param name="path">An existing directory or file on the volume. The first NUL ends the path.</param>
    /// <param name="mode">Zero selects the inner instance, one the outer instance.</param>
    /// <param name="created">True when this call attached a new instance.</param>
    /// <returns>A signed HRESULT. Requires Windows Server 2025 or later.</returns>
    public static int Attach(string? path, uint mode, out bool created)
    {
        created = false;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
            return unchecked((int)0x8007007F); // ERROR_PROC_NOT_FOUND

        var instance = InstanceName(mode);
        if (instance is null)
            return unchecked((int)0x80070057);

        return AttachExistingPath(path, instance, (uint)GENERIC_ACCESS_RIGHTS.GENERIC_READ, useNtFacility: false, out created);
    }

    /// <summary>Ensures that the WCIFS instance used by filter setup exists on the volume containing a root or layer path.</summary>
    /// <param name="path">An existing file or directory the caller can open for reading attributes.</param>
    /// <param name="instance">The inner or outer WCIFS instance.</param>
    /// <returns>A signed HRESULT from opening the path, resolving its volume or acquiring the instance.</returns>
    /// <remarks>
    /// This is the volume attachment stage of WciSetupFilter on Server 2022 and Server 2025.
    /// Use <see cref="DiscoverSetupPaths"/> to attach the named instance and read the root and layer identities in setup order.
    /// The instance stays attached if a later setup operation fails.
    /// </remarks>
    public static int EnsureSetupVolumeInstance(string? path, WciFilterInstance instance)
    {
        var instanceName = InstanceName((uint)instance);
        if (instanceName is null)
            return unchecked((int)0x80070057);

        return AttachExistingPath(path, instanceName, (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES, useNtFacility: !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100), out _);
    }

    private static int AttachExistingPath(string? path, string instance, uint access, bool useNtFacility, out bool created)
    {
        created = false;

        var file = OpenExistingPathHandle(path, access);
        if (file == InvalidHandle)
            return FromWin32(Marshal.GetLastPInvokeError());

        try
        {
            return AttachFileVolume(file, instance, useNtFacility, out created);
        }
        catch (OutOfMemoryException)
        {
            return unchecked((int)0x8007000E);
        }
        finally
        {
            WciSdk.CloseHandle(file);
        }
    }

    private static int OpenExistingPath(string? path, uint access, out HANDLE file)
    {
        file = OpenExistingPathHandle(path, access);
        return file == InvalidHandle ? FromFailedWin32(Marshal.GetLastPInvokeError()) : 0;
    }

    private static unsafe HANDLE OpenExistingPathHandle(string? path, uint access)
    {
        fixed (char* name = path)
        {
            return WciSdk.CreateFile(new PCWSTR(name), access,
                FILE_SHARE_MODE.FILE_SHARE_READ, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT);
        }
    }

    private static int AttachFileVolume(HANDLE file, string instance, bool useNtFacility, out bool created)
    {
        created = false;

        var result = GetVolumeFromFile(file, useNtFacility, out var volume);
        return volume is null ? result : AttachInstance(volume, instance, useNtFacility, out created);
    }

    private static unsafe int AttachInstance(string volume, string instance, bool useNtFacility, out bool created)
    {
        created = false;
        fixed (char* filter = "wcifs", volumeName = volume, instanceName = instance)
        {
            HFILTER_INSTANCE existing = default;

            var result = WciSdk.FilterInstanceCreate(filter, volumeName, instanceName, &existing).Value;
            if (result == 0)
            {
                WciSdk.FilterInstanceClose(existing);
                return result;
            }

            // A concurrent caller can win the attach after the instance lookup above.
            for (var attempt = 0; attempt < 20; attempt++)
            {
                result = WciSdk.FilterAttach(filter, volumeName, instanceName).Value;
                if (result == InstanceNameCollision)
                    return 0;

                if (result == FilterNotFound)
                {
                    var load = EnsureFilterLoaded(useNtFacility);
                    if (load < 0 && load is not (unchecked((int)0x800700B7) or unchecked((int)0x80070420)))
                        return result;
                }
                else if (result == FilterNotReady)
                {
                    long interval = -1_000_000; // 100 ms, in 100 ns units.
                    NtDelayExecution(0, &interval);
                }
                else
                {
                    created = result == 0;
                    break;
                }
            }

            return result;
        }
    }

    private static int FromWin32(int error) => error <= 0 ? error : unchecked((int)0x80070000) | (error & 0xffff);

    // These discovery failures leave no handle or record for the caller to use.
    private static int FromFailedWin32(int error) => error == 0 ? unchecked((int)0x80004005) : FromWin32(error);

    private static int NtHResult(int status)
    {
        var facility = (status >> 16) & 0xfff;
        return facility switch
        {
            0 when status == 0x102 => unchecked((int)0x80070102),
            0 => FromWin32((int)WciSdk.RtlNtStatusToDosError(new NTSTATUS(status))),
            0x1c when status == unchecked((int)0x801C0001) => unchecked((int)0x8007007A),
            0x1c => (status & unchecked((int)0x801FFFFF)) | 0x001F0000,
            _ => unchecked((int)0x80004005)
        };
    }

    private static unsafe int LoadFilter()
    {
        fixed (char* name = "wcifs")
            return WciSdk.FilterLoad(name).Value;
    }

    private static int FromNtStatus(int status, bool useNtFacility) => useNtFacility ? status | 0x10000000 : NtHResult(status);

    private static unsafe int GetVolumeFromFile(HANDLE file, bool useNtFacility, out string? volume)
    {
        volume = null;
        const uint nameInformation = 1;
        const uint initialCapacity = 0x810;

        var objectName = stackalloc byte[(int)initialCapacity];
        byte* allocated = null;

        try
        {
            uint required = 0;

            var status = Nt.NtQueryObject(file, (OBJECT_INFORMATION_CLASS)nameInformation, objectName, initialCapacity, &required).Value;
            var nameCapacity = 0x800 / sizeof(char);
            if (required == 0)
                return FromNtStatus(status, useNtFacility);

            var validLength = required;
            if (required > initialCapacity)
            {
                allocated = (byte*)NativeMemory.Alloc(required);
                objectName = allocated;
                nameCapacity = (int)((required - 14) / sizeof(char));
                uint returned = 0;
                status = Nt.NtQueryObject(file, (OBJECT_INFORMATION_CLASS)nameInformation, objectName, required, &returned).Value;
                if (status != 0 || returned == 0)
                    return FromNtStatus(status, useNtFacility);
                if (returned > required)
                    return InvalidData;

                validLength = returned;
            }
            else if (status < 0)
            {
                return FromNtStatus(status, useNtFacility);
            }

            var name = (UNICODE_STRING*)objectName;

            // The counted UTF-16 string is part of ObjectNameInformation's output buffer.
            if (validLength < sizeof(UNICODE_STRING))
                return InvalidData;

            var offset = (nuint)((byte*)name->Buffer.Value - objectName);
            if (name->Length == 0 || (name->Length & 1) != 0 || offset < (nuint)sizeof(UNICODE_STRING) || (offset & 1) != 0 || offset > validLength || name->Length > validLength - offset)
                return InvalidData;

            var fullLength = name->Length / sizeof(char);
            var length = Math.Min(fullLength, nameCapacity - 1);
            var characters = new ReadOnlySpan<char>(name->Buffer.Value, length);

            var terminator = characters.IndexOf('\0');
            if (terminator >= 0)
                length = terminator;

            IO_STATUS_BLOCK io = default;
            ulong relativeName = 0;
            status = Nt.NtQueryInformationFile(file, &io, &relativeName, sizeof(ulong), FILE_INFORMATION_CLASS.FileNameInformation).Value;
            if (status is not (0 or unchecked((int)0x80000005)))
                return FromNtStatus(status, useNtFacility);

            var relativeBytes = (uint)relativeName;
            if (relativeBytes != 0 && (char)(relativeName >> 32) == '\\' && relativeBytes < name->Length)
                length = Math.Min(length, (int)((name->Length - relativeBytes) / sizeof(char)));

            volume = new string(characters[..length]);
            return 0;
        }
        finally
        {
            NativeMemory.Free(allocated);
        }
    }

    private static int EnsureFilterLoaded(bool useNtFacility)
    {
        var status = LoadFilter();
        const int statusPrivilegeNotHeld = unchecked((int)0xc0000061);
        if (status >= 0 || (status != PrivilegeNotHeld && status != FromNtStatus(statusPrivilegeNotHeld, useNtFacility)))
            return status;

        return LoadWithThreadPrivilege(useNtFacility);
    }

    private static unsafe int LoadWithThreadPrivilege(bool useNtFacility)
    {
        var token = InvalidHandle;
        var impersonating = false;
        var privilegeChanged = false;

        try
        {
            var status = Nt.NtOpenThreadToken(CurrentThread, 0x28, default, &token).Value;
            if (status == unchecked((int)0xc000007c)) // STATUS_NO_TOKEN
            {
                status = RtlImpersonateSelf(2);
                if (status < 0)
                    return FromNtStatus(status, useNtFacility);

                impersonating = true;
                status = Nt.NtOpenThreadToken(CurrentThread, 0x28, default, &token).Value;
            }

            if (status != 0)
                return FromNtStatus(status, useNtFacility);

            status = AdjustLoadPrivilege(token, true, out privilegeChanged);
            return status == 0 ? LoadFilter() : FromNtStatus(status, useNtFacility);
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
        uint bytes;

        var status = Nt.NtAdjustPrivilegesToken(token, default, &request, (uint)sizeof(TOKEN_PRIVILEGES), &previous, &bytes).Value;
        changed = enable && status >= 0 && previous.PrivilegeCount != 0;
        return status == 0x106 ? unchecked((int)0xc0070514) : status;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ntdll.dll")]
    private static partial int RtlImpersonateSelf(int impersonationLevel);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtDelayExecution(byte alertable, long* interval);
}
