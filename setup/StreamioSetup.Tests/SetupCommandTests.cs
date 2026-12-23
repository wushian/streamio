using System.Security.AccessControl;
using System.Text.RegularExpressions;
using StreamioSetup.Core;

namespace StreamioSetup.Tests;

public sealed class SetupCommandTests : IDisposable
{
    private static readonly string[] Changes = ["nssm <install>", "nssm <start>", "nssm <stop>", "nssm <remove>", "nssm <set>"];
    private readonly FakeMachine machine = new();

    public void Dispose() => machine.Dispose();

    private void Expect(int code, string pattern, params string[] arguments)
    {
        var actual = machine.Run(arguments);
        Assert.True(actual == code && Regex.IsMatch(machine.Output, pattern, RegexOptions.IgnoreCase),
            $"{string.Join(' ', arguments)} expected {code} and {pattern}, received {actual} {machine.Output}");
        Assert.DoesNotContain("secret-pass", machine.Output);
        Assert.DoesNotMatch("JWT_SECRET|VDI_SECRET|WINDOWS_USERS|OIDC_CLIENT_SECRET|DATABASE_URL|secret-pass", machine.CallLog);
    }

    /// <summary>Runs one case from a clean call log. Present must appear in this order. Absent must not appear.</summary>
    private void ExpectCalls(int code, string pattern, string[] arguments, string[] present, string[] absent)
    {
        machine.Calls.Clear();
        Expect(code, pattern, arguments);
        var from = 0;
        foreach (var text in present)
        {
            var at = machine.CallLog.IndexOf(text, from, StringComparison.Ordinal);
            Assert.True(at >= 0, $"Did not call {text} in order. {machine.CallLog}");
            from = at + text.Length;
        }
        foreach (var text in absent) Assert.DoesNotContain(text, machine.CallLog);
    }

    // ---- arguments ----

    [Theory]
    [InlineData("Invalid port", "firewall", "abc")]
    [InlineData("Invalid port", "firewall", "0")]
    [InlineData("Invalid port", "firewall", "65536")]
    [InlineData("gateway IPv4", "firewall", "manager", "any")]
    [InlineData("gateway IPv4", "firewall", "manager")]
    [InlineData("gateway IPv4", "firewall", "manager", "192.0.2.0/24")]
    [InlineData("gateway IPv4", "firewall", "8080", "0.0.0.0/0")]
    [InlineData("private", "firewall", "19100")]
    [InlineData("private", "firewall", "9001")]
    [InlineData("Expected gateway or manager", "firewall", "local")]
    [InlineData("Usage: add-firewall-rule.cmd", "firewall", "1", "2", "3")]
    [InlineData("console-only", "install", "local")]
    [InlineData(@"start-streamio.cmd \[check", "up", "local")]
    [InlineData(@"start-streamio.cmd \[check", "up", "gateway", "bogus")]
    [InlineData(@"start-streamio.cmd \[check", "up", "gateway", "gateway")]
    [InlineData(@"start-streamio.cmd \[check", "up", "check", "json", "local")]
    [InlineData(@"start-streamio.cmd \[check", "elevate", "json")]
    [InlineData("Usage: service-control.cmd", "control", "bogus")]
    [InlineData("Choose gateway or manager", "control", "status", "gateway", "extra")]
    [InlineData("Unsupported operation", "bogus")]
    [InlineData("Usage: streamio-setup.exe nssm", "nssm", "--force")]
    public void Bad_arguments_change_nothing(string pattern, params string[] arguments)
    {
        Expect(1, @"^\[ERROR\] .*" + pattern, arguments);
        Assert.Empty(machine.Calls);
    }

    [Theory]
    [InlineData("up")]
    [InlineData("up", "check")]
    [InlineData("install", "gateway")]
    [InlineData("uninstall", "manager")]
    [InlineData("control", "init", "manager")]
    [InlineData("control", "start")]
    [InlineData("control", "stop")]
    [InlineData("control", "restart")]
    [InlineData("firewall", "8080")]
    [InlineData("unfirewall")]
    public void Administrative_operations_need_elevation(params string[] arguments)
    {
        machine.IsAdministrator = false;
        Expect(1, "Please re-run this command as Administrator", arguments);
        Assert.Empty(machine.Calls);
        Assert.False(Directory.Exists(machine.Data));
    }

    [Fact]
    public void Version_and_read_only_operations_work_without_elevation()
    {
        machine.AddConfiguration();
        machine.AddService("manager", ServiceState.Running);
        machine.IsAdministrator = false;
        Expect(0, @"^streamio-setup 1\.2\.3\r?\n\z", "--version");
        Expect(0, "Running", "control", "status", "manager");
        Expect(0, "StreamioGateway - Missing", "control");
        Expect(0, "service-stderr.log", "control", "logs", "gateway");
        Expect(0, "", "control", "check", "gateway");
        Expect(0, "Verified NSSM", "nssm");
    }

    [Fact]
    public void Elevation_passes_only_fixed_words()
    {
        machine.IsAdministrator = false;
        Expect(2, "", "elevate", "CHECK", "json", "manager", "GATEWAY");
        Expect(2, "", "elevate");
        var script = machine.InRoot("start-streamio.cmd");
        Assert.Equal(
        [
            $"elevated C:\\Windows\\System32\\cmd.exe /d /c \"\"{script}\" check json gateway manager\"",
            $"elevated C:\\Windows\\System32\\cmd.exe /d /c \"\"{script}\" gateway manager\"",
        ], machine.Calls);
    }

    // ---- individual steps ----

    [Fact]
    public void Init_creates_a_private_template_once()
    {
        Expect(0, "Fill in", "control", "init", "manager");
        var first = File.ReadAllBytes(machine.ConfigFile("manager"));
        var text = File.ReadAllText(machine.ConfigFile("manager"));
        Assert.Matches("(?m)^HOST_ID=[0-9a-f-]{36}\r?$", text);
        Assert.Contains("GATEWAY_URL=http://127.0.0.1:18080", text);
        Assert.Contains("SESSION_MANAGER_URL=http://127.0.0.1:19100", text);
        Assert.Equal(["site - -", @"site\manager - -", @"site\manager - -"], machine.Restricted);
        Expect(0, "Keeping", "control", "init", "manager");
        Assert.Equal(first, File.ReadAllBytes(machine.ConfigFile("manager")));
    }

    [Fact]
    public void Console_needs_a_stopped_service_and_keeps_arguments_and_exit_code()
    {
        machine.AddConfiguration();
        machine.AddService("gateway", ServiceState.StartPending);
        Expect(1, "not stopped", "console", "gateway");
        machine.AddService("manager", ServiceState.Disabled);
        ExpectCalls(17, @"Foreground as HOST\\admin[\s\S]*code 17", ["console", "manager", "--fail", "arg with spaces"],
            ["streamio-session-manager <--check-config>", "streamio-session-manager <--fail> <arg with spaces>"], []);
        var request = machine.Requests[^1];
        Assert.True(request.Foreground);
        Assert.Equal(machine.Root, request.WorkingDirectory);
        Assert.Equal(machine.ConfigFile("manager"), request.Environment["STREAMIO_CONFIG_FILE"]);
        Assert.Equal(machine.InRoot("streamio.exe"), request.Environment["BACKEND_PATH"]);
    }

    [Fact]
    public void Local_console_is_refused_in_a_managed_environment()
    {
        Expect(0, "Unauthenticated loopback", "console", "local");
        Assert.Equal("1", machine.Requests[^1].Environment["STREAMIO_DEV_NO_AUTH"]);
        Assert.Equal("18123", machine.Requests[^1].Environment["PORT"]);
        machine.Calls.Clear();
        foreach (var name in new[] { "OWNER_SUB", "SESSION_ID", "BACKEND_TOKEN_SECRET" })
        {
            machine.Variables[name] = "x";
            Expect(1, "Refusing local development mode", "console", "local");
            machine.Variables[name] = null;
        }
        machine.AddService("manager", ServiceState.Stopped);
        Expect(1, "Refusing local development mode", "console", "local");
        Assert.Empty(machine.Calls);
        Expect(0, "code 0", "console", "local", "--version");
    }

    [Fact]
    public void Local_console_reports_an_occupied_port()
    {
        var id = machine.Occupy(18123);
        ExpectCalls(1, $"TCP 18123 is in use by PID {id} other", ["console", "local"], [], ["streamio <"]);
    }

    [Fact]
    public void Gateway_installation_replaces_the_service()
    {
        machine.AddConfiguration();
        machine.AddService("gateway", ServiceState.Running);
        var exe = machine.InRoot("streamio-gateway.exe");
        ExpectCalls(0, "Installed StreamioGateway", ["install", "gateway"],
        [
            "streamio-gateway <--check-config>",
            "nssm <stop> <StreamioGateway>",
            "nssm <remove> <StreamioGateway> <confirm>",
            $"nssm <install> <StreamioGateway> <{exe}>",
            "nssm <set> <StreamioGateway> <Start> <SERVICE_DEMAND_START>",
            @"sc <config> <StreamioGateway> <obj=> <NT SERVICE\StreamioGateway>",
            $"nssm <set> <StreamioGateway> <Application> <{exe}>",
            $"nssm <set> <StreamioGateway> <AppDirectory> <{machine.Root}>",
            "nssm <set> <StreamioGateway> <DisplayName> <Streamio Gateway>",
            "nssm <set> <StreamioGateway> <Description> <Streamio (gateway) - Streamio Gateway>",
            @"<AppStdout> <", @"<AppStderr> <", "<AppRotateFiles> <1>", "<AppRotateOnline> <1>", "<AppRotateSeconds> <86400>",
            "<AppRotateBytes> <10485760>", "<AppStopMethodConsole> <15000>", "<AppStopMethodWindow> <5000>",
            "<AppStopMethodThreads> <5000>", "<AppRestartDelay> <5000>", "<AppThrottle> <10000>",
            "<AppExit> <Default> <Restart>",
            $"<AppEnvironmentExtra> <STREAMIO_CONFIG_FILE={machine.ConfigFile("gateway")}> <GATEWAY_PORT=18080>",
            "nssm <set> <StreamioGateway> <Start> <SERVICE_DELAYED_AUTO_START>",
            "nssm <start> <StreamioGateway>",
        ], ["StreamioSessionManager"]);
        Assert.Contains("http://127.0.0.1:18080/healthz HTTP 200", machine.Output);
        const string account = @"NT SERVICE\StreamioGateway";
        Assert.Equal([$@"site\gateway {account} {FileSystemRights.ReadAndExecute}", $@"site\gateway\service.env {account} {FileSystemRights.Read}",
            $@"site\gateway\logs {account} {FileSystemRights.Modify}"], machine.Restricted);
    }

    [Fact]
    public void Manager_installation_keeps_LocalSystem()
    {
        machine.AddConfiguration();
        ExpectCalls(0, "Installed StreamioSessionManager", ["install", "manager"],
        [
            "nssm <install> <StreamioSessionManager>",
            "nssm <set> <StreamioSessionManager> <AppExit> <Default> <Restart>",
            $"<AppEnvironmentExtra> <STREAMIO_CONFIG_FILE={machine.ConfigFile("manager")}> <SESSION_MANAGER_PORT=19100> <BACKEND_PATH={machine.InRoot("streamio.exe")}>",
            "nssm <start> <StreamioSessionManager>",
        ], ["sc <", "nssm <stop>", "nssm <remove>"]);
        Assert.All(machine.Restricted, entry => Assert.EndsWith(" - -", entry));
    }

    [Fact]
    public void Invalid_configuration_or_location_keeps_the_installed_service()
    {
        machine.AddConfiguration();
        machine.AddService("gateway", ServiceState.Running);
        machine.ConfigurationValid = false;
        ExpectCalls(1, "The service was not changed", ["install", "gateway"], [], Changes);
        machine.ConfigurationValid = true;
        machine.Security[machine.Root] = new PathSecurity(false, "S-1-5-32-544", [new(true, "S-1-5-32-545", FileSystemRights.WriteData)]);
        ExpectCalls(1, "Untrusted users have write access", ["install", "gateway"], [], Changes);
        Assert.Equal(ServiceState.Running, machine.StateOf("StreamioGateway"));
    }

    [Fact]
    public void Foreign_services_are_never_changed()
    {
        machine.AddConfiguration();
        machine.AddService("gateway", ServiceState.Running);
        machine.SetApplication("StreamioGateway", @"C:\Other\streamio-gateway.exe");
        foreach (var arguments in new[] { new[] { "install" }, ["uninstall"], ["control", "stop"], ["control", "restart"], ["up", "gateway"] })
            ExpectCalls(1, "Refusing to change StreamioGateway from a different installation", arguments, [], Changes);
    }

    [Fact]
    public void Uninstall_removes_service_and_rules_but_keeps_files()
    {
        machine.AddConfiguration();
        machine.AddService("manager", ServiceState.Running);
        machine.FirewallRules.Add("Streamio Session Manager TCP");
        ExpectCalls(0, "Removed StreamioSessionManager", ["uninstall", "manager"],
        [
            "nssm <stop> <StreamioSessionManager>", "nssm <remove> <StreamioSessionManager> <confirm>",
            "netsh <advfirewall> <firewall> <delete> <rule> <name=Streamio Session Manager TCP> <dir=in>",
        ], []);
        Assert.Empty(machine.FirewallRules);
        Assert.True(File.Exists(machine.ConfigFile("manager")));
    }

    [Fact]
    public void Control_starts_stops_and_restarts()
    {
        machine.AddConfiguration();
        machine.AddService("gateway", ServiceState.Stopped);
        ExpectCalls(0, "running, PID", ["control", "start", "gateway"], ["nssm <start>"], ["nssm <stop>"]);
        ExpectCalls(0, "running, PID", ["control", "restart", "gateway"], ["nssm <stop>", "nssm <start>"], []);
        ExpectCalls(0, "", ["control", "stop", "gateway"], ["nssm <stop>"], ["nssm <start>", "--check-config"]);
        ExpectCalls(0, "", ["control", "stop", "gateway"], [], Changes);
        machine.Variables["GATEWAY_PORT"] = "18081";
        ExpectCalls(1, "Service settings changed", ["control", "start", "gateway"], [], Changes);
    }

    [Fact]
    public void Occupied_port_prevents_every_start()
    {
        machine.AddConfiguration();
        machine.AddService("manager", ServiceState.Stopped);
        machine.Occupy(18080);
        machine.Occupy(19100);
        ExpectCalls(1, "in use by PID", ["install", "gateway"], ["nssm <install> <StreamioGateway>"], ["nssm <start>"]);
        ExpectCalls(1, "in use by PID", ["control", "start", "manager"], [], ["nssm <start>"]);
    }

    [Fact]
    public void Logs_show_the_last_lines()
    {
        var logs = Directory.CreateDirectory(Path.Combine(machine.Data, "gateway", "logs")).FullName;
        File.WriteAllLines(Path.Combine(logs, "service-stderr.log"), Enumerable.Range(1, 100).Select(number => $"line {number}"));
        Expect(0, @"service-stderr\.log\r?\nline 41\r?\n[\s\S]*line 100\r?\n.*service-stdout\.log", "control", "logs", "gateway");
        Assert.DoesNotContain("line 40", machine.Output);
    }

    // ---- firewall ----

    [Fact]
    public void Firewall_rules_keep_their_names_across_port_changes()
    {
        Expect(0, "allows TCP 8080", "firewall", "8080", "192.0.2.0/24");
        Expect(0, "allows TCP 8081", "firewall", "8081", "192.0.2.0/24");
        Expect(0, "9001-9999", "firewall", "manager", "192.0.2.5", "19100");
        Assert.Contains("netsh <advfirewall> <firewall> <add> <rule> <name=Streamio Gateway TCP> <dir=in> <action=allow> <protocol=TCP> " +
            "<localport=8080> <remoteip=192.0.2.0/24> <profile=domain,private> <enable=yes>", machine.Calls);
        Assert.Contains("<localport=19100> <remoteip=192.0.2.5>", machine.CallLog);
        Assert.Contains("<localport=9001-9999> <remoteip=192.0.2.5>", machine.CallLog);
        Assert.Single(machine.Calls, call => call.EndsWith($"<program={machine.InRoot("streamio.exe")}>"));
        Assert.Equal(3, machine.FirewallRules.Count);
        Expect(0, "Removed rule", "unfirewall", "manager");
        Assert.Equal(["Streamio Gateway TCP"], machine.FirewallRules);
        Expect(0, "Removed rule", "unfirewall");
        Assert.Equal(2, machine.Calls.Count(call =>
            call.StartsWith("netsh <advfirewall> <firewall> <delete> <rule> <name=Streamio Gateway TCP>")));
        Assert.Empty(machine.FirewallRules);
    }

    [Fact]
    public void Firewall_uses_service_config_defaults()
    {
        Expect(0, "allows TCP 18080 from LocalSubnet", "firewall");
        Expect(0, "allows TCP 19100 from 192.0.2.5", "firewall", "manager", "192.0.2.5");
    }

    // ---- start-streamio.cmd ----

    [Fact]
    public void First_run_creates_templates_and_second_run_installs()
    {
        ExpectCalls(2, "ACTION REQUIRED", ["up"], [], Changes);
        Assert.True(File.Exists(machine.ConfigFile("gateway")) && File.Exists(machine.ConfigFile("manager")));
        ExpectCalls(0, "StreamioSessionManager - ", ["up"],
        [
            "nssm <install> <StreamioGateway>", "nssm <start> <StreamioGateway>",
            "nssm <install> <StreamioSessionManager>", "nssm <start> <StreamioSessionManager>",
        ], []);
        ExpectCalls(0, "already running", ["up"], [], Changes);
    }

    [Fact]
    public void Invalid_settings_are_pending()
    {
        machine.AddConfiguration();
        machine.ConfigurationValid = false;
        ExpectCalls(2, "ACTION REQUIRED", ["up"], [], Changes);
    }

    [Fact]
    public void Stopped_service_is_only_started()
    {
        machine.AddConfiguration();
        machine.AddService("gateway", ServiceState.Stopped);
        ExpectCalls(0, "StreamioGateway - ", ["up", "gateway"], ["nssm <start> <StreamioGateway>"], ["nssm <install>", "StreamioSessionManager"]);
    }

    [Fact]
    public void Changed_settings_reinstall_only_that_role()
    {
        machine.AddConfiguration();
        machine.AddService("manager", ServiceState.Running);
        machine.SetInstalledSettings("StreamioSessionManager", "SESSION_MANAGER_PORT=19100");
        ExpectCalls(0, "Installed StreamioSessionManager", ["up", "manager"],
            ["nssm <remove> <StreamioSessionManager> <confirm>", "nssm <install> <StreamioSessionManager>"], ["StreamioGateway"]);
    }

    [Fact]
    public void Unhealthy_service_is_restarted_once()
    {
        machine.AddConfiguration();
        machine.AddService("gateway", ServiceState.Running);
        machine.Healthy = false;
        ExpectCalls(1, "Restarting once[\\s\\S]*service-stderr.log[\\s\\S]*not healthy on TCP 18080", ["up", "gateway"],
            ["nssm <stop>", "nssm <start>"], ["nssm <install>"]);
        Assert.Single(machine.Calls, call => call.StartsWith("nssm <start>"));
        Assert.Equal(TimeSpan.FromSeconds(2 * (6 + 20 * 2)), machine.Slept);
    }

    [Fact]
    public void Unreachable_database_stops_before_any_change()
    {
        machine.AddConfiguration();
        machine.AddService("gateway", ServiceState.Stopped);
        machine.DependenciesReachable = false;
        ExpectCalls(1, @"PostgreSQL db\.example\.invalid:5433", ["up", "gateway"], [], ["nssm <"]);
    }

    [Fact]
    public void Configured_roles_are_the_default()
    {
        machine.AddConfiguration();
        machine.AddService("manager", ServiceState.Stopped);
        machine.Variables["STREAMIO_ROLES"] = "manager";
        ExpectCalls(0, "StreamioSessionManager - ", ["up"], ["nssm <start> <StreamioSessionManager>"], ["StreamioGateway"]);
        machine.Variables["STREAMIO_ROLES"] = "manager local";
        ExpectCalls(1, "Check STREAMIO_ROLES", ["up"], [], ["nssm"]);
    }

    [Fact]
    public void Occupied_port_prevents_an_installation()
    {
        machine.AddConfiguration();
        machine.Occupy(18080);
        ExpectCalls(1, "in use by PID", ["up", "gateway"], [], ["nssm <install>", "nssm <start>"]);
    }

    [Fact]
    public void Dependency_services_start_first()
    {
        machine.AddConfiguration();
        machine.AddService("gateway", ServiceState.Stopped);
        machine.AddOtherService("DepSvc", ServiceState.Stopped);
        machine.Variables["STREAMIO_DEPENDENCY_SERVICES"] = "DepSvc";
        ExpectCalls(0, "Starting DepSvc", ["up", "gateway"], ["sc <start> <DepSvc>", "nssm <start> <StreamioGateway>"], []);
    }

    [Theory]
    [InlineData("DepSvc", "DepSvc is Disabled")]
    [InlineData("Other", "Other is Missing")]
    [InlineData("a&b", "Invalid STREAMIO_DEPENDENCY_SERVICES")]
    public void Unusable_dependency_service_stops_the_run(string names, string pattern)
    {
        machine.AddConfiguration();
        machine.AddService("gateway", ServiceState.Stopped);
        machine.AddOtherService("DepSvc", ServiceState.Disabled);
        machine.Variables["STREAMIO_DEPENDENCY_SERVICES"] = names;
        ExpectCalls(1, pattern, ["up", "gateway"], [], ["sc <start>", "nssm <start>"]);
    }

    [Fact]
    public void Report_is_the_last_line_and_plain_ASCII()
    {
        machine.AddConfiguration();
        foreach (var role in new[] { "gateway", "manager" }) machine.AddService(role, ServiceState.Running);
        machine.Variables["STREAMIO_CLIENTS"] = "\u4E2D\u6587";
        ExpectCalls(0, "STREAMIO-REPORT ", ["up", "check", "json"], [], Changes);
        var last = machine.Output.TrimEnd().Split('\n')[^1];
        Assert.StartsWith("STREAMIO-REPORT ", last);
        Assert.DoesNotMatch(@"[^\x00-\x7F]", last);
        // These exact names are read by streamio-ui.ps1.
        Assert.Contains("\"checks\":[{\"Id\":\"install-path\",\"State\":\"ok\",\"Text\":", last);
        var report = ReadinessReport.TryParse(last);
        Assert.NotNull(report);
        Assert.Equal(["gateway", "manager"], report.Roles.Select(role => role.Role));
        Assert.All(report.Roles, role => Assert.Equal("Running", role.Status));
        Assert.All(report.Roles, role => Assert.NotEmpty(role.Checks));
        Assert.Equal("18080", report.Settings["GATEWAY_PORT"]);
        Assert.Equal("\u4E2D\u6587", report.Settings["STREAMIO_CLIENTS"]);
        Assert.Contains(report.Checks, check => check is { Id: "vdi-secret", State: "ok" });
        Assert.Null(ReadinessReport.TryParse("STREAMIO-REPORT {broken"));
        Assert.Null(ReadinessReport.TryParse("STREAMIO-REPORT {\"version\":1}"));
    }

    [Fact]
    public void Unreachable_dependencies_fail_the_gateway_and_warn_for_the_manager()
    {
        machine.AddConfiguration();
        foreach (var role in new[] { "gateway", "manager" }) machine.AddService(role, ServiceState.Running);
        machine.DependenciesReachable = false;
        ExpectCalls(1, @"\[fail\] gateway dependency - PostgreSQL", ["up", "check", "gateway"], [], Changes);
        ExpectCalls(0, @"\[warn\] manager dependency - Gateway 127\.0\.0\.1:18080 ", ["up", "check", "manager"], [], Changes);
    }

    [Fact]
    public void Check_of_an_empty_host_reports_every_problem()
    {
        File.WriteAllText(machine.InRoot("nssm.exe"), "changed");
        Directory.Delete(machine.InRoot("lib"), true);
        machine.Variables["GSTREAMER_1_0_ROOT_MSVC_X86_64"] = machine.InRoot("none");
        ExpectCalls(1, "", ["up", "check"], [], Changes);
        foreach (var text in new[] { "[fail] host nssm - SHA-256 mismatch", "[fail] manager runtime - Missing", "[fail] gateway config - Missing",
            "[fail] gateway service - StreamioGateway is Missing", "[warn] manager firewall - No rule Streamio Session Manager TCP, Streamio Managed Desktops TCP." })
            Assert.Contains(text, machine.Output);
        Assert.False(Directory.Exists(machine.Data));
    }

    [Theory]
    [InlineData("postgres://user:secret-pass@[2001:db8::1]/x", "PostgreSQL [2001:db8::1]:5432 is reachable")]
    [InlineData("postgres://user:secret-pass@db.example.invalid/x?host=other", "PostgreSQL was not checked. No single host in DATABASE_URL")]
    [InlineData("secret-pass", "PostgreSQL was not checked. No single host in DATABASE_URL")]
    public void Dependency_text_never_shows_the_setting(string url, string text)
    {
        machine.AddConfiguration();
        var document = EnvDocument.Read(machine.ConfigFile("gateway"));
        document.Set("DATABASE_URL", url);
        File.WriteAllBytes(document.Path, document.ToBytes());
        Expect(1, Regex.Escape(text), "up", "check", "gateway");
    }

    // ---- nssm.exe ----

    [Fact]
    public void Nssm_is_verified_and_never_overwritten()
    {
        Expect(0, "Verified NSSM 2.24 win64", "nssm");
        var target = Directory.CreateDirectory(Path.Combine(machine.Lab, "stage")).FullName;
        Expect(0, "Verified NSSM", "nssm", "--directory", target, "--source", machine.InRoot("nssm.exe"));
        Assert.Equal(File.ReadAllBytes(machine.InRoot("nssm.exe")), File.ReadAllBytes(Path.Combine(target, "nssm.exe")));
        File.WriteAllText(machine.InRoot("nssm.exe"), "changed");
        Expect(1, "SHA-256 mismatch for " + Regex.Escape(machine.InRoot("nssm.exe")), "nssm");
        Assert.Equal("changed", File.ReadAllText(machine.InRoot("nssm.exe")));
        ExpectCalls(1, "SHA-256 mismatch", ["up"], [], Changes);
    }

    [Fact]
    public void Unexpected_nssm_download_or_source_is_not_installed()
    {
        File.WriteAllText(Path.Combine(machine.Lab, "bad.exe"), "bad");
        File.Delete(machine.InRoot("nssm.exe"));
        Expect(1, "SHA-256 mismatch for .*bad.exe", "nssm", "--source", Path.Combine(machine.Lab, "bad.exe"));
        Assert.Empty(machine.Calls);
        Expect(1, "SHA-256 mismatch for https://nssm.cc/release/nssm-2.24.zip", "nssm");
        Assert.Equal(["download <https://nssm.cc/release/nssm-2.24.zip> <90>"], machine.Calls);
        Assert.False(File.Exists(machine.InRoot("nssm.exe")));
        Expect(1, "Missing nssm.exe", "install", "gateway");
    }

    // ---- locations ----

    [Fact]
    public void Path_guard_refuses_links_foreign_owners_and_user_writable_locations()
    {
        var guard = new PathGuard(machine, machine);
        var path = machine.Root;
        guard.AssertPrivate(path);
        machine.Security[path] = new(true, "S-1-5-18", []);
        Assert.Contains("Refusing link", Assert.Throws<SetupException>(() => guard.AssertPrivate(path)).Message);
        machine.Security[path] = new(false, "S-1-5-21-1-2-3-4", []);
        Assert.Contains("administrator-owned", Assert.Throws<SetupException>(() => guard.AssertPrivate(path)).Message);
        foreach (var owner in new[] { "S-1-5-18", "S-1-5-32-544", FakeMachine.UserSid })
        {
            machine.Security[path] = new(false, owner,
                [new(true, "S-1-5-32-545", FileSystemRights.ReadAndExecute), new(false, "S-1-1-0", FileSystemRights.FullControl)]);
            guard.AssertPrivate(path);
        }
        foreach (var sid in new[] { "S-1-1-0", "S-1-5-4", "S-1-5-11", "S-1-5-32-545" })
        {
            machine.Security[path] = new(false, "S-1-5-18", [new(true, sid, FileSystemRights.CreateFiles)]);
            Assert.Contains("write access", Assert.Throws<SetupException>(() => guard.AssertPrivate(path)).Message);
            Assert.Throws<SetupException>(() => guard.Restrict(path));
        }
        Assert.Empty(machine.Restricted);
        guard.Restrict(path, newDirectory: true);
        Assert.Single(machine.Restricted);
        Assert.Contains("does not exist", Assert.Throws<SetupException>(() => guard.AssertPrivate(path + "x")).Message);
    }
}
