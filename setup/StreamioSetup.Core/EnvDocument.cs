using System.Text;
using System.Text.RegularExpressions;

namespace StreamioSetup.Core;

/// <summary>
/// A service.env file. Only edited lines change. Everything else keeps its exact bytes.
/// The service programs decide whether the configuration is valid.
/// </summary>
public sealed partial class EnvDocument
{
    private const char ByteOrderMark = '\uFEFF';
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly List<ConfigLine> lines;
    private readonly string prefix;

    private EnvDocument(string path, byte[] bytes, string prefix, List<ConfigLine> lines)
    {
        Path = path;
        Bytes = bytes;
        this.prefix = prefix;
        this.lines = lines;
    }

    public string Path { get; }
    /// <summary>The bytes on disk when the document was read or last saved.</summary>
    public byte[] Bytes { get; internal set; }
    public bool HasBom => prefix.Length > 0;
    public IReadOnlyList<ConfigLine> Lines => lines;

    public static EnvDocument Read(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        var bytes = File.ReadAllBytes(full);
        string text;
        try { text = StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw new SetupException($"{full} is not valid UTF-8."); }
        var content = text.TrimStart(ByteOrderMark);
        var lines = ConfigLines.Split(content);
        foreach (var line in lines) Classify(line);
        return new EnvDocument(full, bytes, text[..(text.Length - content.Length)], lines);
    }

    private static void Classify(ConfigLine line)
    {
        var equals = line.Text.IndexOf('=');
        if (string.IsNullOrWhiteSpace(line.Text)) line.Kind = ConfigLineKind.Blank;
        else if (line.Text.TrimStart()[0] == '#') line.Kind = ConfigLineKind.Comment;
        else if (equals < 0 || line.Text.AsSpan(equals).IndexOfAny('\0', '\r') >= 0) line.Kind = ConfigLineKind.Invalid;
        else
        {
            line.Kind = ConfigLineKind.Setting;
            line.Key = line.Text[..equals];
            line.Value = line.Text[(equals + 1)..];
        }
    }

    public byte[] ToBytes() => StrictUtf8.GetBytes(prefix + ConfigLines.Join(lines));

    private ConfigLine? Find(string key) => lines.Find(line => line.Kind == ConfigLineKind.Setting && line.Key == key);

    /// <summary>The first value of a setting, or null when there is no such line.</summary>
    public string? Get(string key) => Find(key)?.Value;

    public void Set(string key, string value)
    {
        if (!SettingName().IsMatch(key)) throw new SetupException("Invalid setting name.");
        if (value.AsSpan().IndexOfAny('\0', '\n', '\r') >= 0) throw new SetupException($"{key} must stay on one line.");
        var line = Find(key);
        if (line is null)
        {
            var main = ConfigLines.MainEnding(lines);
            var ending = main;
            if (lines.Count > 0 && lines[^1].Ending.Length == 0)
            {
                // A file without a final newline keeps that style after the new last line.
                lines[^1].Ending = main;
                ending = "";
            }
            line = new ConfigLine { Text = "", Ending = ending, Kind = ConfigLineKind.Setting, Key = key };
            lines.Add(line);
        }
        line.Value = value;
        line.Text = $"{key}={value}";
    }

    public void Remove(string key) => lines.RemoveAll(line => line.Kind == ConfigLineKind.Setting && line.Key == key);

    [GeneratedRegex(@"^[A-Z][A-Z0-9_]*\z")]
    private static partial Regex SettingName();
}

public enum EnvFieldKind { Text, Secret, Url, Uuid, Users, Number }

public sealed record EnvField(string Key, bool Required, bool Masked, EnvFieldKind Kind);

public sealed record EnvGroup(string Title, string Hint, IReadOnlyList<EnvField> Fields);

/// <summary>A format hint for an editor. Key is null when the line is not a known setting.</summary>
public sealed record EnvProblem(int Line, string? Key, string Text);

/// <summary>Layout only. Names and required flags mirror types/src/service_config.rs.</summary>
public static class EnvSchema
{
    private const string SharedSecret = "The gateway and every session manager need the same VDI_SECRET.";

    private static readonly EnvGroup[] Gateway =
    [
        new("Secrets", SharedSecret,
            [new("JWT_SECRET", true, true, EnvFieldKind.Secret), new("VDI_SECRET", true, true, EnvFieldKind.Secret)]),
        new("Data stores", "Connection strings may contain passwords, so they stay hidden.",
            [new("DATABASE_URL", true, true, EnvFieldKind.Url), new("REDIS_URL", true, true, EnvFieldKind.Url)]),
        new("Sign-in (OIDC)", "The identity provider that browser users sign in with.",
        [
            new("OIDC_ISSUER_URL", true, false, EnvFieldKind.Url), new("OIDC_CLIENT_ID", true, false, EnvFieldKind.Text),
            new("OIDC_CLIENT_SECRET", true, true, EnvFieldKind.Text), new("OIDC_REDIRECT_URI", true, false, EnvFieldKind.Url),
        ]),
        new("Access", "The public address of this gateway and who may open the admin panel.",
            [new("GATEWAY_ORIGIN", true, false, EnvFieldKind.Url), new("ADMIN_SUBS", false, false, EnvFieldKind.Text)]),
    ];

    private static readonly EnvGroup[] Manager =
    [
        new("Secrets", SharedSecret, [new("VDI_SECRET", true, true, EnvFieldKind.Secret)]),
        new("This host", "How the gateway identifies this host. The ID is created once and stays the same.",
            [new("HOST_ID", true, false, EnvFieldKind.Uuid), new("HOST_LABEL", false, false, EnvFieldKind.Text)]),
        new("Connections", "Where this host finds the gateway, and where the gateway finds this session manager.",
            [new("GATEWAY_URL", true, false, EnvFieldKind.Url), new("SESSION_MANAGER_URL", true, false, EnvFieldKind.Url)]),
        new("Users and limits", "Which Windows account each signed-in user gets, and how many desktops may run at once.",
            [new("WINDOWS_USERS", true, false, EnvFieldKind.Users), new("MAX_SESSIONS", false, false, EnvFieldKind.Number)]),
    ];

    /// <summary>The settings of a role as an editor shows them. Every setting belongs to exactly one group.</summary>
    public static IReadOnlyList<EnvGroup> GroupsFor(string role) => role switch
    {
        "gateway" => Gateway,
        "manager" => Manager,
        _ => throw new SetupException("Expected gateway or manager."),
    };

    public static IReadOnlyList<EnvField> For(string role) => [.. GroupsFor(role).SelectMany(group => group.Fields)];

    /// <summary>
    /// A line that is not a known setting may hold a misplaced secret, so it is reported by number only.
    /// </summary>
    public static IReadOnlyList<EnvProblem> FindProblems(EnvDocument document, string role)
    {
        var known = For(role).Select(field => field.Key).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var problems = new List<EnvProblem>();
        for (var index = 0; index < document.Lines.Count; index++)
        {
            var line = document.Lines[index];
            var number = index + 1;
            if (line.Kind == ConfigLineKind.Invalid) problems.Add(new(number, null, $"Line {number} is not KEY=value."));
            if (line is not { Kind: ConfigLineKind.Setting, Key: { } key, Value: { } value }) continue;
            if (!known.Contains(key)) problems.Add(new(number, null, $"Line {number} has an unknown setting name."));
            else if (!seen.Add(key)) problems.Add(new(number, key, $"Line {number} repeats {key}."));
            else if (value.Trim().Length != value.Length)
                problems.Add(new(number, key, $"{key} has leading or trailing spaces on line {number}."));
        }
        return problems;
    }
}
