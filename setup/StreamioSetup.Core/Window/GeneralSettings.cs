namespace StreamioSetup.Core;

/// <summary>The settings of service-config.cmd as the General page edits them.</summary>
public static class GeneralSettings
{
    /// <summary>An older site file has no role line. start-streamio.cmd then handles both roles.</summary>
    public static IReadOnlyList<string> GetRoles(IReadOnlyDictionary<string, string> values) =>
        values["STREAMIO_ROLES"] is { Length: > 0 } roles ? roles.Split(' ') : [RoleContext.Gateway, RoleContext.Manager];

    public static string JoinRoles(bool gateway, bool manager) =>
        string.Join(' ', new[] { gateway ? RoleContext.Gateway : null, manager ? RoleContext.Manager : null }.OfType<string>());

    /// <summary>Leaves untouched lines alone. An empty value may be a missing line, so it is written once.</summary>
    public static IReadOnlyDictionary<string, string> FindChanges(
        IReadOnlyDictionary<string, string> current, IReadOnlyDictionary<string, string> shown) =>
        shown.Where(item => current[item.Key].Length == 0 || item.Value != current[item.Key]).ToDictionary(item => item.Key, item => item.Value);
}

/// <summary>A validated request for add-firewall-rule.cmd, with the question to ask first.</summary>
public sealed record FirewallRequest(IReadOnlyList<string> Tokens, string Question)
{
    /// <param name="values">The current service-config.cmd values, or null when they could not be read.</param>
    public static FirewallRequest ForGateway(string port, string clients, IReadOnlyDictionary<string, string>? values)
    {
        if (!ServiceConfigFile.IsValid("GATEWAY_PORT", port, values))
            throw new SetupException("Enter a gateway port that is not used by the session manager or desktops.");
        if (!ServiceConfigFile.IsValid("STREAMIO_CLIENTS", clients))
            throw new SetupException("Enter LocalSubnet, an IPv4 address or an IPv4 subnet.");
        return new([port, clients], $"Allow {clients} to connect to TCP {port} on this host (Domain and Private networks)?");
    }

    public static FirewallRequest ForManager(string port, string gateway)
    {
        if (!ServiceConfigFile.IsValid("SESSION_MANAGER_PORT", port)) throw new SetupException("Enter a valid session manager port.");
        if (!ClientAddress.IsValid(gateway, allowSubnet: false)) throw new SetupException("Enter the single IPv4 address of the gateway.");
        return new([RoleContext.Manager, gateway, port],
            $"Allow {gateway} to connect to TCP {port} and to the desktop ports 9001 to 9999 on this host (Domain and Private networks)?");
    }
}
