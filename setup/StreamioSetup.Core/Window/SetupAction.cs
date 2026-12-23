using System.Diagnostics;
using System.Text.RegularExpressions;

namespace StreamioSetup.Core;

public sealed record SetupActionResult(int ExitCode, IReadOnlyList<string> Lines);

/// <summary>One run of a .cmd entry point for the setup window. Only fixed files and harmless arguments are accepted.</summary>
public sealed partial class SetupAction
{
    private static readonly string[] Files =
        ["start-streamio.cmd", "service-control.cmd", "install-service.cmd", "add-firewall-rule.cmd", "remove-firewall-rule.cmd"];

    private readonly string root;

    public SetupAction(string root, string file, params IReadOnlyList<string> tokens)
    {
        if (!Files.Contains(file)) throw new SetupException("Unsupported action.");
        // Callers pass fixed words or validated values. Refuse anything else that cmd could interpret.
        if (!tokens.All(token => SafeToken().IsMatch(token))) throw new SetupException("Unsupported action argument.");
        this.root = root;
        var arguments = string.Join(' ', tokens);
        Label = $"{file} {arguments}".Trim();
        CommandLine = $"/d /v:off /s /c \"\"{Path.Combine(root, file)}\" {arguments} 2>&1\"";
    }

    public string Label { get; }
    internal string CommandLine { get; }

    /// <summary>
    /// Starts the script, or throws when that fails. The task ends with the script.
    /// Lines arrive on the caller's synchronization context.
    /// </summary>
    public Task<SetupActionResult> Start(Action<string> onLine)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), CommandLine)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = OemEncoding.Get(),
        };
        start.Environment["STREAMIO_NO_PAUSE"] = "1";
        start.Environment["RUN_CONSOLE_NO_PAUSE"] = "1";
        var process = Process.Start(start) ?? throw new SetupException($"Could not run {Label}");
        return Read(process, onLine);
    }

    private static async Task<SetupActionResult> Read(Process process, Action<string> onLine)
    {
        using (process)
        {
            // Let the caller announce the action before its first line arrives.
            await Task.Yield();
            process.StandardInput.Close();
            var lines = new List<string>();
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                lines.Add(line);
                onLine(line);
            }
            await process.WaitForExitAsync();
            return new SetupActionResult(process.ExitCode, lines);
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9./]+\z")]
    private static partial Regex SafeToken();
}

/// <summary>A button of one role on the Overview page.</summary>
public sealed record RoleAction(string Name, string Label, bool IsPrimary = false)
{
    /// <summary>The actions that make sense in a service state, in display order. At most one is primary.</summary>
    /// <param name="status">Null when the state is unknown. Then every action is offered.</param>
    public static IReadOnlyList<RoleAction> GetAvailable(string? status)
    {
        RoleAction start = new("start", "Start"), stop = new("stop", "Stop"), restart = new("restart", "Restart");
        RoleAction check = new("check", "Check config"), reinstall = new("install", "Reinstall");
        return status switch
        {
            nameof(ServiceState.Missing) => [new("install", "Install", true), check],
            nameof(ServiceState.Stopped) or nameof(ServiceState.Disabled) => [start with { IsPrimary = true }, check, reinstall],
            nameof(ServiceState.Running) => [restart, stop, check, reinstall],
            _ => [start, restart, stop, check, reinstall],
        };
    }

    /// <summary>The question to ask first, or null when the action interrupts nobody.</summary>
    /// <param name="installed">True also when the state is unknown.</param>
    public static string? GetQuestion(string role, string action, bool installed)
    {
        var verb = action switch { "install" => "Reinstall", "stop" => "Stop", "restart" => "Restart", _ => null };
        if (!installed || verb is null) return null;
        var effect = role == RoleContext.Manager
            ? "All managed desktop streams on this host will end." : "Connected browsers will be interrupted.";
        return $"{verb} the {role} service? {effect}";
    }

    public static SetupAction Create(string root, string role, string action) => action == "install"
        ? new SetupAction(root, "install-service.cmd", role)
        : new SetupAction(root, "service-control.cmd", action, role);
}
