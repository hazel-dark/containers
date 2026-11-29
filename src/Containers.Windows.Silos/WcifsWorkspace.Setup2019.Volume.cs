using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Wdk.Foundation;
using Windows.Wdk.Storage.FileSystem;
using Windows.Wdk.System.Threading;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.Storage.InstallableFileSystems;
using Windows.Win32.System.IO;
using Nt = Windows.Wdk.PInvoke;

namespace Containers.Windows.Silos;

public static unsafe partial class WcifsWorkspace
{
    // WciFilter.Attach: the named instance exists on the volume containing the
    // opened path. The workspaces' view and lower can be on different volumes.
    private static int AcquireSetupVolume2019(HANDLE file)
    {
        var result = GetSetupVolumeName2019(file, out var volume);
        if (volume is null)
            return result;

        const int instanceNameCollision = unchecked((int)0x801F0012);
        const int filterNotFound = unchecked((int)0x801F0013);
        const int filterNotReady = unchecked((int)0x801F0008);
        fixed (char* filter = "wcifs", volumeName = volume, instance = SetupInstance)
        {
            HFILTER_INSTANCE existing = default;
            result = PInvoke.FilterInstanceCreate(filter, volumeName, instance, &existing).Value;
            if (result == 0)
            {
                PInvoke.FilterInstanceClose(existing);
                return 0;
            }

            for (var attempt = 0; attempt < 20; attempt++)
            {
                result = PInvoke.FilterAttach(filter, volumeName, instance).Value;
                if (result == instanceNameCollision)
                    return 0;

                if (result == filterNotFound)
                {
                    var load = LoadSetupFilter2019();
                    if (load < 0 && load is not (AlreadyExists or ServiceAlreadyRunning))
                        return result;
                }
                else if (result == filterNotReady)
                {
                    long interval = -1_000_000; // Relative 100 ms, in 100 ns units.
                    NtDelayExecution(0, &interval);
                }
                else
                {
                    break;
                }
            }

            return result;
        }
    }

    private static int GetSetupVolumeName2019(HANDLE file, out string? volume)
    {
        volume = null;
        const uint initialCapacity = 0x810;
        const OBJECT_INFORMATION_CLASS nameInformation = (OBJECT_INFORMATION_CLASS)1;

        var objectName = stackalloc byte[(int)initialCapacity];
        byte* allocated = null;

        try
        {
            uint required = 0;

            var status = Nt.NtQueryObject(file, nameInformation, objectName, initialCapacity, &required).Value;
            var nameCapacity = 0x800 / sizeof(char);
            if (required == 0)
                return SetupHResultFromNt(status);

            var validLength = required;
            if (required > initialCapacity)
            {
                allocated = (byte*)NativeMemory.Alloc(required);
                objectName = allocated;
                nameCapacity = (int)((required - 14) / sizeof(char));
                uint returned = 0;
                status = Nt.NtQueryObject(file, nameInformation, objectName, required, &returned).Value;
                if (status != 0 || returned == 0)
                    return SetupHResultFromNt(status);
                if (returned > required)
                    return InvalidSetupData;

                validLength = returned;
            }
            else if (status < 0)
            {
                return SetupHResultFromNt(status);
            }

            if (validLength < sizeof(UNICODE_STRING))
                return InvalidSetupData;

            var name = (UNICODE_STRING*)objectName;
            var offset = (nuint)((byte*)name->Buffer.Value - objectName);
            if (name->Length == 0 || (name->Length & 1) != 0 || offset < (nuint)sizeof(UNICODE_STRING) || (offset & 1) != 0 || offset > validLength || name->Length > validLength - offset)
                return InvalidSetupData;

            var length = Math.Min(name->Length / sizeof(char), nameCapacity - 1);
            var characters = new ReadOnlySpan<char>(name->Buffer.Value, length);
            var terminator = characters.IndexOf('\0');
            if (terminator >= 0)
                length = terminator;

            IO_STATUS_BLOCK io = default;
            ulong relativeName = 0;
            status = Nt.NtQueryInformationFile(file, &io, &relativeName, sizeof(ulong), FILE_INFORMATION_CLASS.FileNameInformation).Value;
            if (status is not (0 or unchecked((int)0x80000005))) // STATUS_BUFFER_OVERFLOW is expected.
                return SetupHResultFromNt(status);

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

    private static int SetupHResultFromNt(int status) => status | 0x10000000;

    private static int LoadSetupFilter2019()
    {
        var status = PInvoke.FilterLoad("wcifs").Value;
        const int privilegeNotHeld = unchecked((int)0x80070522);
        const int ntPrivilegeNotHeld = unchecked((int)0xd0000061);
        if (status is not (privilegeNotHeld or ntPrivilegeNotHeld))
            return status;

        return LoadSetupFilterWithPrivilege2019();
    }

    private static int LoadSetupFilterWithPrivilege2019()
    {
        var thread = new HANDLE(-2);
        var token = new HANDLE(-1);
        var impersonating = false;
        var privilegeChanged = false;

        try
        {
            var status = Nt.NtOpenThreadToken(thread, 0x28, default, &token).Value;
            if (status == unchecked((int)0xc000007c)) // STATUS_NO_TOKEN
            {
                status = RtlImpersonateSelf(2);
                if (status < 0)
                    return SetupHResultFromNt(status);

                impersonating = true;
                status = Nt.NtOpenThreadToken(thread, 0x28, default, &token).Value;
            }

            if (status != 0)
                return SetupHResultFromNt(status);

            status = AdjustSetupLoadPrivilege2019(token, true, out privilegeChanged);
            return status == 0 ? PInvoke.FilterLoad("wcifs").Value : SetupHResultFromNt(status);
        }
        finally
        {
            if (!impersonating && privilegeChanged && AdjustSetupLoadPrivilege2019(token, false, out _) != 0)
                Debug.Fail("Could not restore the WCIFS caller's thread privilege.");

            if ((nint)token != -1)
                Nt.NtClose(token);

            if (impersonating)
            {
                nint noToken = 0;
                if (Nt.NtSetInformationThread(thread, (THREADINFOCLASS)5, &noToken, (uint)sizeof(nint)).Value != 0)
                    Debug.Fail("Could not revert WCIFS thread impersonation.");
            }
        }
    }

    private static int AdjustSetupLoadPrivilege2019(HANDLE token, bool enable, out bool changed)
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
    private static partial int NtDelayExecution(byte alertable, long* interval);
}
