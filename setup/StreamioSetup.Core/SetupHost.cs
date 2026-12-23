using System.Security.AccessControl;

namespace StreamioSetup.Core;

/// <summary>An error whose message is meant for the administrator. It must never contain a setting value.</summary>
public sealed class SetupException(string message) : Exception(message);

public enum ProcessOutput
{
    /// <summary>The child writes directly to this program's output.</summary>
    Inherit,
    Discard,
    Capture,
}

public sealed record ProcessRequest(string FileName, params IReadOnlyList<string> Arguments)
{
    /// <summary>Replaces <see cref="Arguments"/> for cmd.exe, which has its own quoting rules.</summary>
    public string? CommandLine { get; init; }
    public string WorkingDirectory { get; init; } = "";
    /// <summary>Variables changed only for the child. Null removes a variable.</summary>
    public IReadOnlyDictionary<string, string?> Environment { get; init; } = new Dictionary<string, string?>();
    public ProcessOutput Output { get; init; }
    /// <summary>Merge standard error into the captured lines. Otherwise it is inherited.</summary>
    public bool CaptureError { get; init; }
    public System.Text.Encoding? Encoding { get; init; }
    public bool CloseInput { get; init; }
    /// <summary>Leave Ctrl+C to the child, so its exit code can still be reported.</summary>
    public bool Foreground { get; init; }
}

public sealed record ProcessResult(int ExitCode, IReadOnlyList<string> Lines);

public interface IProcessRunner
{
    ProcessResult Run(ProcessRequest request);
    /// <summary>Starts a program with the "runas" verb and returns its exit code.</summary>
    int RunElevated(string fileName, string commandLine);
}

public enum ServiceState
{
    Missing, Disabled, Stopped, StartPending, StopPending, Running, ContinuePending, PausePending, Paused,
}

/// <summary><see cref="ServiceState.Disabled"/> means stopped and disabled.</summary>
public sealed record ServiceStatus(ServiceState State, int ProcessId);

public interface IServiceCatalog
{
    ServiceStatus Query(string name);
    /// <summary>Reads a value below the service key, or null when it does not exist.</summary>
    object? ReadRegistry(string service, string? subkey, string value);
}

public sealed record ProcessDetails(string Name, string? ExecutablePath, int ParentId);

public interface IProcessCatalog
{
    ProcessDetails? Find(int processId);
}

public sealed record AccessEntry(bool Allow, string Sid, FileSystemRights Rights);

public sealed record PathSecurity(bool IsLink, string OwnerSid, IReadOnlyList<AccessEntry> Entries);

public interface IFileSecurity
{
    PathSecurity Read(string path);
    /// <summary>Replaces the access list by SYSTEM and Administrators, plus an optional account. Stops inheritance.</summary>
    void Restrict(string path, string? account, FileSystemRights rights);
    /// <summary>The owner, group and access list as SDDL.</summary>
    string ReadSddl(string path);
}

public interface INetwork
{
    bool CanConnect(string host, int port);
    /// <summary>The status of a GET request without a proxy or redirects, or null without an answer.</summary>
    int? GetHttpStatus(string url);
    byte[] Download(string url, TimeSpan timeout);
}

public interface ICurrentUser
{
    bool IsAdministrator { get; }
    string Name { get; }
    string Sid { get; }
}

public interface IClock
{
    void Sleep(TimeSpan duration);
}

/// <summary>Everything the setup logic needs from the machine. Tests replace each part.</summary>
public sealed class SetupHost
{
    /// <summary>The installation directory, which contains the programs and scripts.</summary>
    public required string Root { get; init; }
    public required string SystemDirectory { get; init; }
    /// <summary>Reads a value that service-config.cmd or the caller put in the environment.</summary>
    public required Func<string, string?> GetVariable { get; init; }
    public required TextWriter Output { get; init; }
    public required IProcessRunner Processes { get; init; }
    public required IServiceCatalog Services { get; init; }
    public required IProcessCatalog ProcessCatalog { get; init; }
    public required IFileSecurity FileSecurity { get; init; }
    public required INetwork Network { get; init; }
    public required ICurrentUser User { get; init; }
    public required IClock Clock { get; init; }

    public static SetupHost CreateForWindows(string root, TextWriter output, Func<string, string?>? getVariable = null) => new()
    {
        Root = root,
        SystemDirectory = Environment.SystemDirectory,
        GetVariable = getVariable ?? Environment.GetEnvironmentVariable,
        Output = output,
        Processes = new Windows.ProcessRunner(),
        Services = new Windows.ServiceCatalog(),
        ProcessCatalog = new Windows.ProcessCatalog(),
        FileSecurity = new Windows.FileSecurityAccess(),
        Network = new Windows.Network(),
        User = new Windows.CurrentUser(),
        Clock = new Windows.SystemClock(),
    };

    public string InRoot(string file) => Path.Combine(Root, file);
    internal string InSystem(string file) => Path.Combine(SystemDirectory, file);
    internal string Variable(string name) => GetVariable(name) ?? "";
    internal string DataDirectory => Variable("STREAMIO_DATA") is { Length: > 0 } path
        ? path : throw new SetupException("Missing STREAMIO_DATA. Check service-config.cmd.");
    internal void Write(string text) => Output.WriteLine(text);

    internal void AssertAdministrator()
    {
        if (!User.IsAdministrator) throw new SetupException("Please re-run this command as Administrator.");
    }

    internal ProcessResult Run(string file, ProcessOutput output, params IReadOnlyList<string> arguments) =>
        Processes.Run(new ProcessRequest(file, arguments) { Output = output, WorkingDirectory = Root });
}
