using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.Security.Authorization;
using Windows.Win32.Storage.FileSystem;
using Wdk = Windows.Wdk.PInvoke;

namespace Containers.Windows.Silos;

public static unsafe partial class WcifsWorkspace
{
    // Workspace specialization of Containers.Windows.Wci's WciLayerEntryRecovery.
    private static class RootMarkerRecovery
    {
        internal const int AccessDenied = unchecked((int)0x80070005);
        private const int PrivilegeNotAssigned = unchecked((int)0xd0070514);
        private const int FacilityNtBit = 0x10000000;
        private const int StatusNotAllAssigned = 0x106;
        private const uint ReadOnly = (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_READONLY;
        private const OBJECT_SECURITY_INFORMATION Owner = OBJECT_SECURITY_INFORMATION.OWNER_SECURITY_INFORMATION;
        private const OBJECT_SECURITY_INFORMATION Dacl = OBJECT_SECURITY_INFORMATION.DACL_SECURITY_INFORMATION;
        private const OBJECT_SECURITY_INFORMATION OwnerAndGroup = Owner | OBJECT_SECURITY_INFORMATION.GROUP_SECURITY_INFORMATION;
        private const OBJECT_SECURITY_INFORMATION SavedSecurity = OwnerAndGroup | Dacl;
        private const FILE_FLAGS_AND_ATTRIBUTES ReopenFlags = FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS;

        // Concurrent recoveries in this assembly must not snapshot each other's temporary descriptor.
        private static readonly Lock RecoveryLock = new Lock();
        private static readonly HANDLE InvalidHandle = new HANDLE(-1);

        // Resolve the entry once, then use its open handle and filesystem ID for recovery.
        internal static int SetAfterDenied(string view, ReadOnlySpan<byte> record)
        {
            lock (RecoveryLock)
            {
                var hr = OpenMarkerEntry(view, FILE_ACCESS_RIGHTS.READ_CONTROL, out var anchor);
                if (hr < 0)
                    return hr;

                PSECURITY_DESCRIPTOR original = default;
                try
                {
                    var error = (uint)PInvoke.GetSecurityInfo(anchor, SE_OBJECT_TYPE.SE_FILE_OBJECT, SavedSecurity, null, null, null, null, &original);
                    if (error != 0)
                        return MarkerHResult((int)error);

                    // FileIdInfo accepts this READ_CONTROL handle. Zero denotes an unavailable 128-bit ID.
                    FILE_ID_INFO identity;
                    if (!PInvoke.GetFileInformationByHandleEx(anchor, FILE_INFO_BY_HANDLE_CLASS.FileIdInfo, &identity, (uint)sizeof(FILE_ID_INFO)))
                        return MarkerLastError();
                    if (!new ReadOnlySpan<byte>(&identity.FileId, sizeof(FILE_ID_128)).ContainsAnyExcept((byte)0))
                        return MarkerHResult((int)WIN32_ERROR.ERROR_NOT_SUPPORTED);

                    var fileId = new FILE_ID_DESCRIPTOR
                    {
                        dwSize = (uint)sizeof(FILE_ID_DESCRIPTOR),
                        Type = FILE_ID_TYPE.ExtendedFileIdType,
                    };
                    fileId.Anonymous.ExtendedFileId = identity.FileId;

                    hr = EnableAssignedRecoveryPrivileges();
                    if (hr < 0)
                        return hr;

                    return GrantAndWrite(anchor, &fileId, original, record);
                }
                finally
                {
                    if (original.Value != null)
                        _ = PInvoke.LocalFree(new HLOCAL(original.Value));

                    PInvoke.CloseHandle(anchor);
                }
            }
        }

        private static int EnableAssignedRecoveryPrivileges()
        {
            HANDLE token;
            if (!PInvoke.OpenProcessToken(PInvoke.GetCurrentProcess(), TOKEN_ACCESS_MASK.TOKEN_QUERY | TOKEN_ACCESS_MASK.TOKEN_ADJUST_PRIVILEGES, &token))
                return MarkerLastError();

            try
            {
                // These privileges stay enabled on the process token. Access checks still use the thread's effective
                // identity.
                ReadOnlySpan<uint> privilegeIds = [9, 18]; // SeTakeOwnershipPrivilege, SeRestorePrivilege
                foreach (var privilegeId in privilegeIds)
                {
                    TOKEN_PRIVILEGES state = default;
                    state.PrivilegeCount = 1;
                    state.Privileges[0].Luid.LowPart = privilegeId;
                    state.Privileges[0].Attributes = TOKEN_PRIVILEGES_ATTRIBUTES.SE_PRIVILEGE_ENABLED;

                    var status = Wdk.NtAdjustPrivilegesToken(token, default, &state, 0, null, null).Value;
                    if (status == StatusNotAllAssigned)
                        return PrivilegeNotAssigned;
                    if (status < 0)
                        return status | FacilityNtBit;
                }

                return 0;
            }
            finally
            {
                PInvoke.CloseHandle(token);
            }
        }

        private static int GrantAndWrite(HANDLE anchor, FILE_ID_DESCRIPTOR* fileId, PSECURITY_DESCRIPTOR original, ReadOnlySpan<byte> record)
        {
            // The Administrators SID (S-1-5-32-544) fits in four DWORDs.
            var sidMemory = stackalloc uint[4];
            var administrators = new PSID(sidMemory);
            uint sidSize = 4 * sizeof(uint);
            if (!PInvoke.CreateWellKnownSid(WELL_KNOWN_SID_TYPE.WinBuiltinAdministratorsSid, default, administrators, &sidSize))
                return MarkerLastError();

            var entry = new EXPLICIT_ACCESS_W
            {
                grfAccessPermissions = (uint)GENERIC_ACCESS_RIGHTS.GENERIC_ALL,
                grfAccessMode = ACCESS_MODE.SET_ACCESS,
                Trustee = new TRUSTEE_W
                {
                    TrusteeForm = TRUSTEE_FORM.TRUSTEE_IS_SID,
                    TrusteeType = TRUSTEE_TYPE.TRUSTEE_IS_GROUP,
                    ptstrName = new PWSTR((char*)sidMemory),
                },
            };
            PSECURITY_DESCRIPTOR beforeGrant = default;
            ACL* temporaryDacl = null;

            var ownerChanged = false;
            var daclChanged = false;
            var readOnlyCleared = false;
            var ownerWriter = InvalidHandle;
            var daclWriter = InvalidHandle;
            var attributeReader = InvalidHandle;
            var attributeWriter = InvalidHandle;
            var file = InvalidHandle;

            try
            {
                // Read the owner and DACL after enabling the privileges.
                ACL* currentDacl = null;

                var error = (uint)PInvoke.GetSecurityInfo(anchor, SE_OBJECT_TYPE.SE_FILE_OBJECT, Owner | Dacl, null, null, &currentDacl, null, &beforeGrant);
                if (error != 0)
                    return MarkerHResult((int)error);

                SECURITY_DESCRIPTOR update;

                var descriptor = new PSECURITY_DESCRIPTOR(&update);
                if (!PInvoke.InitializeSecurityDescriptor(descriptor, 1) || !PInvoke.SetSecurityDescriptorOwner(descriptor, administrators, false))
                    return MarkerLastError();

                ownerWriter = Reopen(anchor, fileId, FILE_ACCESS_RIGHTS.WRITE_OWNER);
                if (ownerWriter == InvalidHandle)
                    return MarkerLastError();

                var hr = ApplySecurity(ownerWriter, Owner, descriptor);
                if (hr < 0)
                    return hr;

                ownerChanged = true;

                error = (uint)PInvoke.SetEntriesInAcl(1, &entry, currentDacl, &temporaryDacl);
                if (error != 0)
                    return MarkerHResult((int)error);
                if (!PInvoke.SetSecurityDescriptorDacl(descriptor, true, temporaryDacl, false))
                    return MarkerLastError();

                // The temporary owner may now have WRITE_DAC. Keep both handles to cover failure paths.
                daclWriter = Reopen(anchor, fileId, FILE_ACCESS_RIGHTS.WRITE_DAC);
                if (daclWriter == InvalidHandle)
                    return MarkerLastError();

                hr = ApplySecurity(daclWriter, Dacl, descriptor);
                if (hr < 0)
                    return hr;

                daclChanged = true;
                hr = ApplySecurity(ownerWriter, Owner, beforeGrant);
                if (hr < 0)
                    return hr;

                ownerChanged = false;

                attributeReader = Reopen(anchor, fileId, FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES);
                if (attributeReader == InvalidHandle)
                    return MarkerLastError();

                hr = ReadMarkerBasicInfo(attributeReader, out var beforeRetry);
                if (hr < 0)
                    return hr;

                if ((beforeRetry.FileAttributes & ReadOnly) != 0)
                {
                    attributeWriter = Reopen(anchor, fileId, FILE_ACCESS_RIGHTS.FILE_WRITE_ATTRIBUTES);
                    if (attributeWriter == InvalidHandle)
                        return MarkerLastError();

                    var writable = beforeRetry.FileAttributes & ~ReadOnly;
                    hr = SetAttributes(attributeWriter, writable);
                    if (hr < 0)
                        return hr;

                    readOnlyCleared = true;
                }

                file = Reopen(anchor, fileId, MarkerWriteAccess);
                if (file == InvalidHandle)
                    return MarkerLastError();

                hr = WriteMarkerRecord(file, record, out var writtenEntry);
                if (hr < 0)
                    return hr;

                hr = ApplySecurity(ownerWriter, OwnerAndGroup, original);
                if (hr < 0)
                    return hr;

                hr = ApplySecurity(daclWriter, Dacl, original);
                if (hr < 0)
                    return hr;

                daclChanged = false;
                if (readOnlyCleared)
                    writtenEntry.FileAttributes |= ReadOnly;

                hr = RestoreMarkerBasicInfo(file, writtenEntry);
                if (hr >= 0)
                    readOnlyCleared = false;

                return hr;
            }
            finally
            {
                // Clean up temporary changes on an early exit while preserving the first failure.
                if (daclChanged)
                    _ = ApplySecurity(daclWriter, Dacl, original);
                if (ownerChanged)
                    _ = ApplySecurity(ownerWriter, Owner, beforeGrant);
                if (readOnlyCleared && ReadMarkerBasicInfo(attributeReader, out var current) == 0)
                    _ = SetAttributes(attributeWriter, current.FileAttributes | ReadOnly);
                if (file != InvalidHandle)
                    PInvoke.CloseHandle(file);
                if (attributeWriter != InvalidHandle)
                    PInvoke.CloseHandle(attributeWriter);
                if (attributeReader != InvalidHandle)
                    PInvoke.CloseHandle(attributeReader);
                if (daclWriter != InvalidHandle)
                    PInvoke.CloseHandle(daclWriter);
                if (ownerWriter != InvalidHandle)
                    PInvoke.CloseHandle(ownerWriter);
                if (temporaryDacl != null)
                    _ = PInvoke.LocalFree(new HLOCAL(temporaryDacl));
                if (beforeGrant.Value != null)
                    _ = PInvoke.LocalFree(new HLOCAL(beforeGrant.Value));
            }
        }

        private static HANDLE Reopen(HANDLE anchor, FILE_ID_DESCRIPTOR* fileId, FILE_ACCESS_RIGHTS access) => PInvoke.OpenFileById(anchor, fileId, (uint)access, FILE_SHARE_MODE.FILE_SHARE_READ, null, ReopenFlags);

        // Updating security by handle confines the change to this entry.
        private static int ApplySecurity(HANDLE file, OBJECT_SECURITY_INFORMATION fields, PSECURITY_DESCRIPTOR descriptor)
        {
            var status = Wdk.NtSetSecurityObject(file, (uint)fields, descriptor).Value;
            return status < 0 ? MarkerHResult((int)PInvoke.RtlNtStatusToDosError(new NTSTATUS(status))) : 0;
        }

        private static int SetAttributes(HANDLE file, uint attributes) =>
            RestoreMarkerBasicInfo(file, new FILE_BASIC_INFO
            {
                FileAttributes = attributes == 0 ? (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL : attributes,
            });
    }
}
