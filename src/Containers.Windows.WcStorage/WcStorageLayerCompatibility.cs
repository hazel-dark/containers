using System.Runtime.Versioning;
using Windows.Wdk.System.OfflineRegistry;
using Windows.Win32.Foundation;
using OfflineRegistrySdk = Windows.Wdk.WcStorageSdk;

namespace Containers.Windows.WcStorage;

public static class WcStorageLayerCompatibility
{
    private const string CurrentVersionKey = @"Microsoft\Windows NT\CurrentVersion";
    private const uint RegistryString = 1;
    private const uint RegistryDword = 4;

    /// <summary>
    /// Checks the base layer's offline Software_Base hive against the Server 2025 delta-hive
    /// eligibility rule. An unreadable hive or missing or invalid build values returns false.
    /// </summary>
    [SupportedOSPlatform(WciPlatform.SupportedVersion)]
    public static unsafe bool SupportsDeltaHives(string baseLayerDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(baseLayerDirectory);
        if (baseLayerDirectory.Contains('\0'))
            throw new ArgumentException("The layer directory contains a NUL character.", nameof(baseLayerDirectory));

        var hivePath = baseLayerDirectory + @"\Hives\Software_Base";
        ORHKEY hive;
        fixed (char* path = hivePath)
        {
            var status = OfflineRegistrySdk.OROpenHive(new PCWSTR(path), &hive);
            if (status is WIN32_ERROR.ERROR_FILE_NOT_FOUND or WIN32_ERROR.ERROR_PATH_NOT_FOUND)
            {
                // The compatibility probe constructs an ordinary in-memory hive on a missing file.
                if (WcStorageOfflineRegistry.CreateHive(out var empty, 0) != 0)
                    return false;

                hive = (ORHKEY)empty;
            }
            else if (status != WIN32_ERROR.ERROR_SUCCESS)
            {
                return false;
            }
        }

        try
        {
            fixed (char* key = CurrentVersionKey, buildName = "CurrentBuildNumber", revisionName = "UBR")
            {
                if (!TryReadBuild(hive, new PCWSTR(key), new PCWSTR(buildName), out var build))
                    return false;

                uint revision = 0;
                uint type = 0;
                uint size = sizeof(uint);
                if (OfflineRegistrySdk.ORGetValue(hive, new PCWSTR(key), new PCWSTR(revisionName), &type, &revision, &size) != WIN32_ERROR.ERROR_SUCCESS || type != RegistryDword)
                    return false;

                return build > 20348 || (build == 20348 && revision >= 768);
            }
        }
        finally
        {
            WcStorageOfflineRegistry.CloseHive((nint)hive);
        }
    }

    [SupportedOSPlatform(WciPlatform.SupportedVersion)]
    private static unsafe bool TryReadBuild(ORHKEY hive, PCWSTR key, PCWSTR name, out uint build)
    {
        build = 0;
        uint type = 0;
        uint size = 0;
        if (OfflineRegistrySdk.ORGetValue(hive, key, name, &type, null, &size) != WIN32_ERROR.ERROR_SUCCESS || type != RegistryString || size == 0 || (size & 1) != 0 || size / sizeof(char) >= Array.MaxLength)
            return false;

        char[] text;
        try
        {
            text = new char[size / sizeof(char) + 1];
        }
        catch (OutOfMemoryException)
        {
            return false;
        }

        fixed (char* buffer = text)
        {
            if (OfflineRegistrySdk.ORGetValue(hive, key, name, &type, buffer, &size) != WIN32_ERROR.ERROR_SUCCESS || type != RegistryString)
                return false;
        }

        return TryParseBuild(text, out build);
    }

    private static bool TryParseBuild(ReadOnlySpan<char> text, out uint build)
    {
        build = 0;

        var index = 0;
        while (index < text.Length && char.IsWhiteSpace(text[index]))
            index++;

        var negative = index < text.Length && text[index] == '-';
        if (index < text.Length && text[index] is '+' or '-')
            index++;

        // Parse a signed 32-bit decimal prefix before the unsigned comparison.
        var limit = negative ? 2147483648u : int.MaxValue;
        uint magnitude = 0;

        var start = index;
        for (; index < text.Length; index++)
        {
            var digit = DecimalDigit(text[index]);
            if (digit < 0)
                break;
            if (magnitude > (limit - (uint)digit) / 10)
                return false;

            magnitude = magnitude * 10 + (uint)digit;
        }

        if (index == start)
            return false;

        build = negative ? unchecked(0u - magnitude) : magnitude;
        return true;
    }

    private static int DecimalDigit(char value)
    {
        if (char.IsAsciiDigit(value))
            return value - '0';

        // The Windows wide-character conversion recognizes these ten-digit blocks.
        ReadOnlySpan<char> zeroes = ['\u0660', '\u06f0', '\u0966', '\u09e6', '\u0a66', '\u0ae6', '\u0b66', '\u0c66', '\u0ce6', '\u0d66', '\u0e50', '\u0ed0', '\u0f20', '\u1040', '\u17e0', '\u1810', '\uff10'];
        foreach (var zero in zeroes)
        {
            var digit = value - zero;
            if ((uint)digit < 10)
                return digit;
        }

        return -1;
    }
}
