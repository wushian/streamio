using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace StreamioSetup.Core;

/// <summary>One readiness result. State is ok, warn or fail.</summary>
public sealed record ReadinessCheck(string Id, string State, string Text);

public sealed record RoleReport(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("service")] string Service,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("port")] int Port,
    [property: JsonPropertyName("config")] string Config,
    [property: JsonPropertyName("logs")] string Logs,
    [property: JsonPropertyName("checks")] IReadOnlyList<ReadinessCheck> Checks);

public sealed record ReadinessReport(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("root")] string Root,
    [property: JsonPropertyName("settings")] IReadOnlyDictionary<string, string> Settings,
    [property: JsonPropertyName("checks")] IReadOnlyList<ReadinessCheck> Checks,
    [property: JsonPropertyName("roles")] IReadOnlyList<RoleReport> Roles)
{
    public const string LinePrefix = "STREAMIO-REPORT ";

    /// <summary>The code page of redirected output varies. The default encoder escapes everything outside ASCII.</summary>
    public string ToLine() => LinePrefix + JsonSerializer.Serialize(this);

    /// <summary>Reads a line written by <see cref="ToLine"/>, or returns null for any other text.</summary>
    public static ReadinessReport? TryParse(string line)
    {
        if (!line.StartsWith(LinePrefix, StringComparison.Ordinal)) return null;
        try
        {
            var report = JsonSerializer.Deserialize<ReadinessReport>(line.AsSpan(LinePrefix.Length));
            return report is { Version: 1, Settings: not null, Checks: not null, Roles: not null } ? report : null;
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>Checks that never throw and never change anything. Their text must not contain a setting value.</summary>
public sealed partial class Readiness(SetupHost host)
{
    private const string Ok = "ok";
    private const string Warn = "warn";
    private const string Fail = "fail";

    private readonly PathGuard guard = new(host.FileSecurity, host.User);
    private readonly EnvDocumentStore store = new(host);
    private readonly DependencyServices dependencies = new(host);
    private readonly Firewall firewall = new(host);

    internal NssmPackage Nssm { get; init; } = new(host.Network);

    public ReadinessReport GetReport(IReadOnlyList<string> roles)
    {
        var settings = ServiceConfigFile.Keys.ToDictionary(key => key, host.Variable);
        List<ReadinessCheck> shared = [CheckInstallPath(), CheckNssm(), .. CheckDependencyServices(), .. CheckSharedSecret()];
        var entries = roles.Select(name =>
        {
            var role = RoleContext.Create(host, name);
            List<ReadinessCheck> checks = [CheckFiles(role), .. CheckRuntime(role), CheckConfiguration(role), .. CheckDependencies(role),
                .. CheckService(role), CheckFirewall(role)];
            string status;
            try { status = new RoleService(host, role).GetState().ToString(); }
            catch (Exception) { status = "Unknown"; }
            return new RoleReport(name, role.ServiceName, status, role.Port, role.ConfigFile, role.LogDirectory, checks);
        }).ToList();
        return new ReadinessReport(1, host.Root, settings, shared, entries);
    }

    private static ReadinessCheck New(string id, string state, string text) => new(id, state, Whitespace().Replace(text, " ").Trim());

    internal ReadinessCheck CheckInstallPath() => Attempt("install-path", () =>
    {
        guard.AssertPrivate(host.Root);
        return host.Root;
    });

    private ReadinessCheck CheckNssm() => Attempt("nssm", () =>
    {
        var path = host.InRoot("nssm.exe");
        if (!File.Exists(path)) throw new SetupException("Missing nssm.exe. start-streamio.cmd downloads it.");
        Nssm.Verify(path);
        return "Verified nssm.exe";
    });

    private static ReadinessCheck Attempt(string id, Func<string> check, string failure = Fail)
    {
        try { return New(id, Ok, check()); }
        catch (Exception error) { return New(id, failure, error.Message); }
    }

    private List<ReadinessCheck> CheckDependencyServices()
    {
        const string id = "dependency-service";
        var checks = new List<ReadinessCheck>();
        try
        {
            foreach (var name in dependencies.GetNames())
            {
                var state = dependencies.GetState(name);
                checks.Add(New(id, state == ServiceState.Running ? Ok : Fail, $"{name} is {state}"));
            }
        }
        catch (Exception error) { checks.Add(New(id, Fail, error.Message)); }
        return checks;
    }

    private IEnumerable<ReadinessCheck> CheckSharedSecret()
    {
        // Only meaningful when both roles are configured on this host.
        string? gateway, manager;
        try
        {
            gateway = ReadSecret(RoleContext.Gateway);
            manager = ReadSecret(RoleContext.Manager);
        }
        catch (Exception) { return []; }
        if (string.IsNullOrEmpty(gateway) || string.IsNullOrEmpty(manager)) return [];
        return [string.Equals(gateway, manager, StringComparison.Ordinal)
            ? New("vdi-secret", Ok, "Gateway and manager use the same VDI_SECRET")
            : New("vdi-secret", Fail, "Gateway and manager have different VDI_SECRET settings")];

        string? ReadSecret(string role) => EnvDocument.Read(Path.Combine(host.DataDirectory, role, "service.env")).Get("VDI_SECRET");
    }

    internal static ReadinessCheck CheckFiles(RoleContext role)
    {
        List<string> files = [role.Executable];
        if (role.BackendPath is not null) files.Add(role.BackendPath);
        var missing = files.Where(file => !File.Exists(file)).ToList();
        return missing.Count > 0 ? New("files", Fail, $"Missing {string.Join(", ", missing)}") : New("files", Ok, string.Join(", ", files));
    }

    internal IEnumerable<ReadinessCheck> CheckRuntime(RoleContext role)
    {
        if (role.Role != RoleContext.Manager) return [];
        // Same lookup as session-manager/src/windows_process.rs.
        var system = host.Variable("GSTREAMER_1_0_ROOT_MSVC_X86_64");
        if (system.Length == 0) system = @"C:\gstreamer\1.0\msvc_x86_64";
        var bundled = host.InRoot(@"lib\gstreamer-1.0");
        if (Directory.Exists(bundled)) return [New("runtime", Ok, "Bundled GStreamer runtime")];
        return [File.Exists(Path.Combine(system, @"bin\gstreamer-1.0-0.dll"))
            ? New("runtime", Ok, $"GStreamer runtime in {system}")
            : New("runtime", Fail, $"Missing GStreamer runtime in {bundled} and {system}")];
    }

    private ReadinessCheck CheckConfiguration(RoleContext role)
    {
        if (!File.Exists(role.ConfigFile))
            return New("config", Fail, $"Missing {role.ConfigFile}. Run service-control.cmd init {role.Role}.");
        try
        {
            var result = store.Check(role.Executable, role.ConfigFile);
            return New("config", result.IsValid ? Ok : Fail, $"{role.ConfigFile} - {result.Message}");
        }
        catch (Exception error) { return New("config", Fail, error.Message); }
    }

    private sealed record Dependency(string Key, string Label, int DefaultPort, string Severity);

    private static readonly Dependency[] ManagerDependencies = [new("GATEWAY_URL", "Gateway", 80, Warn)];

    private static readonly Dependency[] GatewayDependencies =
    [
        new("DATABASE_URL", "PostgreSQL", 5432, Fail), new("REDIS_URL", "Redis", 6379, Fail),
        new("OIDC_ISSUER_URL", "OIDC issuer", 443, Warn),
    ];

    internal List<ReadinessCheck> CheckDependencies(RoleContext role)
    {
        var checks = new List<ReadinessCheck>();
        EnvDocument document;
        // A missing or unreadable file is already reported by the config check.
        try { document = EnvDocument.Read(role.ConfigFile); }
        catch (Exception) { return checks; }
        foreach (var target in role.Role == RoleContext.Gateway ? GatewayDependencies : ManagerDependencies)
        {
            var value = document.Get(target.Key);
            if (string.IsNullOrEmpty(value)) continue;
            // The PostgreSQL client also accepts the server in the query string. Do not guess in that case.
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.DnsSafeHost.Length == 0 || ServerInQuery().IsMatch(uri.Query))
            {
                checks.Add(New("dependency", Warn, $"{target.Label} was not checked. No single host in {target.Key}"));
                continue;
            }
            var port = uri.Port > 0 ? uri.Port : target.DefaultPort;
            var server = uri.DnsSafeHost;
            var shown = server.Contains(':') && IPAddress.TryParse(server, out var address) ? $"[{address}]:{port}" : $"{server}:{port}";
            checks.Add(host.Network.CanConnect(server, port)
                ? New("dependency", Ok, $"{target.Label} {shown} is reachable")
                : New("dependency", target.Severity, $"{target.Label} {shown} is not reachable ({target.Key})"));
        }
        return checks;
    }

    private List<ReadinessCheck> CheckService(RoleContext role)
    {
        var service = new RoleService(host, role);
        ServiceState state;
        try { state = service.GetState(); }
        catch (Exception error) { return [New("service", Fail, error.Message)]; }
        List<ReadinessCheck> checks = [New("service", state == ServiceState.Running ? Ok : Fail, $"{role.ServiceName} is {state}")];
        if (state == ServiceState.Missing) return checks;
        checks.Add(Attempt("settings", () =>
        {
            service.AssertOwned();
            service.AssertInstalledSettings();
            return "Installed settings match service-config.cmd";
        }));
        if (state != ServiceState.Running) return checks;
        bool healthy;
        try { healthy = service.Responds(); }
        catch (Exception) { healthy = false; }
        checks.Add(healthy
            ? New("health", Ok, $"{role.HealthUrl} HTTP {role.ExpectedStatus}")
            : New("health", Fail, $"{role.HealthUrl} did not return HTTP {role.ExpectedStatus}"));
        return checks;
    }

    internal ReadinessCheck CheckFirewall(RoleContext role) => Attempt("firewall", () =>
    {
        var missing = firewall.FindMissing(role.Role);
        if (missing.Count == 0) return string.Join(", ", Firewall.RuleNames(role.Role));
        var hint = role.Role == RoleContext.Gateway ? "add-firewall-rule.cmd" : "add-firewall-rule.cmd manager <gateway-ip>";
        throw new SetupException($"No rule {string.Join(", ", missing)}. For remote clients run {hint}");
    }, Warn);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex("[?&](host|hostaddr|port)=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServerInQuery();
}
