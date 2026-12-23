using StreamioSetup.Core;

namespace StreamioSetup.Tests;

/// <summary>The decisions of the setup window that need no window.</summary>
public sealed class WindowLogicTests : IDisposable
{
    private readonly string work = Directory.CreateTempSubdirectory("streamio window ! (test) ").FullName;

    public void Dispose() => Directory.Delete(work, recursive: true);

    private static string MessageOf(Action action) => Assert.Throws<SetupException>(action).Message;

    // ---- running the .cmd files ----

    [Fact]
    public void Actions_accept_only_known_files_and_harmless_tokens()
    {
        var action = new SetupAction(@"C:\Streamio", "start-streamio.cmd", "check", "json");
        Assert.Equal("start-streamio.cmd check json", action.Label);
        Assert.Equal(@"/d /v:off /s /c """"C:\Streamio\start-streamio.cmd"" check json 2>&1""", action.CommandLine);
        Assert.Equal("start-streamio.cmd", new SetupAction(work, "start-streamio.cmd").Label);
        foreach (var file in new[] { "run-console.cmd", "uninstall-service.cmd", @"..\start-streamio.cmd", "START-STREAMIO.CMD" })
            Assert.Equal("Unsupported action.", MessageOf(() => new SetupAction(work, file)));
        foreach (var token in new[] { "a b", "a&b", "%PATH%", "\"", "a\n", "", "a^", "中" })
            Assert.Equal("Unsupported action argument.", MessageOf(() => new SetupAction(work, "start-streamio.cmd", token)));
    }

    [Fact]
    public async Task Actions_report_lines_and_exit_code()
    {
        File.WriteAllText(Path.Combine(work, "service-control.cmd"),
            "@echo off\r\necho %1 %2 %STREAMIO_NO_PAUSE%%RUN_CONSOLE_NO_PAUSE%\r\ncd\r\necho problem 1>&2\r\npause\r\nexit /b 5\r\n");
        var seen = new List<string>();
        var result = await RoleAction.Create(work, "manager", "stop").Start(seen.Add);
        Assert.Equal(5, result.ExitCode);
        Assert.Equal(["stop manager 11", work, "problem"], result.Lines.Take(3).Select(line => line.Trim()));
        Assert.Equal(result.Lines, seen);
    }

    [Fact]
    public void Role_actions_ask_before_an_interruption()
    {
        Assert.Equal("install-service.cmd gateway", RoleAction.Create(work, "gateway", "install").Label);
        Assert.Equal("service-control.cmd check manager", RoleAction.Create(work, "manager", "check").Label);
        Assert.Equal("Reinstall the gateway service? Connected browsers will be interrupted.", RoleAction.GetQuestion("gateway", "install", true));
        Assert.Equal("Stop the manager service? All managed desktop streams on this host will end.", RoleAction.GetQuestion("manager", "stop", true));
        Assert.StartsWith("Restart the ", RoleAction.GetQuestion("manager", "restart", true));
        Assert.Null(RoleAction.GetQuestion("gateway", "install", false));
        Assert.Null(RoleAction.GetQuestion("gateway", "start", true));
        Assert.Null(RoleAction.GetQuestion("gateway", "check", true));
    }

    // ---- status ----

    [Fact]
    public void Report_becomes_rows_and_texts()
    {
        var report = new ReadinessReport(1, "root", new Dictionary<string, string>(), [new("nssm", "ok", "Verified")],
            [new("manager", "StreamioSessionManager", "Missing", 9100, "config", "logs", [new("firewall", "warn", "No rule"), new("files", "fail", "Missing")])]);
        var status = SetupStatus.FromOutput(["STREAMIO-REPORT {old", "[fail] text", report.ToLine()], 1);
        Assert.Equal([new("ok", "host", "nssm", "Verified"), new("warn", "manager", "firewall", "No rule"), new("fail", "manager", "files", "Missing")], status.Rows);
        Assert.Equal("StreamioSessionManager · TCP 9100\nconfig", status.DescribeRole("manager"));
        Assert.Equal("Not selected under Roles on the General page.", status.DescribeRole("gateway"));
        Assert.Equal(new("Missing", StatusTone.Bad), status.GetRoleLabel("manager"));
        Assert.Equal(new("Not selected", StatusTone.Neutral), status.GetRoleLabel("gateway"));
        Assert.Equal("No rule", status.FindFirewall("manager")!.Text);
        Assert.Null(status.FindFirewall("gateway"));
        Assert.Equal("Fail, Session manager, files, Missing", status.Rows[2].Description);
    }

    [Fact]
    public void Missing_report_shows_the_errors()
    {
        var status = SetupStatus.FromOutput(["note", "[ERROR] Invalid port.", "STREAMIO-REPORT {broken"], 1);
        Assert.Equal([new("fail", "host", "report", "[ERROR] Invalid port.")], status.Rows);
        Assert.Equal("The status could not be read. Correct service-config.cmd on the General page, then press Refresh.", $"{status.Headline} {status.Detail}");
        Assert.Equal(StatusTone.Bad, status.Tone);
        Assert.Equal("Unknown", status.GetRoleLabel("gateway").Text);
        Assert.Equal(StatusLabel.Empty, status.GetRoleNavigation("gateway"));
        Assert.Equal(StatusLabel.Empty, status.FirewallNavigation);
        Assert.Equal("1 to fix", status.OverviewNavigation.Text);
        Assert.Equal("The check ended with exit code 7 and no report. See the output below.", SetupStatus.FromOutput([], 7).Rows.Single().Text);
    }

    /// <summary>Host checks, then one role per entry. A check is "id:state".</summary>
    private static SetupStatus StatusOf(string host, params (string Role, string Status, string Checks)[] roles)
    {
        static ReadinessCheck[] Parse(string text) =>
            [.. text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(item => item.Split(':')).Select(part => new ReadinessCheck(part[0], part[1], ""))];
        var report = new ReadinessReport(1, "root", new Dictionary<string, string>(), Parse(host),
            [.. roles.Select(role => new RoleReport(role.Role, "service", role.Status, 1, "config", "logs", Parse(role.Checks)))]);
        return SetupStatus.FromOutput([report.ToLine()], 0);
    }

    [Fact]
    public void Summary_counts_and_names_the_checks()
    {
        var status = StatusOf("a:ok", ("gateway", "Running", "b:ok"));
        Assert.Equal((2, 0, 0, StatusTone.Good), (status.Ok, status.Warnings, status.Failures, status.Tone));
        Assert.Equal(("This host is ready", ""), (status.Headline, status.Detail));
        status = StatusOf("a:warn", ("gateway", "Running", "b:ok c:warn"));
        Assert.Equal((1, 2, 0, StatusTone.Warning), (status.Ok, status.Warnings, status.Failures, status.Tone));
        Assert.Equal(("This host is ready, with warnings", "host a, gateway c"), (status.Headline, status.Detail));
        status = StatusOf("a:warn", ("gateway", "Running", "b:warn c:ok"), ("manager", "Stopped", "service:fail"));
        Assert.Equal(("This host is not ready yet", "manager service, host a, gateway b"), (status.Headline, status.Detail));
        Assert.Equal((1, 2, 1, StatusTone.Bad), (status.Ok, status.Warnings, status.Failures, status.Tone));
        Assert.Equal("host a, host b, host c and 2 more", StatusOf("a:fail b:fail c:fail d:fail e:fail").Detail);
    }

    [Fact]
    public void Navigation_shows_short_states()
    {
        var status = StatusOf("a:ok", ("gateway", "Running", "firewall:ok"));
        Assert.Equal(StatusLabel.Empty, status.OverviewNavigation);
        Assert.Equal(StatusLabel.Empty, status.FirewallNavigation);
        Assert.Equal(new("Running", StatusTone.Good), status.GetRoleNavigation("gateway"));
        Assert.Equal("Not selected", status.GetRoleNavigation("manager").Text);
        status = StatusOf("a:fail", ("gateway", "Unknown", "firewall:warn"), ("manager", "StopPending", "firewall:ok"));
        Assert.Equal("2 to fix", status.OverviewNavigation.Text);
        Assert.Equal("1 rule missing", status.FirewallNavigation.Text);
        Assert.Equal(StatusLabel.Empty, status.GetRoleNavigation("gateway"));
        Assert.Equal(new("StopPending", StatusTone.Warning), status.GetRoleNavigation("manager"));
        Assert.Equal("2 rules missing", StatusOf("", ("gateway", "Running", "firewall:warn"), ("manager", "Running", "firewall:fail")).FirewallNavigation.Text);
    }

    [Fact]
    public void Checks_filter_keeps_a_choice_made_by_hand()
    {
        SetupStatus ready = StatusOf("a:ok b:ok"), broken = StatusOf("a:ok b:warn c:fail");
        var filter = new ChecksFilter();
        Assert.Equal(2, filter.Apply(ready).Count);
        Assert.Equal(["b", "c"], filter.Apply(broken).Select(row => row.Item));
        filter.Choose(onlyNeedsAttention: false);
        Assert.Equal(3, filter.Apply(broken).Count);
        filter.Choose(onlyNeedsAttention: true);
        Assert.Empty(filter.Apply(ready));
    }

    [Theory]
    [InlineData("Missing", "install", "Install", "install check")]
    [InlineData("Stopped", "start", "Reinstall", "start check install")]
    [InlineData("Disabled", "start", "Reinstall", "start check install")]
    [InlineData("Running", null, "Reinstall", "restart stop check install")]
    [InlineData("StartPending", null, "Reinstall", "start restart stop check install")]
    [InlineData(null, null, "Reinstall", "start restart stop check install")]
    public void Role_buttons_follow_the_service_state(string? status, string? primary, string install, string order)
    {
        var actions = RoleAction.GetAvailable(status);
        Assert.Equal(primary, actions.SingleOrDefault(action => action.IsPrimary)?.Name);
        Assert.Equal(install, actions.Single(action => action.Name == "install").Label);
        Assert.Equal(order, string.Join(' ', actions.Select(action => action.Name)));
    }

    [Fact]
    public void Output_opens_for_an_action_and_stays_open_after_a_failure()
    {
        var output = new OutputVisibility();
        Assert.False(output.IsExpanded);
        Run(true);
        Assert.False(output.IsExpanded);
        Run(false);
        Assert.True(output.IsExpanded);
        // The refresh after a failed action succeeds and must not hide the failure.
        Run(true);
        Assert.True(output.IsExpanded);
        output.Toggle();
        Run(true);
        Assert.False(output.IsExpanded);
        output.Toggle();
        Run(true);
        Assert.True(output.IsExpanded);
        // Hiding it while an action runs counts too.
        output.Expand();
        output.Toggle();
        output.Finish(false);
        Assert.False(output.IsExpanded);

        void Run(bool succeeded)
        {
            output.Expand();
            Assert.True(output.IsExpanded);
            output.Finish(succeeded);
        }
    }

    // ---- General and Firewall ----

    [Fact]
    public void Only_edited_or_missing_general_values_are_changes()
    {
        var current = new Dictionary<string, string> { ["GATEWAY_PORT"] = "8080", ["STREAMIO_CLIENTS"] = "LocalSubnet", ["STREAMIO_ROLES"] = "" };
        Assert.Equal(["gateway", "manager"], GeneralSettings.GetRoles(current));
        var changes = GeneralSettings.FindChanges(current, new Dictionary<string, string>
        {
            ["GATEWAY_PORT"] = "8080", ["STREAMIO_CLIENTS"] = "localsubnet", ["STREAMIO_ROLES"] = GeneralSettings.JoinRoles(true, true),
        });
        Assert.Equal(new Dictionary<string, string> { ["STREAMIO_CLIENTS"] = "localsubnet", ["STREAMIO_ROLES"] = "gateway manager" }, changes);
        Assert.Equal("manager", GeneralSettings.JoinRoles(false, true));
        Assert.Equal("", GeneralSettings.JoinRoles(false, false));
        Assert.Equal(["manager"], GeneralSettings.GetRoles(new Dictionary<string, string> { ["STREAMIO_ROLES"] = "manager" }));
    }

    [Fact]
    public void Firewall_requests_are_validated()
    {
        var values = new Dictionary<string, string> { ["SESSION_MANAGER_PORT"] = "9100", ["GATEWAY_PORT"] = "8080" };
        var request = FirewallRequest.ForGateway("8080", "192.0.2.0/24", values);
        Assert.Equal(["8080", "192.0.2.0/24"], request.Tokens);
        Assert.Equal("Allow 192.0.2.0/24 to connect to TCP 8080 on this host (Domain and Private networks)?", request.Question);
        foreach (var port in new[] { "", "x", "9001", "9100" })
            Assert.Contains("gateway port", MessageOf(() => FirewallRequest.ForGateway(port, "LocalSubnet", values)));
        Assert.Equal("18000", FirewallRequest.ForGateway("18000", "LocalSubnet", null).Tokens[0]);
        foreach (var clients in new[] { "", "any", "0.0.0.0/0", "::1" })
            Assert.Contains("LocalSubnet", MessageOf(() => FirewallRequest.ForGateway("8080", clients, values)));
        Assert.Equal(["manager", "192.0.2.5", "9100"], FirewallRequest.ForManager("9100", "192.0.2.5").Tokens);
        Assert.Contains("manager port", MessageOf(() => FirewallRequest.ForManager("0", "192.0.2.5")));
        foreach (var gateway in new[] { "", "LocalSubnet", "192.0.2.0/24" })
            Assert.Contains("single IPv4", MessageOf(() => FirewallRequest.ForManager("9100", gateway)));
    }

    // ---- role settings ----

    private EnvDocument Write(string text)
    {
        var path = Path.Combine(work, "service.env");
        File.WriteAllText(path, text);
        return EnvDocument.Read(path);
    }

    private static EnvField Field(string key) => EnvSchema.For("manager").Single(field => field.Key == key);

    [Theory]
    [InlineData("gateway", "Secrets 2, Data stores 2, Sign-in (OIDC) 4, Access 2")]
    [InlineData("manager", "Secrets 1, This host 2, Connections 2, Users and limits 2")]
    public void Every_setting_is_in_one_group(string role, string expected)
    {
        var groups = EnvSchema.GroupsFor(role);
        Assert.Equal(expected, string.Join(", ", groups.Select(group => $"{group.Title} {group.Fields.Count}")));
        Assert.All(groups, group => Assert.NotEmpty(group.Hint));
        Assert.Distinct(EnvSchema.For(role).Select(field => field.Key));
    }

    [Fact]
    public void Unsaved_edits_are_counted()
    {
        Assert.Equal("", SettingEdits.DescribeUnsaved(0, true));
        Assert.Equal("1 unsaved change. The running service keeps its old settings until you restart it on the Overview page.", SettingEdits.DescribeUnsaved(1, true));
        Assert.Equal("2 unsaved changes.", SettingEdits.DescribeUnsaved(2, false));
        const string stored = """[ {"sid":"S-1", "sub":"one"} ]""";
        Assert.False(SettingEdits.HasUserChanges(stored, [new("one", "S-1"), new("", "")]));
        Assert.True(SettingEdits.HasUserChanges(stored, [new("one", "S-2")]));
        Assert.False(SettingEdits.HasUserChanges("broken", []));
    }

    [Fact]
    public void Text_edits_touch_only_different_values()
    {
        var document = Write("GATEWAY_URL=a\nMAX_SESSIONS=3\n");
        SettingEdits.SetText(document, Field("GATEWAY_URL"), "a");
        SettingEdits.SetText(document, Field("HOST_LABEL"), "");
        Assert.Equal(document.Bytes, document.ToBytes());
        SettingEdits.SetText(document, Field("GATEWAY_URL"), "");
        SettingEdits.SetText(document, Field("MAX_SESSIONS"), "");
        Assert.Equal("GATEWAY_URL=\n"u8.ToArray(), document.ToBytes());
    }

    [Fact]
    public void User_edits_keep_unreadable_text_and_formatting()
    {
        var users = Field("WINDOWS_USERS");
        var document = Write("WINDOWS_USERS=[ {\"sid\":\"S-1\", \"sub\":\"one\"} ]\n");
        SettingEdits.SetUsers(document, users, [new("one", "S-1"), new("", " ")]);
        Assert.Equal(document.Bytes, document.ToBytes());
        SettingEdits.SetUsers(document, users, []);
        Assert.Equal("[]", document.Get("WINDOWS_USERS"));
        document = Write("WINDOWS_USERS=broken\n");
        SettingEdits.SetUsers(document, users, []);
        Assert.Equal("broken", document.Get("WINDOWS_USERS"));
        SettingEdits.SetUsers(document, users, [new("two", "S-2")]);
        Assert.Equal("""[{"sub":"two","sid":"S-2"}]""", document.Get("WINDOWS_USERS"));
    }

    [Fact]
    public void Workspace_opens_only_files_below_the_data_directory()
    {
        using var machine = new FakeMachine();
        machine.AddConfiguration();
        var workspace = new SetupWorkspace(machine.CreateHost());
        Assert.False(workspace.HasSettings("gateway"));
        Assert.Null(workspace.GetSettingsPath("gateway"));
        Assert.Equal("No log file yet.", workspace.ReadLog("gateway", "service-stderr.log"));
        workspace.Values = new Dictionary<string, string> { ["STREAMIO_DATA"] = machine.Data };
        Assert.True(workspace.HasSettings("gateway"));
        Assert.Equal(machine.ConfigFile("manager"), workspace.GetSettingsPath("manager"));
        Assert.True(workspace.Test(EnvDocument.Read(machine.ConfigFile("manager")), "manager").IsValid);
        Assert.Equal(["streamio-session-manager <--check-config>"], machine.Calls);
        var log = workspace.GetLogPath("gateway", "service-stderr.log")!;
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        File.WriteAllText(log, "\e[32mone\e[0m\ntwo\n");
        Assert.Equal("one\r\ntwo", workspace.ReadLog("gateway", "service-stderr.log"));
        // A failed read must not leave older values in use.
        Assert.Throws<SetupException>(workspace.ReadValues);
        Assert.Null(workspace.Values);
    }

    [Fact]
    public void Window_uses_only_the_library_and_the_cmd_files()
    {
        var folder = Path.Combine(Repository.Root, @"setup\StreamioSetup\Window");
        foreach (var file in Directory.GetFiles(folder, "*.cs"))
        {
            var text = File.ReadAllText(file);
            foreach (var word in new[] { "nssm", "netsh", "sc.exe", "--check-config", "Registry", "AccessControl", "SetupCommand" })
                Assert.False(text.Contains(word), $"{Path.GetFileName(file)} must not use {word} directly.");
        }
    }
}
