using System.Diagnostics;

namespace StreamioSetup.Core.Windows;

internal sealed class ProcessRunner : IProcessRunner
{
    public ProcessResult Run(ProcessRequest request)
    {
        var start = new ProcessStartInfo(request.FileName)
        {
            UseShellExecute = false,
            WorkingDirectory = request.WorkingDirectory,
            // Without a console here, a console program would open its own window.
            CreateNoWindow = !HasConsole(),
            RedirectStandardOutput = request.Output != ProcessOutput.Inherit,
            RedirectStandardError = request.CaptureError,
            RedirectStandardInput = request.CloseInput,
        };
        if (request.CommandLine is not null) start.Arguments = request.CommandLine;
        else foreach (var argument in request.Arguments) start.ArgumentList.Add(argument);
        if (start.RedirectStandardOutput) start.StandardOutputEncoding = request.Encoding;
        if (start.RedirectStandardError) start.StandardErrorEncoding = request.Encoding;
        foreach (var (name, value) in request.Environment)
        {
            if (value is null) start.Environment.Remove(name);
            else start.Environment[name] = value;
        }

        var lines = new List<string>();
        using var process = new Process { StartInfo = start };
        if (request.Output == ProcessOutput.Capture) process.OutputDataReceived += (_, data) => Add(data.Data);
        if (request.CaptureError) process.ErrorDataReceived += (_, data) => Add(data.Data);
        // The child shares this console and gets Ctrl+C too. Do not let it end this process before the child.
        ConsoleCancelEventHandler keepRunning = (_, cancel) => cancel.Cancel = true;
        if (request.Foreground) Console.CancelKeyPress += keepRunning;
        try
        {
            process.Start();
            if (request.CloseInput) process.StandardInput.Close();
            if (start.RedirectStandardOutput) process.BeginOutputReadLine();
            if (start.RedirectStandardError) process.BeginErrorReadLine();
            process.WaitForExit();
            return new ProcessResult(process.ExitCode, lines);
        }
        finally { if (request.Foreground) Console.CancelKeyPress -= keepRunning; }

        void Add(string? line)
        {
            if (line is not null) lock (lines) lines.Add(line);
        }
    }

    public int RunElevated(string fileName, string commandLine)
    {
        using var process = Process.Start(new ProcessStartInfo(fileName, commandLine) { UseShellExecute = true, Verb = "runas" })
            ?? throw new SetupException("Could not start an elevated process.");
        process.WaitForExit();
        return process.ExitCode;
    }

    private static bool HasConsole() => NativeMethods.GetConsoleProcessList(new uint[1], 1) != 0;
}
