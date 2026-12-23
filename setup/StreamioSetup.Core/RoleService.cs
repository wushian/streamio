using System.Security.AccessControl;

namespace StreamioSetup.Core;

/// <summary>Installs and controls the Windows service of one role through NSSM.</summary>
public sealed class RoleService(SetupHost host, RoleContext role)
{
    private readonly PathGuard guard = new(host.FileSecurity, host.User);
    private readonly string nssm = host.InRoot("nssm.exe");

    private string Name => role.ServiceName;

    public ServiceState GetState()
    {
        var state = host.Services.Query(Name).State;
        return state == ServiceState.Disabled ? ServiceState.Stopped : state;
    }

    public void AssertOwned()
    {
        if (!Matches(ReadText("Parameters", "Application"), role.Executable) || !Matches(ReadText(null, "ImagePath"), nssm))
            throw new SetupException($"Refusing to change {Name} from a different installation.");

        static bool Matches(string value, string path) => value.Trim('"').Equals(path, StringComparison.OrdinalIgnoreCase);
        string ReadText(string? subkey, string value) => host.Services.ReadRegistry(Name, subkey, value) as string ?? "";
    }

    /// <summary>Fails when service-config.cmd or the location changed since the installation.</summary>
    public void AssertInstalledSettings()
    {
        var installed = host.Services.ReadRegistry(Name, "Parameters", "AppEnvironmentExtra") as string[] ?? [];
        var order = StringComparer.OrdinalIgnoreCase;
        if (!installed.Order(order).SequenceEqual(role.ServiceEnvironment().Order(order), order))
            throw new SetupException($"Service settings changed. Run install-service.cmd {role.Role} to apply them.");
    }

    /// <summary>Creates the private directories and a settings template. Never replaces a site file.</summary>
    public void Initialize()
    {
        foreach (var folder in new[] { host.DataDirectory, role.DataDirectory })
        {
            if (!Path.Exists(folder))
            {
                Directory.CreateDirectory(folder);
                // New ProgramData subdirectories may inherit create-file rights for ordinary users.
                guard.Restrict(folder, newDirectory: true);
            }
            guard.AssertPrivate(folder);
        }
        if (Path.Exists(role.ConfigFile))
        {
            host.Write($"Keeping {role.ConfigFile}");
            return;
        }
        guard.Restrict(role.DataDirectory);
        var content = File.ReadAllText(host.InRoot($"{role.Role}.env.example"))
            .Replace("127.0.0.1:8080", $"127.0.0.1:{host.Variable("GATEWAY_PORT")}")
            .Replace("127.0.0.1:9100", $"127.0.0.1:{host.Variable("SESSION_MANAGER_PORT")}")
            .Replace("HOST_ID=", $"HOST_ID={Guid.NewGuid()}");
        File.WriteAllText(role.ConfigFile, content);
        host.Write($"Fill in {role.ConfigFile} then run install-service.cmd {role.Role}");
    }

    /// <summary>Lets the program validate the installed service.env and print its own message.</summary>
    public void ConfirmConfiguration()
    {
        if (!File.Exists(role.ConfigFile))
            throw new SetupException($"Missing {role.ConfigFile}. Run service-control.cmd init {role.Role} and fill in the site settings.");
        var result = host.Processes.Run(new ProcessRequest(role.Executable, "--check-config")
        {
            WorkingDirectory = host.Root,
            Environment = role.ChildEnvironment(),
        });
        if (result.ExitCode != 0) throw new SetupException("Configuration check failed. The service was not changed.");
    }

    public void Install()
    {
        guard.AssertPrivate(host.Root);
        foreach (var path in new[] { role.Executable, nssm, host.DataDirectory, role.DataDirectory, role.ConfigFile })
            guard.AssertPrivate(path);
        if (role.BackendPath is not null) guard.AssertPrivate(role.BackendPath);
        ConfirmConfiguration();
        Directory.CreateDirectory(role.LogDirectory);
        guard.AssertPrivate(role.LogDirectory);
        Remove();
        Nssm("install", Name, role.Executable);
        Nssm("set", Name, "Start", "SERVICE_DEMAND_START");
        // Give the gateway a dedicated virtual account. Only the WTS manager needs LocalSystem.
        string? account = null;
        if (role.Role == RoleContext.Gateway)
        {
            account = $@"NT SERVICE\{Name}";
            if (host.Run(host.InSystem("sc.exe"), ProcessOutput.Discard, "config", Name, "obj=", account).ExitCode != 0)
                throw new SetupException("Could not assign the gateway virtual account.");
        }
        guard.Restrict(role.DataDirectory, account, FileSystemRights.ReadAndExecute);
        guard.Restrict(role.ConfigFile, account, FileSystemRights.Read);
        guard.Restrict(role.LogDirectory, account, FileSystemRights.Modify);
        foreach (var (key, value) in new (string, string)[]
        {
            ("Application", role.Executable),
            ("AppDirectory", host.Root),
            ("DisplayName", role.DisplayName),
            ("Description", $"Streamio ({role.Role}) - {role.DisplayName}"),
            ("AppStdout", Path.Combine(role.LogDirectory, "service-stdout.log")),
            ("AppStderr", Path.Combine(role.LogDirectory, "service-stderr.log")),
            ("AppRotateFiles", "1"),
            ("AppRotateOnline", "1"),
            ("AppRotateSeconds", "86400"),
            ("AppRotateBytes", "10485760"),
            ("AppStopMethodConsole", "15000"),
            ("AppStopMethodWindow", "5000"),
            ("AppStopMethodThreads", "5000"),
            ("AppRestartDelay", "5000"),
            ("AppThrottle", "10000"),
        }) Nssm("set", Name, key, value);
        Nssm("set", Name, "AppExit", "Default", "Restart");
        Nssm(["set", Name, "AppEnvironmentExtra", .. role.ServiceEnvironment()]);
        Nssm("set", Name, "Start", "SERVICE_DELAYED_AUTO_START");
        host.Write($"Installed {Name}. Logs in {role.LogDirectory}");
    }

    public void Remove()
    {
        if (GetState() == ServiceState.Missing) return;
        AssertOwned();
        StopIfNeeded();
        host.Clock.Sleep(TimeSpan.FromSeconds(3));
        Nssm("remove", Name, "confirm");
        for (var attempt = 0; attempt < 10; attempt++)
        {
            host.Clock.Sleep(TimeSpan.FromSeconds(1));
            if (GetState() == ServiceState.Missing) return;
        }
        throw new SetupException($"Close services.msc and retry. {Name} is still marked for deletion.");
    }

    public void StopIfNeeded()
    {
        if (GetState() != ServiceState.Stopped) Nssm("stop", Name);
    }

    public void Start()
    {
        if (GetState() != ServiceState.Running)
        {
            Listeners.AssertPortFree(host, role.Port);
            Nssm("start", Name);
        }
        ConfirmHealth();
    }

    /// <summary>Requires a stable child of this NSSM instance and an application response.</summary>
    public void ConfirmHealth()
    {
        host.Clock.Sleep(TimeSpan.FromSeconds(6));
        var last = 0;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var child = FindHealthyChild();
            if (child != 0 && child == last)
            {
                host.Write($"{Name} running, PID {last}, {role.HealthUrl} HTTP {role.ExpectedStatus}");
                return;
            }
            last = child;
            host.Clock.Sleep(TimeSpan.FromSeconds(2));
        }
        throw new SetupException($"{Name} is not healthy on TCP {role.Port}. " +
            $"Check {Path.Combine(role.LogDirectory, "service-stderr.log")} and service-stdout.log.");
    }

    private int FindHealthyChild()
    {
        var service = host.Services.Query(Name);
        var owners = Listeners.FindOwners(host, role.Port);
        if (service.State != ServiceState.Running || owners.Count != 1) return 0;
        var child = host.ProcessCatalog.Find(owners[0]);
        return child is not null && child.ParentId == service.ProcessId &&
            role.Executable.Equals(child.ExecutablePath, StringComparison.OrdinalIgnoreCase) && Responds() ? owners[0] : 0;
    }

    internal bool Responds() => host.Network.GetHttpStatus(role.HealthUrl) == role.ExpectedStatus;

    /// <summary>Installs, repairs or starts the service only as far as needed.</summary>
    public void Sync()
    {
        var state = GetState();
        if (state is ServiceState.Missing or ServiceState.Stopped) Listeners.AssertPortFree(host, role.Port);
        if (state != ServiceState.Missing) AssertOwned();
        if (state == ServiceState.Missing || HasDrift())
        {
            Install();
            Start();
            return;
        }
        if (state == ServiceState.Running)
        {
            try
            {
                ConfirmHealth();
                host.Write($"{Name} already running");
                return;
            }
            catch (Exception) { host.Write($"{Name} is running but not healthy. Restarting once."); }
        }
        StopIfNeeded();
        Start();
    }

    private bool HasDrift()
    {
        try
        {
            AssertInstalledSettings();
            return false;
        }
        catch (Exception) { return true; }
    }

    public void ShowLogs(int count)
    {
        foreach (var file in new[] { "service-stderr.log", "service-stdout.log" })
        {
            var path = Path.Combine(role.LogDirectory, file);
            host.Write(path);
            if (!File.Exists(path)) continue;
            foreach (var line in LogTail.Read(path, count)) host.Write(line);
        }
    }

    public void ShowStatus() => host.Write($"{Name} - {GetState()} - TCP {role.Port} - {role.LogDirectory}");

    private void Nssm(params string[] arguments)
    {
        var code = host.Run(nssm, ProcessOutput.Discard, arguments).ExitCode;
        if (code != 0) throw new SetupException($"NSSM {arguments[0]} {arguments.ElementAtOrDefault(2)} failed with exit code {code}.");
    }
}
