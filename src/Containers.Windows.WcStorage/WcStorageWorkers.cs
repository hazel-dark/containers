using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;

namespace Containers.Windows.WcStorage;

[SupportedOSPlatform(WciPlatform.SupportedVersion)]
internal static class WcStorageWorkers
{
    internal static void Invoke(Action first, Action? second)
    {
        using var token = CaptureThreadToken();
        var firstWorker = StartWorker(token, first);
        if (second is null)
        {
            firstWorker.GetAwaiter().GetResult();
            return;
        }

        Task secondWorker;
        try
        {
            secondWorker = StartWorker(token, second);
        }
        catch
        {
            firstWorker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
            throw;
        }

        try
        {
            firstWorker.GetAwaiter().GetResult();
        }
        finally
        {
            secondWorker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
        }

        secondWorker.GetAwaiter().GetResult();
    }

    private static Task StartWorker(SafeAccessTokenHandle token, Action worker)
    {
        // Start with process identity, with no impersonation carried by the managed execution context.
        using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
        return Task.Factory.StartNew(() => InvokeWorker(token, worker), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private static unsafe void InvokeWorker(SafeAccessTokenHandle token, Action worker)
    {
        if (token.IsInvalid)
        {
            worker();
            return;
        }

        if (!WcStorageSdk.SetThreadToken(null, new HANDLE(token.DangerousGetHandle())))
            throw WcStorageOfflineRegistry.RegistryError((uint)Marshal.GetLastPInvokeError(), "SetThreadToken");

        try
        {
            worker();
        }
        finally
        {
            EnsureWorkerTokenReset(WcStorageSdk.SetThreadToken(null, default));
        }
    }

    private static void EnsureWorkerTokenReset(bool reset)
    {
        if (!reset)
            Debug.Fail("Could not clear the WC Storage worker thread token.");
    }

    private static unsafe SafeAccessTokenHandle CaptureThreadToken()
    {
        const TOKEN_ACCESS_MASK allTokenAccess = (TOKEN_ACCESS_MASK)0x000f01ff;

        var owner = new SafeAccessTokenHandle();
        HANDLE token;
        if (!WcStorageSdk.OpenThreadToken(WcStorageSdk.GetCurrentThread(), allTokenAccess, false, &token))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is (int)WIN32_ERROR.ERROR_NO_TOKEN or (int)WIN32_ERROR.ERROR_CANT_OPEN_ANONYMOUS)
                return owner;

            throw WcStorageOfflineRegistry.RegistryError((uint)error, "OpenThreadToken");
        }

        Marshal.InitHandle(owner, (nint)token);
        return owner;
    }
}
