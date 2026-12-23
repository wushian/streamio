using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using StreamioSetup.Core;
using StreamioSetup.Core.Windows;

namespace StreamioSetup.Tests;

/// <summary>The checks of test-windows-config.ps1 for the C# library. Real files, access rules and cmd.exe in %TEMP%.</summary>
public sealed class ConfigurationTests : IDisposable
{
    private const string Chinese = "\u4E2D\u6587";
    private const string Sample = $"# note {Chinese}\n\nVDI_SECRET=a=b\n  # indented\nHOST_LABEL=old\n\t\nMAX_SESSIONS=3\n";
    private const string Sid = "S-1-5-21-1-2-3-1001";

    private readonly string work = Directory.CreateTempSubdirectory("streamio-config-test-").FullName;
    private readonly string file;

    public ConfigurationTests() => file = Path.Combine(work, "sample.env");

    public void Dispose() => Directory.Delete(work, recursive: true);

    private EnvDocument Read(string text, bool bom = false)
    {
        File.WriteAllText(file, text, new UTF8Encoding(bom));
        return EnvDocument.Read(file);
    }

    private static string Text(EnvDocument document) => Encoding.UTF8.GetString(document.ToBytes());

    // ---- service.env ----

    [Fact]
    public void Untouched_text_keeps_its_bytes()
    {
        string[] texts = [Sample, Sample.Replace("\n", "\r\n"), Sample.TrimEnd(), Sample.Replace("\n", "\r\n").TrimEnd(), "A=1\r\nB=2\nC=3\r\n", ""];
        foreach (var bom in new[] { false, true })
        {
            foreach (var text in texts)
            {
                var document = Read(text, bom);
                Assert.Equal(bom, document.HasBom);
                Assert.Equal(File.ReadAllBytes(file), document.ToBytes());
                if (!text.Contains("HOST_LABEL")) continue;
                document.Set("HOST_LABEL", "new");
                var encoding = new UTF8Encoding(bom);
                Assert.Equal([.. encoding.GetPreamble(), .. encoding.GetBytes(text.Replace("HOST_LABEL=old", "HOST_LABEL=new"))], document.ToBytes());
            }
        }
    }

    [Theory]
    [InlineData("A=1\r\n", "A=1\r\nB=2\r\n")]
    [InlineData("A=1\n", "A=1\nB=2\n")]
    [InlineData("X=0\nA=1", "X=0\nA=1\nB=2")]
    public void New_setting_keeps_the_line_ending_style(string before, string after)
    {
        var document = Read(before);
        document.Set("B", "2");
        Assert.Equal(after, Text(document));
        Assert.Equal("2", document.Get("B"));
    }

    [Fact]
    public void Removing_keeps_comments_and_invalid_UTF8_is_refused()
    {
        var document = Read("# MAX_SESSIONS=1\r\nHOST_LABEL=x\r\nMAX_SESSIONS=3\r\n\r\n");
        document.Remove("MAX_SESSIONS");
        Assert.Equal("# MAX_SESSIONS=1\r\nHOST_LABEL=x\r\n\r\n", Text(document));
        File.WriteAllBytes(file, [65, 61, 255, 10]);
        Assert.Contains("not valid UTF-8", Assert.Throws<SetupException>(() => EnvDocument.Read(file)).Message);
    }

    [Theory]
    [InlineData("a=b=")]
    [InlineData("!x!")]
    [InlineData("%PATH%")]
    [InlineData("a & b")]
    [InlineData("# no comment")]
    [InlineData("two words")]
    [InlineData(Chinese)]
    [InlineData("")]
    [InlineData("\"quoted\"")]
    [InlineData(@"$1 $& \")]
    public void Values_are_literal(string value)
    {
        var document = Read(Sample);
        document.Set("HOST_LABEL", value);
        File.WriteAllBytes(file, document.ToBytes());
        Assert.Equal(value, EnvDocument.Read(file).Get("HOST_LABEL"));
    }

    [Fact]
    public void Line_breaks_and_bad_names_are_refused()
    {
        var document = Read(Sample);
        foreach (var character in "\0\n\r")
            Assert.Contains("one line", Assert.Throws<SetupException>(() => document.Set("HOST_LABEL", $"hidden{character}b")).Message);
        Assert.Contains("Invalid setting name", Assert.Throws<SetupException>(() => document.Set("HOST_LABEL\n", "x")).Message);
        Assert.Equal(Sample, Text(document));
    }

    [Fact]
    public void Problems_name_lines_but_show_no_content()
    {
        var problems = EnvSchema.FindProblems(Read("VDI_SECRET=hidden-one\nVDI_SECRET=hidden-two\nHOST_ID =x\nBOGUS=hidden-three\nhidden-four\n" +
            "HOST_LABEL= x\nMAX_SESSIONS=1\rhidden-five\n"), "manager");
        Assert.Equal([2, 3, 4, 5, 6, 7], problems.Select(problem => problem.Line));
        Assert.DoesNotMatch("hidden|BOGUS", string.Join(' ', problems.Select(problem => problem.Text)));
        Assert.Empty(EnvSchema.FindProblems(Read(Sample), "manager"));
        Assert.Throws<SetupException>(() => EnvSchema.For("local"));
    }

    // ---- agreement with the executables ----

    private static readonly Dictionary<string, string> GatewayValues = new()
    {
        ["JWT_SECRET"] = Secrets.Generate(), ["VDI_SECRET"] = Secrets.Generate(),
        ["DATABASE_URL"] = "postgres://user:hidden-pass@127.0.0.1/test", ["REDIS_URL"] = "redis://127.0.0.1/",
        ["GATEWAY_ORIGIN"] = "https://gw.example.invalid", ["OIDC_ISSUER_URL"] = "https://id.example.invalid",
        ["OIDC_CLIENT_ID"] = "test", ["OIDC_CLIENT_SECRET"] = "literal!%&=#test",
        ["OIDC_REDIRECT_URI"] = "https://gw.example.invalid/auth/callback", ["ADMIN_SUBS"] = "one,two",
    };

    private static readonly Dictionary<string, string> ManagerValues = new()
    {
        ["VDI_SECRET"] = Secrets.Generate(), ["HOST_ID"] = Guid.NewGuid().ToString(), ["HOST_LABEL"] = $"Desk {Chinese}",
        ["GATEWAY_URL"] = "https://gw.example.invalid", ["SESSION_MANAGER_URL"] = "https://mgr.example.invalid",
        ["WINDOWS_USERS"] = $$"""[{"sub":"one","sid":"{{Sid}}"}]""", ["MAX_SESSIONS"] = "4",
    };

    private EnvDocument NewSite(string role)
    {
        // Every key in the layout table must be accepted, so the table cannot drift from the Rust rules.
        var values = role == "gateway" ? GatewayValues : ManagerValues;
        var path = Path.Combine(work, $"{role}.env");
        File.Copy(Path.Combine(Repository.DeployDirectory, $"{role}.env.example"), path, overwrite: true);
        var document = EnvDocument.Read(path);
        Assert.Equal(values.Keys.Order(), EnvSchema.For(role).Select(field => field.Key).Order());
        foreach (var (key, value) in values) document.Set(key, value);
        return document;
    }

    [ReleaseBuildTheory]
    [InlineData("gateway", "streamio-gateway.exe")]
    [InlineData("manager", "streamio-session-manager.exe")]
    public void Layout_agrees_with_the_built_programs(string role, string program)
    {
        var exe = Path.Combine(ReleaseBuildTheoryAttribute.Directory, program);
        var values = role == "gateway" ? GatewayValues : ManagerValues;
        var store = NewStore();
        var document = NewSite(role);
        var result = store.Test(document, exe);
        Assert.True(result.IsValid, result.Message);
        Assert.Contains("configuration OK", result.Message);
        Assert.Empty(EnvSchema.FindProblems(document, role));
        foreach (var field in EnvSchema.For(role).Where(field => field.Required))
        {
            document.Set(field.Key, "");
            result = store.Test(document, exe);
            Assert.False(result.IsValid);
            Assert.Contains(field.Key, result.Message);
            foreach (var secret in new[] { "JWT_SECRET", "VDI_SECRET", "OIDC_CLIENT_SECRET", "DATABASE_URL" })
                if (values.TryGetValue(secret, out var hidden)) Assert.DoesNotContain(hidden, result.Message);
            document.Set(field.Key, values[field.Key]);
        }
        Assert.False(File.Exists(document.Path + ".new"));
    }

    // ---- saving and access rules ----

    /// <summary>Stands in for "--check-config". It reads the candidate like the real program.</summary>
    private sealed class ConfigProgram : IProcessRunner
    {
        public ProcessResult Run(ProcessRequest request)
        {
            Assert.Equal(["--check-config"], request.Arguments);
            var document = EnvDocument.Read(request.Environment["STREAMIO_CONFIG_FILE"]!);
            return document.Get("REDIS_URL")!.StartsWith("redis:") ? new(0, ["\e[32mGateway", "configuration   OK\e[0m "]) : new(1, ["Invalid REDIS_URL"]);
        }

        public int RunElevated(string fileName, string commandLine) => throw new NotSupportedException();
    }

    /// <summary>Reports a real change of the access rules during the replacement.</summary>
    private sealed class ChangingSecurity(params string[] states) : IFileSecurity
    {
        private readonly Queue<string> states = new(states);
        public PathSecurity Read(string path) => new(false, "S-1-5-18", []);
        public string ReadSddl(string path) => "O:SYG:SY" + states.Dequeue();
        public void Restrict(string path, string? account, FileSystemRights rights) => throw new NotSupportedException();
    }

    private static EnvDocumentStore NewStore() => new(new ProcessRunner(), new FileSecurityAccess(), new CurrentUser());

    private static EnvDocumentStore NewSavingStore(IFileSecurity? security = null) =>
        new(new ConfigProgram(), security ?? new FileSecurityAccess(), new CurrentUser());

    [Fact]
    public void Config_check_changes_the_variable_only_for_the_child()
    {
        var before = Environment.GetEnvironmentVariable("STREAMIO_CONFIG_FILE");
        var document = NewSite("gateway");
        // Any existing file passes the check for the program. The stand-in never runs it.
        var result = NewSavingStore().Test(document, document.Path);
        Assert.Equal(new ConfigCheckResult(0, "Gateway configuration OK"), result);
        Assert.False(File.Exists(document.Path + ".new"));
        Assert.Equal(before, Environment.GetEnvironmentVariable("STREAMIO_CONFIG_FILE"));
        Assert.Contains("Missing", Assert.Throws<SetupException>(() => NewStore().Test(document, Path.Combine(work, "missing.exe"))).Message);
        Assert.Contains("Could not run", Assert.Throws<SetupException>(() => NewStore().Test(document, document.Path)).Message);
        Assert.False(File.Exists(document.Path + ".new"));
    }

    [Fact]
    public void Access_text_keeps_only_what_decides_access()
    {
        const string rules = "(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;LS)";
        var marked = rules.Replace("(A;;", "(A;ID;");
        var plain = AccessText.From($"O:BAG:BAD:P{rules}");
        Assert.Equal($"D:P{rules}", plain);
        foreach (var same in new[] { $"O:BAG:SYD:P{rules}", $"O:SYG:BAD:PAI{rules}", $"O:BAG:BAD:PARAI{rules}", $"O:BAG:BAD:P{rules}S:AI",
            $"O:BAG:BAD:P{rules}S:AI(AU;SAFA;FA;;;WD)", $"O:BAG:BAD:PAI{marked}", $"O:BAG:BAD:P{rules}(A;ID;FA;;;SY)" })
            Assert.Equal(plain, AccessText.From(same));
        foreach (var other in new[] { $"D:{rules}", $"D:AI{rules}", $"D:P{rules}(A;;FR;;;BU)", $"D:P{rules}(D;;FR;;;LS)", $"D:P(D;;FR;;;LS){rules}",
            "D:P(A;;FA;;;SY)(A;;FA;;;BA)", $"D:P{rules.Replace("FR", "FA")}", $"D:P{rules.Replace("LS", "NS")}",
            "D:P(A;;FA;;;SY)(A;;FA;;;BA)(D;;FR;;;LS)", "D:P", "" })
            Assert.NotEqual(plain, AccessText.From($"O:BAG:BA{other}"));
        Assert.NotEqual(AccessText.From("O:BAG:BAD:P"), AccessText.From("O:BAG:BA"));
    }

    [Fact]
    public void Only_administrators_or_the_saving_user_are_safe_new_owners()
    {
        var store = NewStore();
        var user = new CurrentUser().Sid;
        foreach (var owner in new[] { "S-1-5-18", "S-1-5-32-544", user, Sid }) Assert.True(store.IsSafeOwner(Sid, owner));
        Assert.False(store.IsSafeOwner("S-1-5-32-544", Sid));
        Assert.False(store.IsSafeOwner(user, "S-1-5-32-545"));
    }

    [Fact]
    public void Saving_keeps_access_rules_and_refuses_invalid_settings()
    {
        var security = new FileSecurityAccess();
        var store = NewSavingStore();
        var document = NewSite("gateway");
        var path = document.Path;
        string Access() => AccessText.From(security.ReadSddl(path));

        // A new file inherits its rules until the service is installed. Saving it must not report a change.
        var inherited = Access();
        Assert.StartsWith("D:(", inherited);
        store.Save(document, path);
        Assert.Equal(inherited, Access());

        // An explicit protected list, and an unusual group that the replacement does not keep.
        var user = WindowsIdentity.GetCurrent().User!;
        var acl = new FileSecurity();
        acl.SetAccessRuleProtection(true, false);
        foreach (var (sid, rights) in new[] { (user, FileSystemRights.FullControl), (new SecurityIdentifier("S-1-5-18"), FileSystemRights.FullControl),
            (new SecurityIdentifier("S-1-5-19"), FileSystemRights.Read) }) acl.AddAccessRule(new FileSystemAccessRule(sid, rights, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(acl);
        acl = new FileSecurity();
        acl.SetOwner(user);
        acl.SetGroup(new SecurityIdentifier("S-1-1-0"));
        new FileInfo(path).SetAccessControl(acl);
        var access = Access();
        Assert.NotEqual(inherited, access);
        Assert.Matches(@"^D:P\(.*;;;LS\)", access);
        Assert.Contains("G:WD", security.ReadSddl(path));
        store.Save(document, path);
        Assert.Equal(document.ToBytes(), File.ReadAllBytes(path));
        Assert.Equal(access, Access());
        Assert.DoesNotContain("G:WD", security.ReadSddl(path));

        var saved = File.ReadAllBytes(path);
        document.Set("REDIS_URL", "https://hidden-host/");
        Assert.Matches("^(?!.*hidden).*REDIS_URL", Assert.Throws<SetupException>(() => store.Save(document, path)).Message);
        Assert.Equal(saved, File.ReadAllBytes(path));
        store.Save(document, path, allowIncomplete: true);
        Assert.Equal("https://hidden-host/", EnvDocument.Read(path).Get("REDIS_URL"));
        Assert.Equal(access, Access());
        Assert.False(File.Exists(path + ".new"));
    }

    [Fact]
    public void Changed_access_rules_are_named_without_setting_values()
    {
        var document = NewSite("gateway");
        var store = NewSavingStore(new ChangingSecurity("D:P(A;;FA;;;SY)", "D:P(A;;FA;;;WD)"));
        var message = Assert.Throws<SetupException>(() => store.Save(document, document.Path)).Message;
        Assert.StartsWith(EnvDocumentStore.SavedWithChangedAccess, message);
        Assert.EndsWith("Before: O:S-1-5-18 D:P(A;;FA;;;SY) After: O:S-1-5-18 D:P(A;;FA;;;WD)", message);
        foreach (var secret in GatewayValues.Values.Where(value => value.Length >= 8)) Assert.DoesNotContain(secret, message);
    }

    [Fact]
    public void Another_program_s_change_is_not_overwritten()
    {
        var store = NewSavingStore();
        var document = NewSite("gateway");
        File.AppendAllText(document.Path, "# other editor\n");
        var saved = File.ReadAllBytes(document.Path);
        Assert.Contains("changed by another program", Assert.Throws<SetupException>(() => store.Save(document, document.Path)).Message);
        Assert.Equal(saved, File.ReadAllBytes(document.Path));
        File.Delete(document.Path);
        Assert.Contains("Missing", Assert.Throws<SetupException>(() => store.Save(document, document.Path)).Message);
        Assert.False(File.Exists(document.Path) || File.Exists(document.Path + ".new"));
    }

    [Fact]
    public void Restricting_a_directory_replaces_its_access_list()
    {
        // Only a directory of this test.
        var folder = Directory.CreateDirectory(Path.Combine(work, "private")).FullName;
        var security = new FileSecurityAccess();
        var acl = new DirectoryInfo(folder).GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-1-0"), FileSystemRights.Write, AccessControlType.Allow));
        new DirectoryInfo(folder).SetAccessControl(acl);
        security.Restrict(folder, @"NT AUTHORITY\LOCAL SERVICE", FileSystemRights.ReadAndExecute);
        var access = AccessText.From(security.ReadSddl(folder));
        // The owner can always restore the inherited rules, which the cleanup needs.
        acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(false, false);
        new DirectoryInfo(folder).SetAccessControl(acl);
        Assert.StartsWith("D:P(", access);
        Assert.Equal(["(A;OICI;0x1200a9;;;LS", "(A;OICI;FA;;;BA", "(A;OICI;FA;;;SY"], access["D:P".Length..].Split(')', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
    }

    // ---- WINDOWS_USERS and secrets ----

    [Fact]
    public void Windows_users_round_trip_on_one_line()
    {
        const string odd = $"<a>&'\"\\ {Chinese}";
        foreach (var subjects in new string[][] { [], ["one"], [odd], ["one", odd, "2020-01-01"] })
        {
            var users = subjects.Select((subject, index) => new WindowsUser(subject, $"S-1-5-21-1-2-3-{1001 + index}")).ToList();
            var json = WindowsUsers.Format(users);
            Assert.Matches(@"^\[[^\r\n]*\]\z", json);
            Assert.Equal(users, WindowsUsers.Parse(json));
        }
        Assert.Equal("""[{"sub":"中文","sid":"x"}]""", WindowsUsers.Format([new(Chinese, "x")]));
        Assert.Empty(WindowsUsers.Parse(" "));
    }

    [Theory]
    [InlineData("""{"sub":"a","sid":"b"}""")]
    [InlineData("""[{"sub":"a"}]""")]
    [InlineData("""[{"sub":"a","sid":"b","x":1}]""")]
    [InlineData("""[{"sub":"a","sub":"b"}]""")]
    [InlineData("""[{"sub":1,"sid":"b"}]""")]
    [InlineData("""[{"sub":null,"sid":"b"}]""")]
    [InlineData("[null]")]
    [InlineData("[")]
    [InlineData("x")]
    public void Windows_users_that_would_lose_data_are_refused(string json) =>
        Assert.Contains("must be a JSON array", Assert.Throws<SetupException>(() => WindowsUsers.Parse(json)).Message);

    [Fact]
    public void Secrets_are_random_hexadecimal()
    {
        var first = Secrets.Generate();
        Assert.Matches(@"^[0-9a-f]{64}\z", first);
        Assert.NotEqual(first, Secrets.Generate());
    }

    // ---- service-config.cmd ----

    private static readonly string Source = File.ReadAllText(Path.Combine(Repository.DeployDirectory, "service-config.cmd"));

    private (ServiceConfigFile Config, string Path) NewConfig(string content)
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(work, $"cmd ! (& {Chinese})")).FullName, "service-config.cmd");
        File.WriteAllText(path, content, Encoding.Latin1);
        return (new ServiceConfigFile(new ProcessRunner(), path), path);
    }

    private static Dictionary<string, string> Change(string key, string value) => new() { [key] = value };

    [Fact]
    public void Service_config_edits_change_only_their_lines()
    {
        Assert.DoesNotMatch("(?<!\r)\n", Source);
        var (config, path) = NewConfig(Source);
        var values = config.Read();
        Assert.Equal(ServiceConfigFile.Keys, values.Keys);
        Assert.Equal("8080", values["GATEWAY_PORT"]);
        Assert.Equal("gateway manager", values["STREAMIO_ROLES"]);
        Assert.Equal("LocalSubnet", values["STREAMIO_CLIENTS"]);
        Assert.Equal("", values["STREAMIO_DEPENDENCY_SERVICES"]);
        Assert.Equal($@"{Environment.GetEnvironmentVariable("ProgramData")}\Streamio", values["STREAMIO_DATA"]);
        config.Write(Change("GATEWAY_PORT", "8088"));
        Assert.Equal(Source.Replace("GATEWAY_PORT=8080", "GATEWAY_PORT=8088"), File.ReadAllText(path));
        // The manager takes the old gateway port in the same change, so only the final values count.
        config.Write(new Dictionary<string, string> { ["GATEWAY_PORT"] = "8100", ["SESSION_MANAGER_PORT"] = "8088" });
        config.Write(new Dictionary<string, string>
        {
            ["STREAMIO_DEPENDENCY_SERVICES"] = "postgresql-x64-16 MSSQL$SITE", ["STREAMIO_ROLES"] = "manager", ["STREAMIO_CLIENTS"] = "192.0.2.0/24",
        });
        values = config.Read();
        Assert.Equal("postgresql-x64-16 MSSQL$SITE", values["STREAMIO_DEPENDENCY_SERVICES"]);
        Assert.Equal("manager", values["STREAMIO_ROLES"]);
        Assert.Equal("192.0.2.0/24", values["STREAMIO_CLIENTS"]);
        Assert.Equal("8088", values["SESSION_MANAGER_PORT"]);
    }

    [Fact]
    public void Older_service_config_gets_missing_lines_and_keeps_foreign_bytes()
    {
        var old = string.Join("\r\n", Source.Split("\r\n").Where(line =>
            !line.Contains("STREAMIO_ROLES") && !line.Contains("DEPENDENCY_SERVICES") && !line.Contains("start-streamio")))
            .Replace("@echo off", "@echo off\r\nrem GATEWAY_PORT=1 site note \u00A4\u00E5");
        var (config, path) = NewConfig(old);
        Assert.Equal("", config.Read()["STREAMIO_ROLES"]);
        config.Write(new Dictionary<string, string> { ["STREAMIO_DEPENDENCY_SERVICES"] = "Redis", ["STREAMIO_ROLES"] = "gateway" });
        Assert.Equal(old.Replace("exit /b 0", "set \"STREAMIO_ROLES=gateway\"\r\nset \"STREAMIO_DEPENDENCY_SERVICES=Redis\"\r\nexit /b 0"),
            File.ReadAllText(path, Encoding.Latin1));
    }

    [Fact]
    public void Service_config_refuses_values_that_cmd_could_interpret()
    {
        var (config, path) = NewConfig(Source);
        foreach (var (key, value) in new[]
        {
            ("GATEWAY_PORT", "8080\" & echo PWNED & rem \""), ("GATEWAY_PORT", "%PATH%"), ("GATEWAY_PORT", "8080^"), ("GATEWAY_PORT", "8080\n"),
            ("GATEWAY_PORT", "8080\r\necho PWNED"), ("GATEWAY_PORT", ""), ("GATEWAY_PORT", "0"), ("GATEWAY_PORT", "65536"), ("GATEWAY_PORT", "9001"),
            ("GATEWAY_PORT", "9100"), ("SESSION_MANAGER_PORT", "8080"), ("STREAMIO_CLIENTS", "LocalSubnet\0"), ("STREAMIO_CLIENTS", "LocalSubnet\u200D"),
            ("STREAMIO_CLIENTS", "0.0.0.0/0"), ("STREAMIO_CLIENTS", "192.0.2.0/33"), ("STREAMIO_CLIENTS", "192.0.2"), ("STREAMIO_CLIENTS", "::1"),
            ("STREAMIO_CLIENTS", ""), ("STREAMIO_ROLES", ""), ("STREAMIO_ROLES", "gateway gateway"), ("STREAMIO_ROLES", "local"),
            ("STREAMIO_ROLES", "manager\n"), ("STREAMIO_DEPENDENCY_SERVICES", "a&b"), ("STREAMIO_DEPENDENCY_SERVICES", "a*"),
            ("STREAMIO_DEPENDENCY_SERVICES", "a\n"), ("STREAMIO_DATA", @"C:\Other"), ("PATH", "x"), ("gateway_port", "8081"),
        })
        {
            Assert.Contains("Invalid value", Assert.Throws<SetupException>(() => config.Write(Change(key, value))).Message);
            Assert.Equal(Source, File.ReadAllText(path));
        }
    }

    [Fact]
    public void Hand_edited_service_config_is_left_alone()
    {
        const string line = "set \"GATEWAY_PORT=8080\"";
        foreach (var replacement in new[] { $"{line}\r\n{line}", "set GATEWAY_PORT=8080", $"{line} & rem x", $"if defined X {line}", "set /a \"GATEWAY_PORT = 8080\"" })
        {
            var edited = Source.Replace(line, replacement);
            var (config, path) = NewConfig(edited);
            Assert.Contains("Use a text editor", Assert.Throws<SetupException>(() => config.Write(Change("GATEWAY_PORT", "8081"))).Message);
            Assert.Equal(edited, File.ReadAllText(path));
        }
        // The line is standard but cmd never reaches it, so the read-back must restore the file.
        var unreachable = Source.Replace(line, $"exit /b 0\r\n{line}");
        var (last, lastPath) = NewConfig(unreachable);
        Assert.Contains("Restored", Assert.Throws<SetupException>(() => last.Write(Change("GATEWAY_PORT", "8081"))).Message);
        Assert.Equal(unreachable, File.ReadAllText(lastPath));
    }

    // ---- logs ----

    [Fact]
    public void Log_tail_reads_a_file_that_is_being_written()
    {
        var log = Path.Combine(work, "service.log");
        using var writer = new FileStream(log, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        Assert.Empty(LogTail.Read(log, 5));
        writer.Write(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(1, 40000).Select(number => $"line {number} {Chinese}\r\n"))));
        writer.Flush();
        Assert.Equal([$"line 39998 {Chinese}", $"line 39999 {Chinese}", $"line 40000 {Chinese}"], LogTail.Read(log, 3));
        var all = LogTail.Read(log, 100000);
        Assert.True(all.Count > 100);
        Assert.Matches(@"^line \d+ ", all[0]);
    }
}

/// <summary>Runs only after "cargo build --release", as in the release workflow.</summary>
public sealed class ReleaseBuildTheoryAttribute : TheoryAttribute
{
    public static string Directory { get; } =
        Environment.GetEnvironmentVariable("STREAMIO_TEST_PROGRAMS") ?? Path.Combine(Repository.Root, @"target\release");

    public ReleaseBuildTheoryAttribute()
    {
        if (!File.Exists(Path.Combine(Directory, "streamio-gateway.exe"))) Skip = $"No release build in {Directory}";
    }
}
