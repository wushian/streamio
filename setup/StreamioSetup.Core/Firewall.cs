namespace StreamioSetup.Core;

/// <summary>Inbound Windows firewall rules, managed through netsh.</summary>
public sealed class Firewall(SetupHost host)
{
    private const string GatewayRule = "Streamio Gateway TCP";
    private const string ManagerRule = "Streamio Session Manager TCP";
    private const string DesktopRule = "Streamio Managed Desktops TCP";

    private string Tool => host.InSystem("netsh.exe");

    public static IReadOnlyList<string> RuleNames(string role) =>
        role == RoleContext.Gateway ? [GatewayRule] : [ManagerRule, DesktopRule];

    public void Allow(string role, string remote, string port)
    {
        AssertRole(role);
        // Validate every input before elevation or changing any existing rules.
        var number = Port.Parse(port);
        var manager = role == RoleContext.Manager;
        if (!manager && (number.ToString() == host.Variable("SESSION_MANAGER_PORT") || Port.IsDesktop(number)))
            throw new SetupException("Invalid gateway port. The manager and desktop TCP ports are private.");
        if ((manager || !remote.Equals("LocalSubnet", StringComparison.OrdinalIgnoreCase)) &&
            !ClientAddress.IsValid(remote, allowSubnet: !manager))
            throw new SetupException("Specify a gateway IPv4 address for manager or a client IPv4 address/subnet for gateway.");
        var backend = host.InRoot("streamio.exe");
        if (manager && !File.Exists(backend)) throw new SetupException("Missing streamio.exe beside the scripts.");
        host.AssertAdministrator();
        if (!manager)
        {
            Add(GatewayRule, number.ToString(), remote);
            return;
        }
        Add(ManagerRule, number.ToString(), remote);
        // Only this binary can receive connections on dynamically allocated session ports.
        Add(DesktopRule, "9001-9999", remote, backend);
    }

    public void Remove(string role)
    {
        AssertRole(role);
        host.AssertAdministrator();
        foreach (var name in RuleNames(role))
        {
            DeleteExisting(name);
            host.Write($"Removed rule if present - {name}");
        }
    }

    /// <summary>Read-only. A failure of netsh counts as a missing rule.</summary>
    public IReadOnlyList<string> FindMissing(string role) =>
        RuleNames(role).Where(name => Netsh(ProcessOutput.Discard, "show", "rule", $"name={name}") != 0).ToList();

    private static void AssertRole(string role)
    {
        if (role is not (RoleContext.Gateway or RoleContext.Manager)) throw new SetupException("Expected gateway or manager.");
    }

    private void Add(string name, string ports, string remote, string? program = null)
    {
        DeleteExisting(name);
        List<string> options = ["add", "rule", $"name={name}", "dir=in", "action=allow", "protocol=TCP", $"localport={ports}",
            $"remoteip={remote}", "profile=domain,private", "enable=yes"];
        if (program is not null) options.Add($"program={program}");
        if (Netsh(ProcessOutput.Inherit, [.. options]) != 0) throw new SetupException($"Failed to add {name}");
        host.Write($"{name} allows TCP {ports} from {remote} on Domain and Private profiles.");
    }

    private void DeleteExisting(string name)
    {
        switch (Netsh(ProcessOutput.Discard, "show", "rule", $"name={name}"))
        {
            case 0:
                if (Netsh(ProcessOutput.Discard, "delete", "rule", $"name={name}", "dir=in") != 0)
                    throw new SetupException($"Failed to remove {name}");
                break;
            case 1: break;
            default: throw new SetupException($"Failed to inspect {name}");
        }
    }

    private int Netsh(ProcessOutput output, params string[] arguments) =>
        host.Run(Tool, output, ["advfirewall", "firewall", .. arguments]).ExitCode;
}
