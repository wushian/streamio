using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using StreamioSetup.Core;

namespace StreamioSetup.Window;

/// <summary>Starts the setup window, or its self-test.</summary>
internal static class WindowHost
{
    public const string Elevated = "--elevated";
    public const string SelfTestOption = "--self-test";

    private const uint IconError = 0x10;

    public static int Run(string[] arguments, string root)
    {
        var selfTest = arguments is [SelfTestOption, ..];
        if (selfTest) CommandConsole.Attach();
        try
        {
            var host = SetupHost.CreateForWindows(root, System.IO.TextWriter.Null);
            if (selfTest)
            {
                RunSelfTest(host, arguments.ElementAtOrDefault(1));
                Console.WriteLine("UI self-test OK");
                return 0;
            }
            if (!host.User.IsAdministrator)
            {
                // Without UAC, runas can return an ordinary process. Do not start another one forever.
                if (arguments is [Elevated, ..]) throw new SetupException("Administrator rights are required.");
                using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, Elevated) { UseShellExecute = true, Verb = "runas" });
                return 0;
            }
            return Show(host);
        }
        catch (Exception error)
        {
            var text = $"Streamio setup could not continue. {error.Message}\n\n" +
                "streamio-ui-legacy.cmd opens the PowerShell version of this window. start-streamio.cmd offers the same setup without a window.";
            if (selfTest) Console.WriteLine($"{text}\n{error}");
            // Not the WPF message box, because WPF itself can be the part that is missing.
            else MessageBoxW(0, text, "Streamio setup", IconError);
            return 1;
        }
    }

    // The WPF assemblies are loaded when these methods are compiled, inside the try block above.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Show(SetupHost host)
    {
        var application = new Application();
        var window = new MainWindow(new SetupWorkspace(host), selfTest: false);
        application.DispatcherUnhandledException += (_, failure) =>
        {
            failure.Handled = true;
            window.ShowError(failure.Exception);
        };
        application.Run(window);
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunSelfTest(SetupHost host, string? imageDirectory) => SelfTest.Run(host, imageDirectory);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint type);
}
