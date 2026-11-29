using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Wdk.System.OfflineRegistry;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using OfflineRegistrySdk = Windows.Wdk.WcStorageSdk;
using static Containers.Windows.WcStorage.WcStorageOfflineRegistry;

namespace Containers.Windows.WcStorage;

/// <summary>Creates the offline registry delta hives for a Windows container sandbox.</summary>
[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public static class WcStorageRegistrySandbox
{
    private const uint RegistryDword = 4;

    /// <summary>Creates a Hives directory and its five delta hives in an existing caller-owned sandbox directory.</summary>
    /// <remarks>Requires an absent Hives directory. A failure leaves the directory and any files already created in place.</remarks>
    public static unsafe void Initialize(string sandboxRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(sandboxRoot);
        if (sandboxRoot.Contains('\0'))
            throw new ArgumentException("The sandbox directory contains a NUL character.", nameof(sandboxRoot));

        var directory = sandboxRoot + @"\Hives";
        fixed (char* path = directory)
        {
            if (!WcStorageSdk.CreateDirectory(new PCWSTR(path), null))
                throw RegistryError((uint)Marshal.GetLastPInvokeError(), "CreateDirectoryW", directory);
        }

        foreach (var name in WcStorageRegistryLayer.HiveNames)
        {
            CheckOfflineStatus(CreateHive(out var hive, DeltaHiveFormat), "ORCreateHiveEx");
            try
            {
                var path = directory + "\\" + name + "_Delta";
                if (name == "System")
                    SetSystemMarker((ORHKEY)hive, ["ControlSet001", "Control", "Windows Containers"]);

                const uint genericWrite = 0x40000000;

                var file = OpenRegistryFile(path, genericWrite, FILE_CREATION_DISPOSITION.CREATE_NEW, FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS);
                try
                {
                    CheckOfflineStatus(SaveHiveToHandle(hive, (nint)file, 10, 0, DeltaHiveFormat), "ORSaveHiveToHandle");
                }
                finally
                {
                    _ = WcStorageSdk.CloseHandle(file);
                }
            }
            finally
            {
                CloseHive(hive);
            }
        }
    }

    // Open each key component, creating it if necessary. Each recursive call owns its opened child key.
    private static unsafe void SetSystemMarker(ORHKEY parent, ReadOnlySpan<string> keys)
    {
        if (keys.IsEmpty)
        {
            uint enabled = 1;
            fixed (char* value = "CryptoSpecializeNeeded")
            {
                CheckOfflineStatus((uint)OfflineRegistrySdk.ORSetValue(parent, value, RegistryDword, (byte*)&enabled, sizeof(uint)), "ORSetValue");
            }

            return;
        }

        ORHKEY key = default;
        try
        {
            fixed (char* name = keys[0])
            {
                if (OfflineRegistrySdk.OROpenKey(parent, name, &key) != WIN32_ERROR.ERROR_SUCCESS)
                {
                    CloseOfflineKeyIfOpen(ref key);
                    CheckOfflineStatus((uint)OfflineRegistrySdk.ORCreateKey(parent, name, default, 0, default, &key, null), "ORCreateKey");
                    CloseOfflineKeyIfOpen(ref key);
                    CheckOfflineStatus((uint)OfflineRegistrySdk.OROpenKey(parent, name, &key), "OROpenKey");
                }
            }

            SetSystemMarker(key, keys[1..]);
        }
        finally
        {
            CloseOfflineKeyIfOpen(ref key);
        }
    }

    private static void CloseOfflineKeyIfOpen(ref ORHKEY key)
    {
        if (!key.IsNull)
        {
            _ = OfflineRegistrySdk.ORCloseKey(key);
            key = default;
        }
    }
}
