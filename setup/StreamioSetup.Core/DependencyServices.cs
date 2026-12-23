namespace StreamioSetup.Core;

/// <summary>Existing Windows services, such as PostgreSQL, that the administrator listed in service-config.cmd.</summary>
public sealed class DependencyServices(SetupHost host)
{
    public IReadOnlyList<string> GetNames()
    {
        var names = host.Variable("STREAMIO_DEPENDENCY_SERVICES").Trim();
        if (!ServiceConfigFile.IsValid("STREAMIO_DEPENDENCY_SERVICES", names))
            throw new SetupException("Invalid STREAMIO_DEPENDENCY_SERVICES in service-config.cmd. Use service names separated by one space.");
        return names.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Starts only what is listed. Never changes a startup type.</summary>
    public void Start()
    {
        foreach (var name in GetNames())
        {
            var state = GetState(name);
            if (state == ServiceState.Running) continue;
            if (state is ServiceState.Missing or ServiceState.Disabled)
                throw new SetupException($"Dependency service {name} is {state}. Install or enable it, or correct STREAMIO_DEPENDENCY_SERVICES.");
            host.Write($"Starting {name}");
            if (state == ServiceState.Stopped)
            {
                var code = host.Run(host.InSystem("sc.exe"), ProcessOutput.Discard, "start", name).ExitCode;
                if (code != 0) throw new SetupException($"Could not start dependency service {name} (exit code {code}).");
            }
            for (var attempt = 0; attempt < 30 && GetState(name) != ServiceState.Running; attempt++)
                host.Clock.Sleep(TimeSpan.FromSeconds(1));
            if (GetState(name) != ServiceState.Running)
                throw new SetupException($"Dependency service {name} did not reach Running in 30 seconds.");
        }
    }

    internal ServiceState GetState(string name) => host.Services.Query(name).State;
}
