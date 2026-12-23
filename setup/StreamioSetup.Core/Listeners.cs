using System.Globalization;
using System.Text.RegularExpressions;

namespace StreamioSetup.Core;

internal static class Listeners
{
    public static IReadOnlyList<int> FindOwners(SetupHost host, int port)
    {
        var result = host.Run(host.InSystem("netstat.exe"), ProcessOutput.Capture, "-ano");
        if (result.ExitCode != 0) throw new SetupException("Unable to inspect TCP listeners.");
        // Match local TCP port and a zero remote port in both address families. The state column is localized.
        var row = new Regex($@"^\s*TCP\s+\S+:{port}\s+\S+:0\s+\S+\s+([0-9]+)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return result.Lines.Select(line => row.Match(line)).Where(match => match.Success)
            .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).Distinct().Order().ToList();
    }

    public static void AssertPortFree(SetupHost host, int port)
    {
        var owners = FindOwners(host, port);
        if (owners.Count == 0) return;
        foreach (var id in owners) host.Write($"TCP {port} is in use by PID {id} {host.ProcessCatalog.Find(id)?.Name}");
        throw new SetupException("Not starting. Free the port or change service-config.cmd and reinstall.");
    }
}
