namespace StreamioSetup.Core;

/// <summary>The command line behind the .cmd entry points. The first argument is the operation.</summary>
public sealed class SetupCommand(SetupHost host, string version)
{
    private const int PendingConfiguration = 2;

    internal NssmPackage Nssm { get; init; } = new(host.Network);

    public int Run(params IReadOnlyList<string> arguments)
    {
        try { return Dispatch(new Queue<string>(arguments)); }
        catch (Exception error)
        {
            host.Write($"[ERROR] {error.Message}");
            return 1;
        }
    }

    private int Dispatch(Queue<string> arguments)
    {
        var action = Next(arguments).ToLowerInvariant();
        switch (action)
        {
            case "--version":
                host.Write($"streamio-setup {version}");
                return 0;
            case "nssm": return EnsureNssm(arguments);
            case "up" or "elevate": return RunEntryPoint(action == "elevate", arguments);
            case "control":
                action = arguments.Count > 0 ? Next(arguments).ToLowerInvariant() : "status";
                if (action is not ("status" or "logs" or "start" or "stop" or "restart" or "init" or "check"))
                    throw new SetupException("Usage: service-control.cmd status|logs|start|stop|restart|init|check [gateway|manager]");
                break;
            case "install" or "uninstall" or "firewall" or "unfirewall" or "console": break;
            default: throw new SetupException("Unsupported operation.");
        }
        var name = arguments.TryPeek(out var first) && IsRole(first) ? Next(arguments).ToLowerInvariant() : RoleContext.Gateway;
        if (action == "firewall") return AllowClients(name, [.. arguments]);
        if (action == "console") return RunConsole(RoleContext.Create(host, name, forConsole: true), [.. arguments]);
        if (arguments.Count > 0) throw new SetupException("Choose gateway or manager.");
        if (action == "unfirewall")
        {
            new Firewall(host).Remove(name);
            return 0;
        }
        ControlService(action, RoleContext.Create(host, name));
        return 0;
    }

    private static string Next(Queue<string> arguments) => arguments.TryDequeue(out var value) ? value : "";

    private static bool NextIs(Queue<string> arguments, string word)
    {
        if (!arguments.TryPeek(out var value) || !Same(value, word)) return false;
        arguments.Dequeue();
        return true;
    }

    private static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);

    private static bool IsRole(string value) =>
        Same(value, RoleContext.Gateway) || Same(value, RoleContext.Manager) || Same(value, RoleContext.Local);

    private int EnsureNssm(Queue<string> arguments)
    {
        const string usage = "Usage: streamio-setup.exe nssm [--directory <dir>] [--source <file>]";
        var directory = host.Root;
        string? source = null;
        while (arguments.Count > 0)
        {
            var option = Next(arguments);
            var value = Next(arguments);
            if (value.Length == 0) throw new SetupException(usage);
            if (option == "--directory") directory = Path.GetFullPath(value);
            else if (option == "--source") source = Path.GetFullPath(value);
            else throw new SetupException(usage);
        }
        VerifyNssm(directory, source);
        return 0;
    }

    private void VerifyNssm(string directory, string? source = null)
    {
        Nssm.Ensure(directory, source);
        host.Write(NssmPackage.Verified);
    }

    private int AllowClients(string role, IReadOnlyList<string> values)
    {
        if (values.Count > 2) throw new SetupException("Usage: add-firewall-rule.cmd [port] [clients] or manager gateway-ip [port]");
        var manager = role == RoleContext.Manager;
        var remote = values.ElementAtOrDefault(manager ? 0 : 1) ?? (manager ? "" : host.Variable("STREAMIO_CLIENTS"));
        var port = values.ElementAtOrDefault(manager ? 1 : 0) ?? host.Variable(manager ? "SESSION_MANAGER_PORT" : "GATEWAY_PORT");
        new Firewall(host).Allow(role, remote, port);
        return 0;
    }

    private void ControlService(string action, RoleContext role)
    {
        var service = new RoleService(host, role);
        switch (action)
        {
            case "init":
                host.AssertAdministrator();
                service.Initialize();
                return;
            case "status":
                service.ShowStatus();
                return;
            case "logs":
                service.ShowLogs(60);
                return;
            case "check":
                service.ConfirmConfiguration();
                return;
        }
        host.AssertAdministrator();
        if (!File.Exists(host.InRoot("nssm.exe"))) throw new SetupException("Missing nssm.exe. Run get-nssm.cmd first.");
        VerifyNssm(host.Root);
        switch (action)
        {
            case "uninstall":
                service.Remove();
                new Firewall(host).Remove(role.Role);
                host.Write($"Removed {role.ServiceName}. Kept application, settings and logs.");
                return;
            case "install":
                service.Install();
                service.Start();
                return;
        }
        service.AssertOwned();
        if (action != "stop")
        {
            service.ConfirmConfiguration();
            service.AssertInstalledSettings();
        }
        if (action != "start") service.StopIfNeeded();
        if (action != "stop") service.Start();
    }

    private int RunConsole(RoleContext role, IReadOnlyList<string> arguments)
    {
        if (!File.Exists(role.Executable)) throw new SetupException($"Missing {role.Executable}");
        var environment = role.ChildEnvironment();
        if (arguments.Count == 0 || !Same(arguments[0], "--version"))
        {
            if (role.Role == RoleContext.Local)
            {
                string[] managed = ["OWNER_SUB", "SESSION_ID", "BACKEND_TOKEN_SECRET"];
                if (managed.Any(name => host.Variable(name).Length > 0) ||
                    host.Services.Query("StreamioSessionManager").State != ServiceState.Missing)
                    throw new SetupException("Refusing local development mode in a managed environment.");
                environment["STREAMIO_DEV_NO_AUTH"] = "1";
                environment["PORT"] = role.Port.ToString();
                host.Write("Local development only. Unauthenticated loopback access.");
            }
            else
            {
                var service = new RoleService(host, role);
                var state = service.GetState();
                if (state is not (ServiceState.Stopped or ServiceState.Missing))
                    throw new SetupException($"{role.ServiceName} is not stopped ({state}).");
                service.ConfirmConfiguration();
            }
            Listeners.AssertPortFree(host, role.Port);
            host.Write($"Foreground as {host.User.Name} - http://127.0.0.1:{role.Port}/ - Ctrl+C to stop");
        }
        var code = host.Processes.Run(new ProcessRequest(role.Executable, arguments)
        {
            WorkingDirectory = host.Root,
            Environment = environment,
            Foreground = true,
        }).ExitCode;
        host.Write($"Application exited with code {code}");
        return code;
    }

    // ---- start-streamio.cmd ----

    private int RunEntryPoint(bool elevate, Queue<string> arguments)
    {
        var check = NextIs(arguments, "check");
        var json = check && NextIs(arguments, "json");
        // Reject bad arguments before elevation or any change.
        var roles = GetRequestedRoles([.. arguments]);
        if (elevate)
        {
            // Pass only these fixed words to the elevated process.
            List<string> tokens = [];
            if (check) tokens.Add("check");
            if (json) tokens.Add("json");
            tokens.AddRange(roles);
            return host.Processes.RunElevated(host.InSystem("cmd.exe"),
                $"/d /c \"\"{host.InRoot("start-streamio.cmd")}\" {string.Join(' ', tokens)}\"");
        }
        host.AssertAdministrator();
        return check ? ShowReport(roles, json) : SetUp(roles);
    }

    private IReadOnlyList<string> GetRequestedRoles(IReadOnlyList<string> names)
    {
        var usage = "Usage: start-streamio.cmd [check [json]] [gateway] [manager]";
        if (names.Count == 0 && host.Variable("STREAMIO_ROLES") is { Length: > 0 } configured)
        {
            names = configured.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            usage += ". Check STREAMIO_ROLES in service-config.cmd.";
        }
        string[] all = [RoleContext.Gateway, RoleContext.Manager];
        if (names.Count == 0) return all;
        var requested = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (requested.Count != names.Count || requested.Except(all, StringComparer.OrdinalIgnoreCase).Any()) throw new SetupException(usage);
        return all.Where(requested.Contains).ToList();
    }

    private int ShowReport(IReadOnlyList<string> roles, bool json)
    {
        var report = new Readiness(host) { Nssm = Nssm }.GetReport(roles);
        var failed = false;
        foreach (var (scope, checks) in report.Roles.Select(role => (role.Role, role.Checks)).Prepend(("host", report.Checks)))
        {
            foreach (var check in checks)
            {
                host.Write($"[{check.State}] {scope} {check.Id} - {check.Text}");
                failed |= check.State == "fail";
            }
        }
        // Callers parse the last line.
        if (json) host.Write(report.ToLine());
        return failed ? 1 : 0;
    }

    private int SetUp(IReadOnlyList<string> names)
    {
        VerifyNssm(host.Root);
        var readiness = new Readiness(host) { Nssm = Nssm };
        var roles = new List<RoleContext>();
        var pending = new List<string>();
        foreach (var name in names)
        {
            var role = RoleContext.Create(host, name);
            roles.Add(role);
            foreach (var check in (ReadinessCheck[])[readiness.CheckInstallPath(), Readiness.CheckFiles(role), .. readiness.CheckRuntime(role)])
                if (check.State == "fail") throw new SetupException(check.Text);
            var service = new RoleService(host, role);
            if (!File.Exists(role.ConfigFile))
            {
                service.Initialize();
                pending.Add(role.ConfigFile);
                continue;
            }
            try { service.ConfirmConfiguration(); }
            catch (Exception error)
            {
                host.Write(error.Message);
                pending.Add(role.ConfigFile);
            }
        }
        if (pending.Count > 0)
        {
            host.Write("[ACTION REQUIRED] Edit these files (streamio-ui.cmd or an elevated editor), then run start-streamio.cmd again:");
            foreach (var file in pending) host.Write($"  {file}");
            return PendingConfiguration;
        }
        new DependencyServices(host).Start();
        foreach (var role in roles)
        {
            foreach (var check in readiness.CheckDependencies(role))
            {
                if (check.State == "fail") throw new SetupException(check.Text);
                if (check.State == "warn") host.Write($"[warn] {check.Text}");
            }
            var service = new RoleService(host, role);
            try { service.Sync(); }
            catch (Exception)
            {
                // An unreadable log must not hide the actual error.
                try { service.ShowLogs(20); }
                catch (Exception error) { host.Write(error.Message); }
                throw;
            }
        }
        foreach (var role in roles)
        {
            new RoleService(host, role).ShowStatus();
            var check = readiness.CheckFirewall(role);
            host.Write($"[{check.State}] firewall - {check.Text}");
        }
        host.Write("A running service keeps its old settings after service.env changes. Apply them with service-control.cmd restart gateway|manager.");
        return 0;
    }
}
