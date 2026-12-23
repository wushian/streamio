namespace StreamioSetup.Core;

/// <summary>The files that the setup window shows and edits. Only files below the configured data directory are opened.</summary>
public sealed class SetupWorkspace(SetupHost host)
{
    private readonly EnvDocumentStore store = new(host);

    public string Root => host.Root;
    public string ServiceConfigPath => host.InRoot("service-config.cmd");

    /// <summary>The values of service-config.cmd, or null when it could not be read.</summary>
    public IReadOnlyDictionary<string, string>? Values { get; set; }

    public void ReadValues()
    {
        Values = null;
        Values = new ServiceConfigFile(host.Processes, ServiceConfigPath).Read();
    }

    public void SaveValues(IReadOnlyDictionary<string, string> changes) =>
        new ServiceConfigFile(host.Processes, ServiceConfigPath).Write(changes);

    /// <summary>The service.env path of a role, or null while the data directory is unknown.</summary>
    public string? GetSettingsPath(string role) => GetPath(role, "service.env");

    public bool HasSettings(string role) => File.Exists(GetSettingsPath(role));

    public ConfigCheckResult Test(EnvDocument document, string role) => store.Test(document, GetProgram(role));

    public void Save(EnvDocument document, string role, bool allowIncomplete) => store.Save(document, GetProgram(role), allowIncomplete);

    public string? GetLogPath(string role, string file) => GetPath(role, Path.Combine("logs", file));

    /// <summary>The end of a log without color codes, or the reason why there is none.</summary>
    public string ReadLog(string role, string file)
    {
        var path = GetLogPath(role, file);
        if (!File.Exists(path)) return "No log file yet.";
        try { return EnvDocumentStore.AnsiColor().Replace(string.Join("\r\n", LogTail.Read(path, 200)), ""); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return error.Message; }
    }

    private string GetProgram(string role) => host.InRoot(role == RoleContext.Gateway ? "streamio-gateway.exe" : "streamio-session-manager.exe");

    private string? GetPath(string role, string file) =>
        Values?.GetValueOrDefault("STREAMIO_DATA") is { Length: > 0 } data ? Path.Combine(data, role, file) : null;
}
