using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using StreamioSetup.Core;

namespace StreamioSetup.Tests;

/// <summary>
/// A machine in memory with a real installation directory in %TEMP%. Every program call is recorded as
/// "name &lt;argument&gt; &lt;argument&gt;" in <see cref="Calls"/>, and nothing outside the directory changes.
/// </summary>
internal sealed class FakeMachine : IDisposable, IProcessRunner, IServiceCatalog, IProcessCatalog, IFileSecurity, INetwork, ICurrentUser, IClock
{
    public const string UserSid = "S-1-5-21-9-9-9-1001";
    private static readonly byte[] NssmContent = "pinned nssm"u8.ToArray();
    private static readonly NssmPackage.Pins Pins = new(Convert.ToHexString(SHA256.HashData(NssmContent)), new string('0', 64));

    private sealed class Service
    {
        public ServiceState State = ServiceState.Stopped;
        public string Application = "", ImagePath = "";
        public string[] Settings = [];
        public int ProcessId, ChildId;
        public int Port => int.Parse(Settings.Single(line => Regex.IsMatch(line, "^(GATEWAY|SESSION_MANAGER)_PORT=")).Split('=')[1]);
    }

    private readonly Dictionary<string, Service> services = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, ProcessDetails> processes = [];
    private readonly Dictionary<int, int> listeners = [];
    private int nextId = 1000;

    public FakeMachine()
    {
        // The name exercises quoting: spaces, an exclamation mark and parentheses.
        Lab = Path.Combine(Path.GetTempPath(), $"Streamio test ! ({Guid.NewGuid()})");
        Root = Path.Combine(Lab, "app");
        Data = Path.Combine(Lab, "site");
        Directory.CreateDirectory(Path.Combine(Root, @"lib\gstreamer-1.0"));
        foreach (var name in new[] { "streamio", "streamio-gateway", "streamio-session-manager" }) File.WriteAllText(InRoot($"{name}.exe"), "");
        foreach (var role in new[] { "gateway", "manager" })
            File.Copy(Path.Combine(Repository.DeployDirectory, $"{role}.env.example"), InRoot($"{role}.env.example"));
        File.WriteAllBytes(InRoot("nssm.exe"), NssmContent);
        Variables = new(StringComparer.OrdinalIgnoreCase)
        {
            ["STREAMIO_DATA"] = Data, ["GATEWAY_PORT"] = "18080", ["SESSION_MANAGER_PORT"] = "19100", ["STREAMIO_LOCAL_PORT"] = "18123",
            ["STREAMIO_CLIENTS"] = "LocalSubnet", ["STREAMIO_ROLES"] = "gateway manager", ["STREAMIO_DEPENDENCY_SERVICES"] = "",
        };
    }

    public string Lab { get; }
    public string Root { get; }
    public string Data { get; }
    public Dictionary<string, string?> Variables { get; }
    public List<string> Calls { get; } = [];
    public List<ProcessRequest> Requests { get; } = [];
    public List<string> Restricted { get; } = [];
    public HashSet<string> FirewallRules { get; } = [];
    public Dictionary<string, PathSecurity> Security { get; } = new(StringComparer.OrdinalIgnoreCase);
    public TimeSpan Slept { get; private set; }
    public bool Healthy { get; set; } = true;
    public bool DependenciesReachable { get; set; } = true;
    public bool ConfigurationValid { get; set; } = true;
    public bool IsAdministrator { get; set; } = true;
    public string Name => @"HOST\admin";
    public string Sid => UserSid;
    /// <summary>Output of the last <see cref="Run(string[])"/>.</summary>
    public string Output { get; private set; } = "";
    public string CallLog => string.Join('\n', Calls);

    public string InRoot(string file) => Path.Combine(Root, file);
    public string ConfigFile(string role) => Path.Combine(Data, role, "service.env");

    public SetupHost CreateHost(TextWriter? output = null) => new()
    {
        Root = Root, SystemDirectory = @"C:\Windows\System32", GetVariable = name => Variables.GetValueOrDefault(name),
        Output = output ?? TextWriter.Null, Processes = this, Services = this, ProcessCatalog = this, FileSecurity = this,
        Network = this, User = this, Clock = this,
    };

    public int Run(params string[] arguments)
    {
        var output = new StringWriter();
        var host = CreateHost(output);
        var code = new SetupCommand(host, "1.2.3") { Nssm = new NssmPackage(this, Pins) }.Run(arguments);
        Output = output.ToString();
        return code;
    }

    /// <summary>Installs a service as this program does, without recording the calls.</summary>
    public void AddService(string role, ServiceState state)
    {
        var context = RoleContext.Create(CreateHost(), role);
        RemoveService(context.ServiceName);
        var service = new Service { Application = context.Executable, ImagePath = InRoot("nssm.exe"), Settings = context.ServiceEnvironment() };
        services[context.ServiceName] = service;
        if (state == ServiceState.Running) Start(service);
        else service.State = state;
    }

    public void AddOtherService(string name, ServiceState state) => services[name] = new Service { State = state };

    public void SetInstalledSettings(string name, params string[] settings) => services[name].Settings = settings;

    public void SetApplication(string name, string path) => services[name].Application = path;

    public int Occupy(int port)
    {
        var id = nextId++;
        processes[id] = new ProcessDetails("other", @"C:\other.exe", 4);
        listeners[port] = id;
        return id;
    }

    /// <summary>Creates both service.env files, with a secret that must never leave them.</summary>
    public void AddConfiguration()
    {
        foreach (var role in new[] { "gateway", "manager" })
        {
            Directory.CreateDirectory(Path.Combine(Data, role));
            var text = File.ReadAllText(InRoot($"{role}.env.example")).Replace("127.0.0.1:8080", "127.0.0.1:18080")
                .Replace("VDI_SECRET=", "VDI_SECRET=secret-pass-vdi")
                .Replace("DATABASE_URL=", "DATABASE_URL=postgres://user:secret-pass@db.example.invalid:5433/test");
            File.WriteAllText(ConfigFile(role), text);
        }
    }

    public ServiceState StateOf(string name) => services.TryGetValue(name, out var service) ? service.State : ServiceState.Missing;

    private void Start(Service service)
    {
        service.State = ServiceState.Running;
        service.ProcessId = nextId++;
        service.ChildId = nextId++;
        processes[service.ChildId] = new ProcessDetails("role", service.Application, service.ProcessId);
        listeners[service.Port] = service.ChildId;
    }

    private void Stop(Service service)
    {
        foreach (var port in listeners.Where(item => item.Value == service.ChildId).Select(item => item.Key).ToList()) listeners.Remove(port);
        service.State = ServiceState.Stopped;
        service.ProcessId = 0;
    }

    private void RemoveService(string name)
    {
        if (services.Remove(name, out var service)) Stop(service);
    }

    ProcessResult IProcessRunner.Run(ProcessRequest request)
    {
        Requests.Add(request);
        var program = Path.GetFileNameWithoutExtension(request.FileName);
        var arguments = request.Arguments.ToArray();
        Calls.Add($"{program} <{string.Join("> <", arguments)}>");
        IReadOnlyList<string> lines = [];
        var code = program switch
        {
            "nssm" => RunNssm(arguments),
            "netsh" => RunNetsh(arguments),
            "sc" => RunSc(arguments),
            "netstat" => 0,
            _ => arguments is ["--check-config"] ? (ConfigurationValid ? 0 : 1) : arguments.Contains("--fail") ? 17 : 0,
        };
        if (program == "netstat")
            lines = [.. listeners.Select(item => $"  TCP    0.0.0.0:{item.Key}    0.0.0.0:0    LISTENING    {item.Value}")];
        else if (request.Output == ProcessOutput.Capture) lines = [code == 0 ? "configuration OK" : "Missing JWT_SECRET"];
        return new ProcessResult(code, lines);
    }

    private int RunNssm(string[] arguments)
    {
        var name = arguments[1];
        switch (arguments[0])
        {
            case "install": services.Add(name, new Service { ImagePath = InRoot("nssm.exe") }); break;
            case "remove": RemoveService(name); break;
            case "start": Start(services[name]); break;
            case "stop": Stop(services[name]); break;
            case "set" when arguments[2] == "Application": services[name].Application = arguments[3]; break;
            case "set" when arguments[2] == "AppEnvironmentExtra": services[name].Settings = arguments[3..]; break;
            case "set": break;
            default: throw new InvalidOperationException(arguments[0]);
        }
        return 0;
    }

    private int RunNetsh(string[] arguments)
    {
        var name = arguments[4]["name=".Length..];
        return arguments[2] switch
        {
            "show" => FirewallRules.Contains(name) ? 0 : 1,
            "add" => FirewallRules.Add(name) ? 0 : 1,
            "delete" => FirewallRules.Remove(name) ? 0 : 1,
            _ => throw new InvalidOperationException(arguments[2]),
        };
    }

    private int RunSc(string[] arguments)
    {
        if (arguments[0] == "start") services[arguments[1]].State = ServiceState.Running;
        return 0;
    }

    int IProcessRunner.RunElevated(string fileName, string commandLine)
    {
        Calls.Add($"elevated {fileName} {commandLine}");
        return 2;
    }

    ServiceStatus IServiceCatalog.Query(string name) =>
        services.TryGetValue(name, out var service) ? new(service.State, service.ProcessId) : new(ServiceState.Missing, 0);

    object? IServiceCatalog.ReadRegistry(string service, string? subkey, string value) => (subkey, value) switch
    {
        ("Parameters", "Application") => services[service].Application,
        ("Parameters", "AppEnvironmentExtra") => services[service].Settings,
        (null, "ImagePath") => $"\"{services[service].ImagePath}\"",
        _ => throw new InvalidOperationException(value),
    };

    ProcessDetails? IProcessCatalog.Find(int processId) => processes.GetValueOrDefault(processId);

    PathSecurity IFileSecurity.Read(string path) => Security.GetValueOrDefault(path) ?? new PathSecurity(false, "S-1-5-32-544", []);

    string IFileSecurity.ReadSddl(string path) => "O:BAG:BAD:P(A;;FA;;;SY)";

    void IFileSecurity.Restrict(string path, string? account, FileSystemRights rights) =>
        Restricted.Add($"{Path.GetRelativePath(Lab, path)} {account ?? "-"} {(account is null ? "-" : rights)}");

    bool INetwork.CanConnect(string host, int port) => DependenciesReachable;

    int? INetwork.GetHttpStatus(string url) => !Healthy ? null : url.EndsWith("/healthz") ? 200 : 401;

    byte[] INetwork.Download(string url, TimeSpan timeout)
    {
        Calls.Add($"download <{url}> <{timeout.TotalSeconds}>");
        return "not the archive"u8.ToArray();
    }

    void IClock.Sleep(TimeSpan duration) => Slept += duration;

    public void Dispose() => Directory.Delete(Lab, recursive: true);
}

internal static class Repository
{
    public static string Root { get; } = FindRoot();
    public static string DeployDirectory => Path.Combine(Root, @"deploy\windows");

    private static string FindRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Cargo.toml"))) folder = folder.Parent;
        return folder?.FullName ?? throw new InvalidOperationException("Run the tests from a repository checkout.");
    }
}
