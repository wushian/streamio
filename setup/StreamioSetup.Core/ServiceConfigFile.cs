using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace StreamioSetup.Core;

/// <summary>Reads and writes service-config.cmd, which every .cmd entry point calls.</summary>
public sealed partial class ServiceConfigFile(IProcessRunner processes, string path)
{
    private readonly string full = Path.GetFullPath(path);

    public static IReadOnlyList<string> Keys { get; } =
    [
        "STREAMIO_DATA", "GATEWAY_PORT", "SESSION_MANAGER_PORT", "STREAMIO_LOCAL_PORT",
        "STREAMIO_CLIENTS", "STREAMIO_ROLES", "STREAMIO_DEPENDENCY_SERVICES",
    ];

    /// <summary>Lets cmd evaluate the file, so the result is what every entry point sees.</summary>
    public IReadOnlyDictionary<string, string> Read() => ReadValues();

    private Dictionary<string, string> ReadValues()
    {
        if (!File.Exists(full)) throw new SetupException($"Missing {full}");
        // Do not mistake an inherited variable for a line in the file.
        var clear = string.Join(" & ", Keys.Select(key => $"set \"{key}=\""));
        var result = processes.Run(new ProcessRequest(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            CommandLine = $"/d /u /v:off /s /c \"{clear} & call \".\\{Path.GetFileName(full)}\" >nul 2>nul && set\"",
            WorkingDirectory = Path.GetDirectoryName(full)!,
            Output = ProcessOutput.Capture,
            Encoding = Encoding.Unicode,
            CloseInput = true,
        });
        if (result.ExitCode != 0) throw new SetupException($"{full} failed with exit code {result.ExitCode}.");
        var values = Keys.ToDictionary(key => key, _ => "", StringComparer.OrdinalIgnoreCase);
        foreach (var line in result.Lines)
        {
            var equals = line.IndexOf('=');
            if (equals > 0 && values.ContainsKey(line[..equals])) values[line[..equals]] = line[(equals + 1)..];
        }
        return values;
    }

    /// <summary>An elevated cmd runs this file, so only known shapes are allowed.</summary>
    /// <param name="all">The other values, to reject a port that is used twice.</param>
    public static bool IsValid(string key, string value, IReadOnlyDictionary<string, string>? all = null)
    {
        if (!SafeText().IsMatch(value)) return false;
        switch (key)
        {
            case "GATEWAY_PORT" or "SESSION_MANAGER_PORT" or "STREAMIO_LOCAL_PORT":
                if (!Port.TryParse(value, out var port)) return false;
                if (key == "GATEWAY_PORT") return !Port.IsDesktop(port) && value != Other("SESSION_MANAGER_PORT");
                return key != "SESSION_MANAGER_PORT" || value != Other("GATEWAY_PORT");
            case "STREAMIO_CLIENTS":
                return value.Equals("LocalSubnet", StringComparison.OrdinalIgnoreCase) || ClientAddress.IsValid(value, allowSubnet: true);
            case "STREAMIO_ROLES": return Roles().IsMatch(value);
            case "STREAMIO_DEPENDENCY_SERVICES": return ServiceNames().IsMatch(value);
            default: return false;
        }

        string? Other(string name) => all is not null && all.TryGetValue(name, out var other) ? other : null;
    }

    /// <summary>Changes only the lines of the given settings, and restores the file when cmd does not see the new values.</summary>
    public void Write(IReadOnlyDictionary<string, string> changes)
    {
        var expected = ReadValues();
        foreach (var (key, value) in changes) if (expected.ContainsKey(key)) expected[key] = value;
        foreach (var (key, value) in changes)
            if (!IsValid(key, value, expected)) throw new SetupException($"Invalid value for {key}. Nothing was saved.");
        var original = File.ReadAllBytes(full);
        // Latin-1 maps every byte to one character, so untouched lines keep their exact bytes.
        var lines = ConfigLines.Split(Encoding.Latin1.GetString(original));
        // Fixed key order makes the inserted lines predictable.
        foreach (var key in Keys.Where(changes.ContainsKey)) Assign(lines, key, expected[key]);
        try
        {
            File.WriteAllBytes(full, Encoding.Latin1.GetBytes(ConfigLines.Join(lines)));
            var actual = ReadValues();
            foreach (var key in Keys)
                if (actual[key] != expected[key]) throw new SetupException($"{key} did not take effect.");
        }
        catch (Exception error)
        {
            File.WriteAllBytes(full, original);
            throw new SetupException($"Restored {full}. {error.Message}");
        }
    }

    private void Assign(List<ConfigLine> lines, string key, string value)
    {
        var text = $"set \"{key}={value}\"";
        var found = lines.Where(line => !CommentLine().IsMatch(line.Text) &&
            Regex.IsMatch(line.Text, $@"(^|[^A-Za-z0-9_]){key}\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).ToList();
        if (found.Count == 1 && Regex.IsMatch(found[0].Text, $"^set \"{key}=[^\"]*\"\\z"))
        {
            found[0].Text = text;
            return;
        }
        var exit = lines.FindLastIndex(line => ExitLine().IsMatch(line.Text));
        if (found.Count > 0 || exit < 0)
            throw new SetupException($"{full} was edited into a form that cannot be updated here. Use a text editor.");
        lines.Insert(exit, new ConfigLine { Text = text, Ending = ConfigLines.MainEnding(lines) });
    }

    // Use \z because $ also accepts a final newline.
    [GeneratedRegex(@"^[A-Za-z0-9 _.$/-]*\z")]
    private static partial Regex SafeText();

    [GeneratedRegex(@"^(gateway|manager|gateway manager|manager gateway)\z")]
    private static partial Regex Roles();

    [GeneratedRegex(@"^([A-Za-z0-9_.$-]+( [A-Za-z0-9_.$-]+)*)?\z")]
    private static partial Regex ServiceNames();

    [GeneratedRegex(@"^\s*@?\s*(rem\b|::)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CommentLine();

    [GeneratedRegex(@"^\s*exit /b 0\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExitLine();
}

internal static partial class Port
{
    public static bool TryParse(string text, out int port)
    {
        port = 0;
        return Digits().IsMatch(text) && (port = int.Parse(text, System.Globalization.CultureInfo.InvariantCulture)) <= 65535;
    }

    public static int Parse(string text) => TryParse(text, out var port)
        ? port : throw new SetupException("Invalid port. Use a decimal TCP port from 1 to 65535.");

    /// <summary>The range for dynamically allocated desktop sessions.</summary>
    public static bool IsDesktop(int port) => port is >= 9001 and <= 9999;

    [GeneratedRegex(@"^[1-9][0-9]{0,4}\z")]
    private static partial Regex Digits();
}

internal static partial class ClientAddress
{
    /// <summary>Accepts a specific IPv4 address in its usual notation, or a subnet.</summary>
    public static bool IsValid(string text, bool allowSubnet)
    {
        var parts = text.Split('/');
        return parts.Length <= (allowSubnet ? 2 : 1) && IPAddress.TryParse(parts[0], out var address) &&
            address.AddressFamily == AddressFamily.InterNetwork && address.ToString() == parts[0] &&
            !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.Broadcast) &&
            (parts.Length == 1 || PrefixLength().IsMatch(parts[1]));
    }

    [GeneratedRegex(@"^([1-9]|[12][0-9]|3[0-2])\z")]
    private static partial Regex PrefixLength();
}
