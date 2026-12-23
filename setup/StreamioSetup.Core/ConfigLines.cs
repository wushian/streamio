namespace StreamioSetup.Core;

/// <summary>One line of a settings file with its original line ending.</summary>
public sealed class ConfigLine
{
    public required string Text { get; set; }
    public required string Ending { get; set; }
    public ConfigLineKind Kind { get; internal set; }
    public string? Key { get; internal set; }
    public string? Value { get; internal set; }
}

public enum ConfigLineKind { Unclassified, Blank, Comment, Invalid, Setting }

internal static class ConfigLines
{
    /// <summary>Same line rules as str::lines in types/src/service_config.rs.</summary>
    public static List<ConfigLine> Split(string text)
    {
        var lines = new List<ConfigLine>();
        for (var start = 0; start < text.Length;)
        {
            var end = text.IndexOf('\n', start);
            if (end < 0)
            {
                lines.Add(new ConfigLine { Text = text[start..], Ending = "" });
                break;
            }
            var crlf = end > start && text[end - 1] == '\r';
            lines.Add(new ConfigLine { Text = text[start..(crlf ? end - 1 : end)], Ending = crlf ? "\r\n" : "\n" });
            start = end + 1;
        }
        return lines;
    }

    public static string MainEnding(IReadOnlyCollection<ConfigLine> lines) =>
        lines.Count(line => line.Ending.Length == 1) > lines.Count(line => line.Ending.Length == 2) ? "\n" : "\r\n";

    public static string Join(IEnumerable<ConfigLine> lines) => string.Concat(lines.Select(line => line.Text + line.Ending));
}
