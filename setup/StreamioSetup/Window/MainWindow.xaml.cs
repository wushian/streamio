using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using StreamioSetup.Core;

namespace StreamioSetup.Window;

/// <summary>
/// Screen layout and events only. <see cref="SetupWorkspace"/> reads and writes the settings.
/// Every other action runs one of the .cmd files.
/// </summary>
public partial class MainWindow : System.Windows.Window
{
    private readonly bool selfTest;
    private readonly DispatcherTimer logTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly List<Button> actionButtons;
    private readonly Dictionary<NavigationItem, FrameworkElement> pages;
    private readonly ChecksFilter filter = new();
    private readonly OutputVisibility output = new();
    private SetupAction? running;

    internal MainWindow(SetupWorkspace workspace, bool selfTest)
    {
        InitializeComponent();
        Workspace = workspace;
        this.selfTest = selfTest;
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        pages = new()
        {
            [OverviewItem] = OverviewPage, [GeneralItem] = GeneralPage, [GatewayItem] = GatewayPage, [ManagerItem] = ManagerPage,
            [FirewallItem] = FirewallPage, [LogsItem] = LogsPage,
        };
        foreach (var item in pages.Keys) item.Show(StatusLabel.Empty);
        Navigation.SelectionChanged += (_, _) => Safely(ShowPage);
        Navigation.SelectedItem = OverviewItem;
        OverviewPath.Text = workspace.Root;
        actionButtons = [RefreshButton, SetUpButton, GeneralSave, GeneralReload, FirewallGatewayAdd, FirewallGatewayRemove,
            FirewallManagerAdd, FirewallManagerRemove];

        OnClick(RefreshButton, StartRefresh);
        OnClick(SetUpButton, StartSetUp);
        OnClick(GeneralSave, SaveGeneral);
        OnClick(GeneralReload, () => { OpenGeneral(); UpdateSettings(); });
        OnClick(FirewallGatewayAdd, () => AddFirewallRule(
            FirewallRequest.ForGateway(FirewallGatewayPort.Text.Trim(), FirewallClients.Text.Trim(), Workspace.Values)));
        OnClick(FirewallManagerAdd, () => AddFirewallRule(
            FirewallRequest.ForManager(FirewallManagerPort.Text.Trim(), FirewallGatewayAddress.Text.Trim())));
        OnClick(FirewallGatewayRemove, () => RemoveFirewallRule(RoleContext.Gateway));
        OnClick(FirewallManagerRemove, () => RemoveFirewallRule(RoleContext.Manager));
        foreach (var (role, row, page) in new[] { (RoleContext.Gateway, GatewayRow, GatewayPage), (RoleContext.Manager, ManagerRow, ManagerPage) })
        {
            foreach (var button in row.Buttons) OnClick(button, () => StartRoleAction(role, (string)button.Tag));
            row.Show(role, null);
            page.Connect(this, role);
            actionButtons.AddRange([.. row.Buttons, .. page.Buttons]);
        }
        // Only a click is a choice. Selecting a filter from code is not.
        AttentionFilter.Click += (_, _) => Safely(() => ChooseFilter(onlyNeedsAttention: true));
        AllFilter.Click += (_, _) => Safely(() => ChooseFilter(onlyNeedsAttention: false));
        OnClick(OutputToggle, () => { output.Toggle(); UpdateOutput(); });
        // The output must leave room for the page in a low window.
        SizeChanged += (_, size) => Output.Height = Math.Clamp(size.NewSize.Height * 0.22, 80, 320);
        RoleCards.SizeChanged += (_, size) =>
        {
            var stacked = size.NewSize.Width < 696;
            Grid.SetColumnSpan(GatewayRow, stacked ? 3 : 1);
            Grid.SetColumnSpan(ManagerRow, stacked ? 3 : 1);
            Grid.SetColumn(ManagerRow, stacked ? 0 : 2);
            Grid.SetRow(ManagerRow, stacked ? 1 : 0);
        };
        OnClick(LogRefresh, UpdateLog);
        LogRole.SelectionChanged += (_, _) => Safely(UpdateLog);
        LogFile.SelectionChanged += (_, _) => Safely(UpdateLog);
        LogFollow.Checked += (_, _) => Safely(() => { UpdateLog(); logTimer.Start(); });
        LogFollow.Unchecked += (_, _) => Safely(logTimer.Stop);
        logTimer.Tick += (_, _) => Safely(UpdateLog);
        ContentRendered += (_, _) => Safely(() => { OpenGeneral(); UpdateSettings(); UpdateLog(); StartRefresh(); });
        Closing += (_, closing) => Safely(() => ConfirmClosing(closing));
    }

    internal SetupWorkspace Workspace { get; }
    /// <summary>Null until the first refresh has ended.</summary>
    internal SetupStatus? Status { get; private set; }

    private void ShowPage()
    {
        // Ctrl+click can clear the selection. Keep the page then.
        if (Navigation.SelectedItem is not NavigationItem selected)
        {
            Navigation.SelectedItem = pages.Single(page => page.Value.Visibility == Visibility.Visible).Key;
            return;
        }
        foreach (var (item, page) in pages) page.Visibility = item == selected ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnClick(Button button, Action action) => button.Click += (_, _) => Safely(action);

    // ---- messages ----

    /// <summary>An exception that leaves an event handler would close the window.</summary>
    internal void Safely(Action action)
    {
        try { action(); }
        catch (Exception error) when (!selfTest) { ShowError(error); }
    }

    internal void ShowError(Exception error)
    {
        AddOutput($"[ERROR] {error.Message}");
        ShowNotice(error.Message);
    }

    internal void ShowNotice(string text, MessageBoxImage icon = MessageBoxImage.Warning)
    {
        if (selfTest) throw new SetupException(text);
        MessageBox.Show(this, text, Title, MessageBoxButton.OK, icon);
    }

    internal bool Confirm(string text)
    {
        if (selfTest) throw new SetupException(text);
        return MessageBox.Show(this, text, Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    internal void AddOutput(string text)
    {
        if (Output.Text.Length > 400000) Output.Text = Output.Text[200000..];
        Output.AppendText(text + "\r\n");
        Output.ScrollToEnd();
    }

    /// <summary>For an action in this window whose result appears only in the output.</summary>
    internal void ShowOutput()
    {
        output.Expand();
        output.Finish(succeeded: false);
        UpdateOutput();
    }

    private void UpdateOutput()
    {
        Output.Visibility = output.IsExpanded ? Visibility.Visible : Visibility.Collapsed;
        OutputToggle.Content = output.IsExpanded ? "Hide output" : "Show output";
        if (output.IsExpanded) Output.ScrollToEnd();
    }

    /// <param name="label">The action that has started, or null when it has ended.</param>
    internal void ShowActivity(string? label, bool succeeded = true)
    {
        foreach (var button in actionButtons) button.IsEnabled = label is null;
        Activity.Text = label is null ? "Ready" : $"Running {label}";
        if (label is null) output.Finish(succeeded);
        else output.Expand();
        UpdateOutput();
    }

    private void ConfirmClosing(CancelEventArgs closing)
    {
        if (running is not null && !Confirm($"{running.Label} is still running. Closing this window can interrupt it. Close anyway?"))
            closing.Cancel = true;
    }

    // ---- running the .cmd files ----

    internal void StartAction(SetupAction action, Action<SetupActionResult> onDone)
    {
        if (running is not null) throw new SetupException("Another action is still running.");
        if (selfTest) throw new SetupException("The self-test must not start an action.");
        var task = action.Start(ShowLine);
        running = action;
        ShowActivity(action.Label);
        AddOutput($"> {action.Label}");
        FinishAction(action, task, onDone);
    }

    private void ShowLine(string line)
    {
        if (!line.StartsWith(ReadinessReport.LinePrefix, StringComparison.Ordinal)) AddOutput(line);
    }

    private async void FinishAction(SetupAction action, Task<SetupActionResult> task, Action<SetupActionResult> onDone)
    {
        SetupActionResult result;
        try { result = await task; }
        catch (Exception error)
        {
            EndAction(succeeded: false);
            ShowError(error);
            return;
        }
        EndAction(result.ExitCode == 0);
        AddOutput($"Finished {action.Label} with exit code {result.ExitCode}");
        Safely(() => onDone(result));
    }

    private void EndAction(bool succeeded)
    {
        running = null;
        ShowActivity(null, succeeded);
    }

    // ---- status ----

    internal void StartRefresh() => StartAction(new SetupAction(Workspace.Root, "start-streamio.cmd", "check", "json"), result =>
    {
        ShowStatus(SetupStatus.FromOutput(result.Lines, result.ExitCode));
        UpdateSettings();
    });

    internal void ShowStatus(SetupStatus status)
    {
        Status = status;
        OverviewPath.Text = $"{Workspace.Root} · last checked {DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture)}";
        SummaryBanner.Visibility = Visibility.Visible;
        SummaryBanner.Tone = status.Tone;
        SummaryHeadline.Text = status.Headline;
        SummaryDetail.Text = status.Detail;
        SummaryDetail.Visibility = status.Detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SummaryCounts.Visibility = status.Report is null ? Visibility.Collapsed : Visibility.Visible;
        SummaryOk.Text = $"{status.Ok} ok";
        SummaryWarnings.Text = $"{status.Warnings} warn";
        SummaryFailures.Text = $"{status.Failures} fail";
        ShowChecks();

        GatewayRow.Show(RoleContext.Gateway, status);
        ManagerRow.Show(RoleContext.Manager, status);
        GatewayPage.ShowStatus();
        ManagerPage.ShowStatus();
        ShowFirewall(FirewallGatewayChip, FirewallGatewayState, status.FindFirewall(RoleContext.Gateway));
        ShowFirewall(FirewallManagerChip, FirewallManagerState, status.FindFirewall(RoleContext.Manager));

        OverviewItem.Show(status.OverviewNavigation);
        GatewayItem.Show(status.GetRoleNavigation(RoleContext.Gateway));
        ManagerItem.Show(status.GetRoleNavigation(RoleContext.Manager));
        FirewallItem.Show(status.FirewallNavigation);
    }

    private static void ShowFirewall(Chip chip, TextBlock text, StatusRow? rule)
    {
        chip.Show(rule is null ? StatusLabel.Empty : new StatusLabel(rule.StateTitle, rule.Tone));
        chip.Visibility = rule is null ? Visibility.Collapsed : Visibility.Visible;
        text.Text = rule?.Text ?? "Rule state unknown";
    }

    private void ChooseFilter(bool onlyNeedsAttention)
    {
        filter.Choose(onlyNeedsAttention);
        ShowChecks();
    }

    private void ShowChecks()
    {
        if (Status is null) return;
        AttentionFilter.Content = $"Needs attention · {Status.NeedsAttention}";
        AllFilter.Content = $"All · {Status.Rows.Count}";
        (filter.OnlyNeedsAttention(Status) ? AttentionFilter : AllFilter).IsChecked = true;
        Checks.ItemsSource = filter.Apply(Status);
        NoChecks.Visibility = Checks.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StartRoleAction(string role, string action)
    {
        var installed = Status?.FindRole(role)?.Status != nameof(ServiceState.Missing);
        if (RoleAction.GetQuestion(role, action, installed) is { } question && !Confirm(question)) return;
        StartAction(RoleAction.Create(Workspace.Root, role, action), _ => StartRefresh());
    }

    private void StartSetUp()
    {
        // Leave an invalid role list to start-streamio.cmd, which explains it.
        var roles = Workspace.Values?["STREAMIO_ROLES"] is { } configured && ServiceConfigFile.IsValid("STREAMIO_ROLES", configured)
            ? configured.Split(' ') : [];
        StartAction(new SetupAction(Workspace.Root, "start-streamio.cmd", roles), result =>
        {
            if (result.ExitCode == 2)
            {
                UpdateSettings();
                ShowNotice("Some settings are missing or not valid. Fill them in on the Gateway and Session manager pages, save, then press Set up and start again.",
                    MessageBoxImage.Information);
            }
            StartRefresh();
        });
    }

    // ---- General and Firewall ----

    internal void ShowGeneral(IReadOnlyDictionary<string, string> values)
    {
        GeneralPath.Text = Workspace.ServiceConfigPath;
        GeneralNotice.Show("");
        GatewayPort.Text = FirewallGatewayPort.Text = values["GATEWAY_PORT"];
        ManagerPort.Text = FirewallManagerPort.Text = values["SESSION_MANAGER_PORT"];
        LocalPort.Text = values["STREAMIO_LOCAL_PORT"];
        Clients.Text = FirewallClients.Text = values["STREAMIO_CLIENTS"];
        Dependencies.Text = values["STREAMIO_DEPENDENCY_SERVICES"];
        DataPath.Text = values["STREAMIO_DATA"];
        var roles = GeneralSettings.GetRoles(values);
        RoleGateway.IsChecked = roles.Contains(RoleContext.Gateway, StringComparer.OrdinalIgnoreCase);
        RoleManager.IsChecked = roles.Contains(RoleContext.Manager, StringComparer.OrdinalIgnoreCase);
    }

    internal IReadOnlyDictionary<string, string> GetGeneralChanges(IReadOnlyDictionary<string, string> values) =>
        GeneralSettings.FindChanges(values, new Dictionary<string, string>
        {
            ["GATEWAY_PORT"] = GatewayPort.Text.Trim(),
            ["SESSION_MANAGER_PORT"] = ManagerPort.Text.Trim(),
            ["STREAMIO_LOCAL_PORT"] = LocalPort.Text.Trim(),
            ["STREAMIO_CLIENTS"] = Clients.Text.Trim(),
            ["STREAMIO_ROLES"] = GeneralSettings.JoinRoles(RoleGateway.IsChecked == true, RoleManager.IsChecked == true),
            ["STREAMIO_DEPENDENCY_SERVICES"] = Dependencies.Text.Trim(),
        });

    private void OpenGeneral()
    {
        try
        {
            Workspace.ReadValues();
            ShowGeneral(Workspace.Values!);
        }
        catch (Exception error)
        {
            GeneralPath.Text = Workspace.ServiceConfigPath;
            GeneralNotice.Show($"{error.Message} Correct the file in a text editor, then press Reload.");
        }
    }

    private void SaveGeneral()
    {
        var values = Workspace.Values
            ?? throw new SetupException("service-config.cmd could not be read. Correct it in a text editor, then press Reload.");
        Workspace.SaveValues(GetGeneralChanges(values));
        AddOutput($"Saved {Workspace.ServiceConfigPath}");
        OpenGeneral();
        OpenMissingPages();
        StartRefresh();
    }

    private void AddFirewallRule(FirewallRequest request)
    {
        if (Confirm(request.Question))
            StartAction(new SetupAction(Workspace.Root, "add-firewall-rule.cmd", request.Tokens), _ => StartRefresh());
    }

    private void RemoveFirewallRule(string role)
    {
        if (Confirm($"Remove the {role} firewall rules? Remote connections that need them will stop working."))
            StartAction(new SetupAction(Workspace.Root, "remove-firewall-rule.cmd", role), _ => StartRefresh());
    }

    // ---- role settings ----

    /// <summary>Picks up files that an action created. Never discards what the user is typing.</summary>
    internal void UpdateSettings()
    {
        if (Workspace.Values is null) OpenGeneral();
        OpenMissingPages();
    }

    private void OpenMissingPages()
    {
        foreach (var page in new[] { GatewayPage, ManagerPage })
            if (page.Document is null) page.Open();
    }

    // ---- logs ----

    internal void UpdateLog()
    {
        var role = (string)((ComboBoxItem)LogRole.SelectedItem).Content;
        var file = (string)((ComboBoxItem)LogFile.SelectedItem).Content;
        LogPath.Text = Workspace.GetLogPath(role, file) ?? "";
        var text = Workspace.ReadLog(role, file);
        if (text == LogText.Text) return;
        LogText.Text = text;
        LogText.ScrollToEnd();
    }
}
