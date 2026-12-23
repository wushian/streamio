using System.Net;
using System.Net.Sockets;
using StreamioSetup.Core;
using StreamioSetup.Core.Windows;

namespace StreamioSetup.Tests;

/// <summary>Read-only checks of the real implementations on this machine.</summary>
public sealed class WindowsTests
{
    private static readonly SetupHost Host = SetupHost.CreateForWindows(AppContext.BaseDirectory, TextWriter.Null, _ => null);

    [Fact]
    public void Real_netstat_finds_this_listener()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Assert.Equal([Environment.ProcessId], Listeners.FindOwners(Host, port));
        Assert.Throws<SetupException>(() => Listeners.AssertPortFree(Host, port));
        Assert.True(Host.Network.CanConnect("127.0.0.1", port));
        // The listener accepts but never answers.
        Assert.Null(Host.Network.GetHttpStatus($"http://127.0.0.1:{port}/"));
        listener.Stop();
        Assert.Empty(Listeners.FindOwners(Host, port));
        Assert.False(Host.Network.CanConnect("127.0.0.1", port));
        Assert.Null(Host.Network.GetHttpStatus($"http://127.0.0.1:{port}/"));
        Assert.False(Host.Network.CanConnect("missing.invalid", 1));
    }

    [Fact]
    public void Processes_have_a_path_and_a_parent()
    {
        var current = Host.ProcessCatalog.Find(Environment.ProcessId);
        Assert.NotNull(current);
        Assert.Equal(Environment.ProcessPath, current.ExecutablePath, ignoreCase: true);
        Assert.NotNull(Host.ProcessCatalog.Find(current.ParentId));
        Assert.Null(Host.ProcessCatalog.Find(-1));
    }

    [Fact]
    public void Services_have_a_state_process_and_registry_values()
    {
        var service = Host.Services.Query("RpcSs");
        Assert.Equal(ServiceState.Running, service.State);
        Assert.Equal("svchost", Host.ProcessCatalog.Find(service.ProcessId)?.Name);
        Assert.Equal(new ServiceStatus(ServiceState.Missing, 0), Host.Services.Query($"Missing{Guid.NewGuid():N}"));
        Assert.Contains("svchost", (string)Host.Services.ReadRegistry("RpcSs", null, "ImagePath")!, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<string[]>(Host.Services.ReadRegistry("RpcSs", null, "DependOnService"));
        Assert.Null(Host.Services.ReadRegistry("RpcSs", "Parameters", "Missing"));
        Assert.Null(Host.Services.ReadRegistry("MissingService", "Parameters", "Application"));
    }

    [Fact]
    public void Programs_get_separate_arguments_environment_and_directory()
    {
        var result = Host.Processes.Run(new ProcessRequest(Host.InSystem("cmd.exe"))
        {
            CommandLine = "/d /c \"echo %SETUP_TEST%& cd& echo problem 1>&2& exit 7\"",
            Environment = new Dictionary<string, string?> { ["SETUP_TEST"] = "value" },
            WorkingDirectory = Host.SystemDirectory, Output = ProcessOutput.Capture, CaptureError = true, CloseInput = true,
        });
        Assert.Equal(7, result.ExitCode);
        Assert.Equal(["problem", "value", Host.SystemDirectory], result.Lines.Select(line => line.Trim()).Order(StringComparer.OrdinalIgnoreCase)
            .OrderBy(line => line.Contains('\\')), StringComparer.OrdinalIgnoreCase);
        Assert.Null(Environment.GetEnvironmentVariable("SETUP_TEST"));
        // Exit code 1 only when the quoted text arrives as one argument that matches nothing.
        Assert.Equal(1, Host.Run(Host.InSystem("findstr.exe"), ProcessOutput.Discard, "/c:no such text", Path.Combine(Host.SystemDirectory, @"drivers\etc\hosts")).ExitCode);
    }
}
