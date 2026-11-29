using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Wdk.System.OfflineRegistry;
using Windows.Win32.Security;
using OfflineRegistrySdk = Windows.Wdk.WcStorageSdk;

namespace Containers.Windows.WcStorage;

[SupportedOSPlatform(WciPlatform.SupportedVersion)]
internal static unsafe partial class WcStorageOfflineMerge
{
    private const string DeletedPrefix = "$$deleted$$:";
    private const uint FileNotFound = 2;
    private const uint InvalidHandle = 6;
    private const uint BackupSecurityInformation = 0x10000;
    private const uint KeyFlagsInformation = 9;
    private const uint ValueFlagsInformation = 5;
    private const uint DeletedKey = 1;
    private const uint ReplacedValues = 2;
    private const uint ReplacedKey = 4;
    private const uint DeletedValue = 1;

    // Both hive handles belong to the caller. A failed merge can leave partial changes in the destination hive.
    internal static void Merge(nint destination, nint delta)
    {
        var status = destination == 0 || delta == 0 ? InvalidHandle : MergeKey((ORHKEY)destination, (ORHKEY)delta);
        if (status != 0)
        {
            var hresult = unchecked((int)status);
            if (hresult > 0)
                hresult = unchecked((int)0x80070000) | (hresult & 0xffff);

            throw new IOException($"The offline hive merge failed (0x{hresult:X8}).", hresult);
        }
    }

    private static uint MergeKey(ORHKEY destination, ORHKEY delta)
    {
        var status = ReadKeyFlags(delta, out var keyFlags);
        if (status != 0)
            return status;

        var replaceValues = (keyFlags & ReplacedValues) != 0;
        if (replaceValues)
        {
            status = DeleteAllValues(destination);
            if (status != 0)
                return status;

            status = CopySecurityDescriptor(destination, delta);
            if (status != 0)
                return status;
        }

        uint subkeyCount, maxSubkeyName, maxClassName, valueCount, maxValueName, maxValueBytes;
        status = (uint)OfflineRegistrySdk.ORQueryInfoKey(delta, default, null, &subkeyCount, &maxSubkeyName, &maxClassName, &valueCount, &maxValueName, &maxValueBytes, null, null);
        if (status != 0)
            return status;

        status = MergeValues(destination, delta, replaceValues, valueCount, maxValueName, maxValueBytes);
        if (status != 0)
            return status;

        var nameBuffer = new char[checked(maxSubkeyName + 1)];
        var classBuffer = new char[checked(maxClassName + 1)];
        fixed (char* name = nameBuffer, className = classBuffer)
        {
            for (uint index = 0; index < subkeyCount; index++)
            {
                var nameLength = (uint)nameBuffer.Length;
                var classLength = (uint)classBuffer.Length;
                status = (uint)OfflineRegistrySdk.OREnumKey(delta, index, name, &nameLength, className, &classLength, null);
                if (status != 0)
                    return status;

                var marker = nameBuffer.AsSpan(0, (int)nameLength).StartsWith(DeletedPrefix, StringComparison.Ordinal);
                status = MergeChild(destination, delta, name, className, marker);
                if (status != 0)
                    return status;
            }
        }

        return 0;
    }

    private static uint MergeValues(ORHKEY destination, ORHKEY delta, bool replaceValues, uint count, uint maxName, uint maxBytes)
    {
        var nameBuffer = new char[checked(maxName + 1)];

        // A zero-capacity call still needs a valid buffer pointer.
        var dataBuffer = new byte[Math.Max(1u, maxBytes)];
        fixed (char* name = nameBuffer)
        fixed (byte* data = dataBuffer)
        {
            for (uint index = 0; index < count; index++)
            {
                var nameLength = (uint)nameBuffer.Length;
                var byteLength = maxBytes;
                uint type;

                var status = (uint)OfflineRegistrySdk.OREnumValue(delta, index, name, &nameLength, &type, data, &byteLength);
                if (status != 0)
                    return status;

                uint flags = 0;
                uint flagsSize = sizeof(uint);
                status = ORQueryInfoKeyValueEx((nint)delta.Value, name, ValueFlagsInformation, &flags, &flagsSize);
                if (status != 0)
                    return status;

                if ((flags & DeletedValue) != 0)
                {
                    if (!replaceValues)
                        status = DeleteValueIfPresent(destination, name);
                }
                else if (nameBuffer.AsSpan(0, (int)nameLength).StartsWith(DeletedPrefix, StringComparison.Ordinal))
                {
                    status = DeleteValueIfPresent(destination, name + DeletedPrefix.Length);
                }
                else
                {
                    status = (uint)OfflineRegistrySdk.ORSetValue(destination, name, type, data, byteLength);
                }

                if (status != 0)
                    return status;
            }
        }

        return 0;
    }

    private static uint MergeChild(ORHKEY destination, ORHKEY delta, char* name, char* className, bool marker)
    {
        ORHKEY deltaChild = default;
        ORHKEY destinationChild = default;

        try
        {
            var status = (uint)OfflineRegistrySdk.OROpenKey(delta, name, &deltaChild);
            if (status != 0)
                return status;

            status = ReadKeyFlags(deltaChild, out var flags);
            if (status != 0)
                return status;

            var deleted = (flags & DeletedKey) != 0;
            var replaced = (flags & ReplacedKey) != 0;
            if (marker || deleted || replaced)
            {
                var target = marker && !deleted && !replaced ? name + DeletedPrefix.Length : name;
                status = ObliterateKeyAndSubkeys(destination, target);
                if (status != 0 || marker || deleted)
                    return status;
            }

            status = (uint)OfflineRegistrySdk.OROpenKey(destination, name, &destinationChild);
            if (status == FileNotFound)
                status = (uint)OfflineRegistrySdk.ORCreateKey(destination, name, className, 0, default, &destinationChild, null);
            if (status != 0)
                return status;

            status = MergeKey(destinationChild, deltaChild);
            if (status == 0)
            {
                CloseKey(destinationChild);
                destinationChild = default;
            }

            return status;
        }
        finally
        {
            // Its failure path closes these handles in delta-then-destination order.
            CloseKey(deltaChild);
            CloseKey(destinationChild);
        }
    }

    private static uint DeleteAllValues(ORHKEY key)
    {
        uint count, maxName;

        var status = (uint)OfflineRegistrySdk.ORQueryInfoKey(key, default, null, null, null, null, &count, &maxName, null, null, null);
        if (status != 0)
            return status;

        var buffer = new char[checked(maxName + 1)];
        fixed (char* name = buffer)
        {
            for (uint index = 0; index < count; index++)
            {
                var length = (uint)buffer.Length;

                // Each deletion shifts the next value to index zero.
                status = (uint)OfflineRegistrySdk.OREnumValue(key, 0, name, &length, null, null, null);
                if (status != 0)
                    return status;

                status = (uint)OfflineRegistrySdk.ORDeleteValue(key, name);
                if (status != 0)
                    return status;
            }
        }

        return 0;
    }

    private static uint CopySecurityDescriptor(ORHKEY destination, ORHKEY delta)
    {
        uint size;

        var status = (uint)OfflineRegistrySdk.ORQueryInfoKey(delta, default, null, null, null, null, null, null, null, &size, null);
        if (status != 0)
            return status;

        var buffer = new byte[Math.Max(1u, size)];
        fixed (byte* data = buffer)
        {
            var descriptor = new PSECURITY_DESCRIPTOR(data);
            status = (uint)OfflineRegistrySdk.ORGetKeySecurity(delta, BackupSecurityInformation, descriptor, &size);
            return status == 0 ? (uint)OfflineRegistrySdk.ORSetKeySecurity(destination, BackupSecurityInformation, descriptor) : status;
        }
    }

    private static uint ObliterateKeyAndSubkeys(ORHKEY parent, char* target)
    {
        ORHKEY key = default;
        try
        {
            var status = (uint)OfflineRegistrySdk.OROpenKey(parent, target, &key);
            if (status != 0)
                return status == FileNotFound ? 0 : status;

            uint count, maxName;
            status = (uint)OfflineRegistrySdk.ORQueryInfoKey(key, default, null, &count, &maxName, null, null, null, null, null, null);
            if (status != 0)
                return status;

            // Snapshot the children in enumeration order before deleting any of them.
            var children = new string[count];
            var buffer = new char[checked(maxName + 1)];
            fixed (char* name = buffer)
            {
                for (uint index = 0; index < count; index++)
                {
                    var length = (uint)buffer.Length;
                    status = (uint)OfflineRegistrySdk.OREnumKey(key, index, name, &length, default, null, null);
                    if (status != 0)
                        return status;

                    children[index] = new string(name);
                }
            }

            foreach (var child in children)
            {
                fixed (char* name = child)
                {
                    status = ObliterateKeyAndSubkeys(key, name);
                    if (status != 0)
                        return status;
                }
            }

            status = (uint)OfflineRegistrySdk.ORDeleteKey(parent, target);
            return status == FileNotFound ? 0 : status;
        }
        finally
        {
            CloseKey(key);
        }
    }

    private static uint ReadKeyFlags(ORHKEY key, out uint flags)
    {
        uint value = 0;
        uint size = sizeof(uint);

        var status = ORQueryInfoKeyEx((nint)key.Value, KeyFlagsInformation, &value, &size);
        flags = value;
        return status;
    }

    private static uint DeleteValueIfPresent(ORHKEY key, char* name)
    {
        var status = (uint)OfflineRegistrySdk.ORDeleteValue(key, name);
        return status == FileNotFound ? 0 : status;
    }

    private static void CloseKey(ORHKEY key)
    {
        if (!key.IsNull)
            _ = OfflineRegistrySdk.ORCloseKey(key);
    }

    [LibraryImport("offreg.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint ORQueryInfoKeyEx(nint key, uint informationClass, uint* information, uint* size);

    [LibraryImport("offreg.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint ORQueryInfoKeyValueEx(nint key, char* name, uint informationClass, uint* information, uint* size);
}
