namespace StreamioSetup.Core;

/// <summary>How a status should look. The word itself is always shown as well.</summary>
public enum StatusTone { Neutral, Good, Warning, Bad }

public sealed record StatusRow(string State, string Scope, string Item, string Text)
{
    public string StateTitle => SetupStatus.GetTitle(State);
    public string ScopeTitle => SetupStatus.GetTitle(Scope);
    public StatusTone Tone => State switch { "ok" => StatusTone.Good, "warn" => StatusTone.Warning, _ => StatusTone.Bad };
    /// <summary>The whole row for a screen reader.</summary>
    public string Description => $"{StateTitle}, {ScopeTitle}, {Item}, {Text}";
}

public sealed record StatusLabel(string Text, StatusTone Tone)
{
    public static readonly StatusLabel Empty = new("", StatusTone.Neutral);
}

/// <summary>What the setup window shows after "start-streamio.cmd check json".</summary>
public sealed class SetupStatus
{
    private SetupStatus(ReadinessReport? report, IReadOnlyList<StatusRow> rows)
    {
        Report = report;
        Rows = rows;
        Ok = rows.Count(row => row.Tone == StatusTone.Good);
        Warnings = rows.Count(row => row.Tone == StatusTone.Warning);
        Failures = rows.Count(row => row.Tone == StatusTone.Bad);
    }

    /// <summary>Null when the script printed no usable report.</summary>
    public ReadinessReport? Report { get; }
    public IReadOnlyList<StatusRow> Rows { get; }
    public int Ok { get; }
    public int Warnings { get; }
    public int Failures { get; }
    public int NeedsAttention => Warnings + Failures;

    public StatusTone Tone => Failures > 0 ? StatusTone.Bad : Warnings > 0 ? StatusTone.Warning : StatusTone.Good;

    public string Headline => Report is null ? "The status could not be read." : Tone switch
    {
        StatusTone.Good => "This host is ready",
        StatusTone.Warning => "This host is ready, with warnings",
        _ => "This host is not ready yet",
    };

    /// <summary>The first checks that are not ok, failures first. Empty when there are none.</summary>
    public string Detail
    {
        get
        {
            if (Report is null) return "Correct service-config.cmd on the General page, then press Refresh.";
            var items = Rows.Where(row => row.Tone != StatusTone.Good).OrderByDescending(row => row.Tone).Select(row => $"{row.Scope} {row.Item}");
            return string.Join(", ", items.Take(3)) + (NeedsAttention > 3 ? $" and {NeedsAttention - 3} more" : "");
        }
    }

    /// <summary>Exit code 1 only means that a check failed. The report is still complete.</summary>
    public static SetupStatus FromOutput(IReadOnlyList<string> lines, int exitCode)
    {
        var last = lines.LastOrDefault(line => line.StartsWith(ReadinessReport.LinePrefix, StringComparison.Ordinal));
        if (last is not null && ReadinessReport.TryParse(last) is { } report)
        {
            return new SetupStatus(report, [.. report.Checks.Select(check => Row("host", check)),
                .. report.Roles.SelectMany(role => role.Checks.Select(check => Row(role.Role, check)))]);
        }
        var errors = lines.Where(line => line.StartsWith("[ERROR]", StringComparison.OrdinalIgnoreCase)).ToList();
        if (errors.Count == 0) errors.Add($"The check ended with exit code {exitCode} and no report. See the output below.");
        return new SetupStatus(null, errors.Select(text => new StatusRow("fail", "host", "report", text)).ToList());
    }

    private static StatusRow Row(string scope, ReadinessCheck check) => new(check.State, scope, check.Id, check.Text);

    public static string GetTitle(string name) => name switch
    {
        RoleContext.Manager => "Session manager",
        { Length: > 0 } => char.ToUpperInvariant(name[0]) + name[1..],
        _ => name,
    };

    public RoleReport? FindRole(string role) => Report?.Roles.FirstOrDefault(entry => entry.Role == role);

    /// <summary>The service state of a role, as on its card and page.</summary>
    public StatusLabel GetRoleLabel(string role) => FindRole(role) is { } entry ? new(entry.Status, GetTone(entry.Status))
        : new(Report is null ? "Unknown" : "Not selected", StatusTone.Neutral);

    /// <summary>The two lines below the name of a role.</summary>
    public string DescribeRole(string role) => FindRole(role) is { } entry ? $"{entry.Service} · TCP {entry.Port}\n{entry.Config}"
        : Report is null ? "The service state is unknown." : "Not selected under Roles on the General page.";

    /// <summary>The firewall check of a role, or null when its rule state is unknown.</summary>
    public StatusRow? FindFirewall(string role) =>
        FindRole(role)?.Checks.FirstOrDefault(check => check.Id == "firewall") is { } check ? Row(role, check) : null;

    // ---- the short texts in the navigation ----

    public StatusLabel OverviewNavigation => NeedsAttention == 0 ? StatusLabel.Empty : new($"{NeedsAttention} to fix", StatusTone.Warning);

    public StatusLabel GetRoleNavigation(string role) => GetRoleLabel(role) is { Text: not "Unknown" } label ? label : StatusLabel.Empty;

    public StatusLabel FirewallNavigation
    {
        get
        {
            var missing = Report?.Roles.Count(role => FindFirewall(role.Role) is { Tone: not StatusTone.Good }) ?? 0;
            return missing == 0 ? StatusLabel.Empty : new($"{missing} {(missing == 1 ? "rule" : "rules")} missing", StatusTone.Warning);
        }
    }

    private static StatusTone GetTone(string status) => status switch
    {
        nameof(ServiceState.Running) => StatusTone.Good,
        nameof(ServiceState.Missing) or nameof(ServiceState.Stopped) or nameof(ServiceState.Disabled) => StatusTone.Bad,
        "Unknown" => StatusTone.Neutral,
        _ => StatusTone.Warning,
    };
}

/// <summary>Which checks the Overview page lists. A choice by hand outlives later reports.</summary>
public sealed class ChecksFilter
{
    private bool? chosen;

    public void Choose(bool onlyNeedsAttention) => chosen = onlyNeedsAttention;

    public bool OnlyNeedsAttention(SetupStatus status) => chosen ?? status.NeedsAttention > 0;

    public IReadOnlyList<StatusRow> Apply(SetupStatus status) =>
        OnlyNeedsAttention(status) ? [.. status.Rows.Where(row => row.Tone != StatusTone.Good)] : status.Rows;
}

/// <summary>When the output below the pages is visible.</summary>
public sealed class OutputVisibility
{
    /// <summary>What the panel returns to after a successful action.</summary>
    private bool preferred;

    public bool IsExpanded { get; private set; }

    public void Toggle() => preferred = IsExpanded = !IsExpanded;

    /// <summary>An action has started, so its progress must be visible.</summary>
    public void Expand() => IsExpanded = true;

    /// <summary>A failure stays visible, also after the refresh that follows it, until the user hides it.</summary>
    public void Finish(bool succeeded)
    {
        if (succeeded) IsExpanded = preferred;
        else preferred = IsExpanded;
    }
}
