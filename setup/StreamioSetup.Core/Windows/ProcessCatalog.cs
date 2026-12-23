using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace StreamioSetup.Core.Windows;

internal sealed class ProcessCatalog : IProcessCatalog
{
    public ProcessDetails? Find(int processId)
    {
        using var snapshot = NativeMethods.CreateToolhelp32Snapshot(NativeMethods.SnapshotProcesses, 0);
        if (snapshot.IsInvalid) throw new Win32Exception();
        var entry = new NativeMethods.ProcessEntry { Size = (uint)Marshal.SizeOf<NativeMethods.ProcessEntry>() };
        for (var more = NativeMethods.Process32FirstW(snapshot, ref entry); more; more = NativeMethods.Process32NextW(snapshot, ref entry))
        {
            if (entry.ProcessId != processId) continue;
            var name = entry.ExeFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? entry.ExeFile[..^4] : entry.ExeFile;
            return new ProcessDetails(name, GetExecutablePath(processId), (int)entry.ParentProcessId);
        }
        return null;
    }

    private static string? GetExecutablePath(int processId)
    {
        if (TryGetExecutablePath(processId, out var path) != NativeMethods.ErrorAccessDenied) return path;
        // A service process may refuse even an administrator, except with the debug privilege. Hold it only for this query.
        try { Process.EnterDebugMode(); }
        catch (Win32Exception) { return null; }
        try
        {
            TryGetExecutablePath(processId, out path);
            return path;
        }
        finally { Process.LeaveDebugMode(); }
    }

    private static int TryGetExecutablePath(int processId, out string? path)
    {
        path = null;
        using var process = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, processId);
        if (process.IsInvalid) return Marshal.GetLastPInvokeError();
        var buffer = new char[32768];
        var size = buffer.Length;
        if (!NativeMethods.QueryFullProcessImageNameW(process, 0, buffer, ref size)) return Marshal.GetLastPInvokeError();
        path = new string(buffer, 0, size);
        return 0;
    }
}
