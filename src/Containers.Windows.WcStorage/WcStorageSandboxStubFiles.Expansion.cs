using System.Diagnostics;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.Security.Authorization;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.WcStorage;

public sealed partial class WcStorageSandboxStubFiles
{
    // Limit the temporary DACL change to the expanded destination directory.
    private unsafe void WithExpansionDacl(string path, Action populate)
    {
        _ = RelativePath(target.Path, path);
        RequireDirectoryPath(ParentDirectory(path), ValidateStubReference);

        using var file = OpenPath(path, (uint)(FILE_ACCESS_RIGHTS.READ_CONTROL | FILE_ACCESS_RIGHTS.WRITE_DAC | FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES), ReadWrite);
        var handle = new HANDLE(file.DangerousGetHandle());
        CheckReparse(RequireDirectory(handle, path), handle, path, ValidateStubReference);

        const SE_OBJECT_TYPE fileObject = SE_OBJECT_TYPE.SE_FILE_OBJECT;
        const OBJECT_SECURITY_INFORMATION dacl = OBJECT_SECURITY_INFORMATION.DACL_SECURITY_INFORMATION;
        PSECURITY_DESCRIPTOR original = default;
        ACL* originalDacl = null;

        var error = (uint)WcStorageSdk.GetSecurityInfo(handle, fileObject, dacl, null, null, &originalDacl, null, &original);
        if (error != 0)
            ThrowIfFailed(FromWin32((int)error), $"Read the WCIFS expansion DACL of '{path}'");

        try
        {
            const string expansionSecurity = "O:SYG:SYD:AI(A;ID;KA;;;BA)(A;CIIOID;GA;;;BA)(A;ID;KA;;;SY)" + "(A;CIIOID;GA;;;SY)(A;CIIOID;GA;;;CO)" +
                "(A;ID;KA;;;S-1-5-80-880578595-1860270145-482643319-2788375705-1540778122)" +
                "(A;OICIIOID;GA;;;S-1-5-80-880578595-1860270145-482643319-2788375705-1540778122)S:AI";
            PSECURITY_DESCRIPTOR temporary = default;
            fixed (char* sddl = expansionSecurity)
            {
                if (!WcStorageSdk.ConvertStringSecurityDescriptorToSecurityDescriptor(new PCWSTR(sddl), 1, &temporary, null))
                    throw LastError("Parse the fixed WCIFS expansion security descriptor");
            }

            try
            {
                BOOL present;
                BOOL defaulted;
                ACL* temporaryDacl;
                if (!WcStorageSdk.GetSecurityDescriptorDacl(temporary, &present, &temporaryDacl, &defaulted))
                    throw LastError("Read the fixed WCIFS expansion DACL");
                if (!present || temporaryDacl == null)
                    throw new IOException("The fixed WCIFS expansion descriptor has no DACL.", InvalidData);

                error = (uint)WcStorageSdk.SetSecurityInfo(handle, fileObject, dacl, default, default, temporaryDacl, null);
                if (error != 0)
                    ThrowIfFailed(FromWin32((int)error), $"Apply the WCIFS expansion DACL of '{path}'");
            }
            finally
            {
                _ = WcStorageSdk.LocalFree(new HLOCAL(temporary.Value));
            }

            try
            {
                populate();
                error = (uint)WcStorageSdk.SetSecurityInfo(handle, fileObject, dacl, default, default, originalDacl, null);
                if (error != 0)
                    ThrowIfFailed(FromWin32((int)error), $"Restore the WCIFS expansion DACL of '{path}'");
            }
            finally
            {
                error = (uint)WcStorageSdk.SetSecurityInfo(handle, fileObject, dacl, default, default, originalDacl, null);
                if (error != 0)
                    Trace.TraceWarning("Could not restore the WCIFS expansion DACL for '{0}' (Win32 error {1}).", path, error);
            }
        }
        finally
        {
            file.Dispose();
            _ = WcStorageSdk.LocalFree(new HLOCAL(original.Value));
        }
    }
}
