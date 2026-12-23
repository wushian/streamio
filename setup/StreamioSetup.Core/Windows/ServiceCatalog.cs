using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace StreamioSetup.Core.Windows;

internal sealed class ServiceCatalog : IServiceCatalog
{
    public ServiceStatus Query(string name)
    {
        using var manager = NativeMethods.OpenSCManagerW(null, null, NativeMethods.ScManagerConnect);
        if (manager.IsInvalid) throw new Win32Exception();
        using var service = NativeMethods.OpenServiceW(manager, name, NativeMethods.ServiceQueryStatus);
        if (service.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is NativeMethods.ErrorServiceDoesNotExist or NativeMethods.ErrorInvalidName) return new(ServiceState.Missing, 0);
            throw new Win32Exception(error);
        }
        if (!NativeMethods.QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<NativeMethods.ServiceStatusProcess>(), out _))
            throw new Win32Exception();
        var state = status.CurrentState switch
        {
            1 => IsDisabled(manager, name) ? ServiceState.Disabled : ServiceState.Stopped,
            2 => ServiceState.StartPending,
            3 => ServiceState.StopPending,
            4 => ServiceState.Running,
            5 => ServiceState.ContinuePending,
            6 => ServiceState.PausePending,
            7 => ServiceState.Paused,
            _ => throw new InvalidOperationException($"Unknown state {status.CurrentState} of service {name}."),
        };
        return new(state, (int)status.ProcessId);
    }

    private static bool IsDisabled(NativeMethods.ServiceHandle manager, string name)
    {
        using var service = NativeMethods.OpenServiceW(manager, name, NativeMethods.ServiceQueryConfig);
        if (service.IsInvalid) throw new Win32Exception();
        NativeMethods.QueryServiceConfigW(service, 0, 0, out var size);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!NativeMethods.QueryServiceConfigW(service, buffer, size, out _)) throw new Win32Exception();
            return Marshal.PtrToStructure<NativeMethods.ServiceConfigHeader>(buffer).StartType == NativeMethods.ServiceDisabled;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public object? ReadRegistry(string service, string? subkey, string value)
    {
        var path = $@"SYSTEM\CurrentControlSet\Services\{service}" + (subkey is null ? "" : $@"\{subkey}");
        using var key = Registry.LocalMachine.OpenSubKey(path);
        return key?.GetValue(value);
    }
}
