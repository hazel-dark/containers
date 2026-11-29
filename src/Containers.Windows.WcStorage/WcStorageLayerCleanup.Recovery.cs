using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.Security.Authorization;
using Windows.Win32.Storage.FileSystem;
using Nt = Windows.Wdk.WcStorageSdk;

namespace Containers.Windows.WcStorage;

public static unsafe partial class WcStorageLayerCleanup
{
    private const OBJECT_SECURITY_INFORMATION Owner = OBJECT_SECURITY_INFORMATION.OWNER_SECURITY_INFORMATION;
    private const OBJECT_SECURITY_INFORMATION Dacl = OBJECT_SECURITY_INFORMATION.DACL_SECURITY_INFORMATION;
    private const int MissingRecoveryPrivilegeHResult = unchecked((int)0xd0070514);

    private static SafeFileHandle OpenRecoveryEntry(SafeFileHandle parent, ReadOnlySpan<char> name, string path, RemovalKind kind, bool ordinaryDirectory, out FileAttributes attributes)
    {
        // Enable the privileges on the process token. File access still uses the calling thread's effective
        // identity.
        using (var processToken = new SafeAccessTokenHandle())
        {
            const TOKEN_ACCESS_MASK rights = TOKEN_ACCESS_MASK.TOKEN_QUERY | TOKEN_ACCESS_MASK.TOKEN_ADJUST_PRIVILEGES;
            HANDLE token;
            if (!WcStorageSdk.OpenProcessToken(WcStorageSdk.GetCurrentProcess(), rights, &token))
                throw Win32Error("OpenProcessToken", path, Marshal.GetLastPInvokeError());

            Marshal.InitHandle(processToken, (nint)token);
            EnableRecoveryPrivilege(token, 9, path);  // SeTakeOwnershipPrivilege
            EnableRecoveryPrivilege(token, 18, path); // SeRestorePrivilege
        }

        var access = FILE_ACCESS_RIGHTS.DELETE | FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES | FILE_ACCESS_RIGHTS.FILE_WRITE_ATTRIBUTES | FILE_ACCESS_RIGHTS.READ_CONTROL;
        if (ordinaryDirectory)
            access |= FILE_ACCESS_RIGHTS.WRITE_DAC | FILE_ACCESS_RIGHTS.WRITE_OWNER;

        // No shared delete keeps this particular link anchored from validation through disposition.
        var entry = Open(parent, name, path, access, backupIntent: true);
        try
        {
            var information = ReadAttributeTag(entry, path);
            attributes = (FileAttributes)information.FileAttributes;

            var redirected = information.ReparseTag != 0 || (attributes & FileAttributes.ReparsePoint) != 0;
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            if ((ordinaryDirectory && redirected) || (!ordinaryDirectory && isDirectory && !redirected))
                throw Win32Error("Validating the layer cleanup entry", path, (int)WIN32_ERROR.ERROR_CANT_ACCESS_FILE);
            if (ordinaryDirectory && !isDirectory)
                throw Win32Error("Opening an ordinary directory", path, (int)WIN32_ERROR.ERROR_DIRECTORY);

            RequireFinalPath(entry, path, kind);
            if (ordinaryDirectory)
                GrantDirectoryCleanupAccess(entry, path);

            // Files can acquire new hard links even while this handle is open. Retry unlinking this
            // link with the rights Windows granted on the handle, without changing shared security.
            return entry;
        }
        catch
        {
            entry.Dispose();
            throw;
        }
    }

    private static void EnableRecoveryPrivilege(HANDLE token, uint privilege, string path)
    {
        TOKEN_PRIVILEGES request = default;
        request.PrivilegeCount = 1;
        request.Privileges[0].Luid.LowPart = privilege;
        request.Privileges[0].Attributes = TOKEN_PRIVILEGES_ATTRIBUTES.SE_PRIVILEGE_ENABLED;

        var status = Nt.NtAdjustPrivilegesToken(token, default, &request, 0, null, null).Value;
        if (status == 0x106) // STATUS_NOT_ALL_ASSIGNED
            throw new IOException($"The layer cleanup caller lacks an assigned privilege for '{path}'.", MissingRecoveryPrivilegeHResult);
        if (status < 0)
            throw new IOException($"NtAdjustPrivilegesToken failed for '{path}'.", status | 0x10000000);
    }

    private static void GrantDirectoryCleanupAccess(SafeFileHandle entry, string path)
    {
        PSECURITY_DESCRIPTOR original = default;
        ACL* grantedDacl = null;

        try
        {
            PSID owner;
            ACL* originalDacl;

            var error = (int)WcStorageSdk.GetSecurityInfo(Raw(entry), SE_OBJECT_TYPE.SE_FILE_OBJECT, Owner | Dacl, &owner, null, &originalDacl, null, &original);
            if (error != 0)
                throw Win32Error("GetSecurityInfo", path, error);

            // The BUILTIN\\Administrators SID contains two subauthorities.
            var sid = stackalloc uint[4];
            var administrators = new PSID(sid);
            uint sidSize = 4 * sizeof(uint);
            if (!WcStorageSdk.CreateWellKnownSid(WELL_KNOWN_SID_TYPE.WinBuiltinAdministratorsSid, default, administrators, &sidSize))
                throw Win32Error("CreateWellKnownSid", path, Marshal.GetLastPInvokeError());

            var grant = new EXPLICIT_ACCESS_W
            {
                grfAccessPermissions = (uint)GENERIC_ACCESS_RIGHTS.GENERIC_ALL,
                grfAccessMode = ACCESS_MODE.SET_ACCESS,
                Trustee = new TRUSTEE_W
                {
                    TrusteeForm = TRUSTEE_FORM.TRUSTEE_IS_SID,
                    TrusteeType = TRUSTEE_TYPE.TRUSTEE_IS_GROUP,
                    ptstrName = new PWSTR((char*)sid),
                },
            };
            error = (int)WcStorageSdk.SetEntriesInAcl(1, &grant, originalDacl, &grantedDacl);
            if (error != 0)
                throw Win32Error("SetEntriesInAclW", path, error);

            SECURITY_DESCRIPTOR update;

            var descriptor = new PSECURITY_DESCRIPTOR(&update);
            if (!WcStorageSdk.InitializeSecurityDescriptor(descriptor, 1) || !WcStorageSdk.SetSecurityDescriptorOwner(descriptor, administrators, false) || !WcStorageSdk.SetSecurityDescriptorDacl(descriptor, true, grantedDacl, false))
                throw Win32Error("Preparing the layer cleanup descriptor", path, Marshal.GetLastPInvokeError());

            var ownershipStatus = Nt.NtSetSecurityObject(Raw(entry), (uint)Owner, descriptor).Value;
            if (ownershipStatus < 0)
                throw NtError("Taking ownership of the layer directory", path, ownershipStatus);

            // Set the descriptor on this handle instead of propagating ACL changes through descendants.
            int grantStatus;
            int restoreStatus;

            try
            {
                grantStatus = Nt.NtSetSecurityObject(Raw(entry), (uint)Dacl, descriptor).Value;
            }
            finally
            {
                restoreStatus = Nt.NtSetSecurityObject(Raw(entry), (uint)Owner, original).Value;
            }

            if (grantStatus < 0)
            {
                var failure = NtError("Granting layer directory cleanup access", path, grantStatus);
                if (restoreStatus < 0)
                    failure.Data["LayerDirectoryOwnerRestoreHResult"] = NtError("Restoring the layer directory owner", path, restoreStatus).HResult;

                throw failure;
            }

            if (restoreStatus < 0)
                throw NtError("Restoring the layer directory owner", path, restoreStatus);
        }
        finally
        {
            GC.KeepAlive(entry);
            if (grantedDacl != null)
                _ = WcStorageSdk.LocalFree(new HLOCAL(grantedDacl));
            if (original.Value != null)
                _ = WcStorageSdk.LocalFree(new HLOCAL(original.Value));
        }
    }

    private static void RemoveRecoveredEntry(SafeFileHandle entry, string path, FileAttributes attributes, int retry)
    {
        var flags = Delete | ((attributes & FileAttributes.ReadOnly) != 0 ? IgnoreReadOnly : 0);
        for (; ; retry++)
        {
            var status = SetDisposition(entry, flags, legacy: false);
            if (status >= 0)
                return;

            var error = DosError(status);
            if (retry >= 25 || error is not (SharingViolation or DirectoryNotEmpty))
                throw NtError("NtSetInformationFile", path, status);

            Thread.Sleep(Math.Min(retry * 5, 50));
        }
    }
}
