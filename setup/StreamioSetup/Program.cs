using System.IO;
using System.Reflection;
using StreamioSetup.Core;
using StreamioSetup.Window;

namespace StreamioSetup;

internal static class Program
{
    [STAThread]
    private static int Main(string[] arguments)
    {
        var root = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        // Every other first argument is a command line operation.
        return arguments is [] or [WindowHost.Elevated or WindowHost.SelfTestOption, ..]
            ? WindowHost.Run(arguments, root) : RunCommand(arguments, root);
    }

    /// <summary>No WPF type may appear on this path, so the WPF assemblies are never loaded.</summary>
    private static int RunCommand(string[] arguments, string root)
    {
        CommandConsole.Attach();
        var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        return new SetupCommand(SetupHost.CreateForWindows(root, Console.Out), version).Run(arguments);
    }
}
