namespace StreamioSetup.Core;

/// <summary>The fixed names, paths and ports of one role on this host.</summary>
public sealed class RoleContext
{
    public const string Gateway = "gateway";
    public const string Manager = "manager";
    /// <summary>Unauthenticated loopback development. Foreground only, never a service.</summary>
    public const string Local = "local";

    public required string Role { get; init; }
    public string ServiceName { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public required string Executable { get; init; }
    public required int Port { get; init; }
    public string HealthPath { get; init; } = "";
    public int ExpectedStatus { get; init; }
    public required string DataDirectory { get; init; }
    /// <summary>The desktop program that the manager starts. Null for other roles.</summary>
    public string? BackendPath { get; init; }

    public string ConfigFile => Path.Combine(DataDirectory, "service.env");
    public string LogDirectory => Path.Combine(DataDirectory, "logs");
    public string HealthUrl => $"http://127.0.0.1:{Port}{HealthPath}";

    public static RoleContext Create(SetupHost host, string role, bool forConsole = false) => role switch
    {
        Manager => new RoleContext
        {
            Role = role,
            ServiceName = "StreamioSessionManager",
            DisplayName = "Streamio Session Manager",
            Executable = host.InRoot("streamio-session-manager.exe"),
            Port = Core.Port.Parse(host.Variable("SESSION_MANAGER_PORT")),
            HealthPath = "/api/sessions",
            ExpectedStatus = 401,
            BackendPath = host.InRoot("streamio.exe"),
            DataDirectory = Path.Combine(host.DataDirectory, role),
        },
        Gateway => new RoleContext
        {
            Role = role,
            ServiceName = "StreamioGateway",
            DisplayName = "Streamio Gateway",
            Executable = host.InRoot("streamio-gateway.exe"),
            Port = Core.Port.Parse(host.Variable("GATEWAY_PORT")),
            HealthPath = "/healthz",
            ExpectedStatus = 200,
            DataDirectory = Path.Combine(host.DataDirectory, role),
        },
        Local when forConsole => new RoleContext
        {
            Role = role,
            Executable = host.InRoot("streamio.exe"),
            Port = Core.Port.Parse(host.Variable("STREAMIO_LOCAL_PORT")),
            DataDirectory = Path.Combine(host.DataDirectory, role),
        },
        _ => throw new SetupException("Local desktop mode is console-only."),
    };

    /// <summary>Variables for a program of this role that is started directly instead of by NSSM.</summary>
    internal Dictionary<string, string?> ChildEnvironment()
    {
        var variables = new Dictionary<string, string?> { ["STREAMIO_CONFIG_FILE"] = ConfigFile };
        if (BackendPath is not null) variables["BACKEND_PATH"] = BackendPath;
        return variables;
    }

    /// <summary>The service environment. Only paths and ports, never a value from service.env.</summary>
    internal string[] ServiceEnvironment() => BackendPath is not null
        ? [$"STREAMIO_CONFIG_FILE={ConfigFile}", $"SESSION_MANAGER_PORT={Port}", $"BACKEND_PATH={BackendPath}"]
        : [$"STREAMIO_CONFIG_FILE={ConfigFile}", $"GATEWAY_PORT={Port}"];
}
