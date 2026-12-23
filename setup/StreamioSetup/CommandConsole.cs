using System.IO;
using System.Runtime.InteropServices;
using StreamioSetup.Core;

namespace StreamioSetup;

/// <summary>Gives this GUI-subsystem program the output of the console program or script that started it.</summary>
internal static class CommandConsole
{
    private const int StandardInput = -10;
    private const int StandardOutput = -11;
    private const int StandardError = -12;
    private const uint ParentProcess = uint.MaxValue;

    /// <summary>Call this before anything else uses <see cref="Console"/>.</summary>
    public static void Attach()
    {
        int[] streams = [StandardInput, StandardOutput, StandardError];
        // Windows passes only redirected handles to a GUI program. AttachConsole may replace them, so put them back.
        var inherited = streams.Select(stream => (Stream: stream, Handle: GetStdHandle(stream)))
            .Where(item => IsUsable(item.Handle)).ToList();
        // Attach even with redirected output. Child programs then share the console instead of opening a window, and get Ctrl+C.
        AttachConsole(ParentProcess);
        foreach (var (stream, handle) in inherited) SetStdHandle(stream, handle);

        // Callers that read this output decode it with the OEM code page. Getting it also lets Console use code pages.
        var encoding = OemEncoding.Get();
        if (Console.IsOutputRedirected) Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), encoding) { AutoFlush = true });
    }

    private static bool IsUsable(nint handle) => handle is not (0 or -1) && GetFileType(handle) != 0;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetStdHandle(int stream);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetStdHandle(int stream, nint handle);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(nint handle);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);
}
