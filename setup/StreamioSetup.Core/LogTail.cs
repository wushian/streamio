using System.Text;

namespace StreamioSetup.Core;

public static class LogTail
{
    private const int MaximumBytes = 262144;

    /// <summary>The last lines of a log, from at most its last 256 KiB.</summary>
    public static IReadOnlyList<string> Read(string path, int count)
    {
        // NSSM keeps the log open and renames it on rotation, so share every kind of access.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var size = (int)Math.Min(stream.Length, MaximumBytes);
        var partial = size < stream.Length;
        stream.Seek(-size, SeekOrigin.End);
        var buffer = new byte[size];
        var read = stream.ReadAtLeast(buffer, size, throwOnEndOfStream: false);
        var lines = ConfigLines.Split(Encoding.UTF8.GetString(buffer, 0, read));
        if (partial && lines.Count > 1) lines.RemoveAt(0);
        return lines.TakeLast(count).Select(line => line.Text).ToList();
    }
}
