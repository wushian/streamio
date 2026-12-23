using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using StreamioSetup.Core;

namespace StreamioSetup.Window;

/// <summary>Builds and fills every page without showing the window, elevating or starting a process.</summary>
internal static class SelfTest
{
    private static void Check(bool condition, string text)
    {
        if (!condition) throw new SetupException($"UI self-test failed. {text}");
    }

    /// <param name="imageDirectory">Optional. Every page is saved there as a picture, with sample data only.</param>
    public static void Run(SetupHost host, string? imageDirectory)
    {
        var workspace = new SetupWorkspace(host);
        var window = new MainWindow(workspace, selfTest: true);
        var folder = Directory.CreateTempSubdirectory("streamio-ui-test-").FullName;
        try
        {
            CheckNames(window, window.GatewayRow, window.ManagerRow, window.GatewayPage, window.ManagerPage);
            CheckGeneral(window, folder);
            CheckRolePages(window, host, folder);
            CheckStatus(window);
            CheckOutput(window);
            window.UpdateLog();
            Check(window.LogText.Text == "No log file yet.", "Log page");
            foreach (var token in new[] { "a b", "a&b", "%PATH%", "\"", "a\n", "" })
            {
                var refused = false;
                try { window.StartAction(new SetupAction(workspace.Root, "start-streamio.cmd", token), _ => { }); }
                catch (SetupException error) { refused = error.Message.Contains("argument"); }
                Check(refused, "An unsafe argument was accepted");
            }
            CheckLayout(window, imageDirectory);
        }
        finally
        {
            window.Close();
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void CheckNames(params FrameworkElement[] parts)
    {
        foreach (var part in parts)
        {
            CheckNames(part);
        }
    }

    private static void CheckNames(FrameworkElement part)
    {
        // Every x:Name becomes an internal field, so this covers each control that the code-behind can use.
        foreach (var field in part.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            if (field.IsAssembly && typeof(FrameworkElement).IsAssignableFrom(field.FieldType)) Check(field.GetValue(part) is not null, $"Missing control {field.Name}");
    }

    private static void CheckGeneral(MainWindow window, string folder)
    {
        // A site file from before the role settings existed.
        var values = new Dictionary<string, string>
        {
            ["STREAMIO_DATA"] = folder, ["GATEWAY_PORT"] = "8080", ["SESSION_MANAGER_PORT"] = "9100", ["STREAMIO_LOCAL_PORT"] = "8123",
            ["STREAMIO_CLIENTS"] = "LocalSubnet", ["STREAMIO_ROLES"] = "", ["STREAMIO_DEPENDENCY_SERVICES"] = "",
        };
        window.Workspace.Values = values;
        window.ShowGeneral(values);
        Check(window.RoleGateway.IsChecked == true && window.RoleManager.IsChecked == true, "An empty role list must select both roles");
        window.GatewayPort.Text = "8081";
        var changes = window.GetGeneralChanges(values);
        Check(string.Join(' ', changes.Keys.Order(StringComparer.Ordinal)) == "GATEWAY_PORT STREAMIO_DEPENDENCY_SERVICES STREAMIO_ROLES", "General changes");
        Check(changes["STREAMIO_ROLES"] == "gateway manager", "Role list");
    }

    private static void CheckRolePages(MainWindow window, SetupHost host, string folder)
    {
        window.UpdateSettings();
        var gateway = window.GatewayPage;
        Check(gateway.CreateButton.Visibility == Visibility.Visible && gateway.SaveButton.Visibility == Visibility.Collapsed, "Page without a file");
        foreach (var role in new[] { "gateway", "manager" })
        {
            Directory.CreateDirectory(Path.Combine(folder, role));
            var text = File.ReadAllText(host.InRoot($"{role}.env.example")).Replace("VDI_SECRET=", "VDI_SECRET=sample-secret")
                .Replace("WINDOWS_USERS=[]", """WINDOWS_USERS=[{"sub":"one","sid":"S-1-5-21-1-2-3-1001"}]""");
            File.WriteAllText(Path.Combine(folder, role, "service.env"), text);
        }
        window.UpdateSettings();
        foreach (var (role, page) in new[] { ("gateway", gateway), ("manager", window.ManagerPage) })
        {
            Check(page.Document is not null && page.Fields.Count == EnvSchema.For(role).Count, $"{role} fields");
            foreach (var part in page.Fields) CheckNames((FrameworkElement)part);
            var before = page.Document!.ToBytes();
            page.UpdateDocument();
            Check(page.Document.ToBytes().AsSpan().SequenceEqual(before), $"Untouched {role} page changed the settings");
            var field = (SecretField)page.Fields.Single(item => item.Definition.Key == "VDI_SECRET");
            Check(field is { Hidden.Password: "", Box.Text: "", IsDirty: false, StateText.Text: "Stored" }, "A stored secret reached the screen");
            Check(page.UnsavedBanner.Text.Length == 0, $"Untouched {role} page has unsaved changes");
            field.Toggle.IsChecked = true;
            Check(field is { Box.Text: "sample-secret", IsDirty: false }, "Show");
            field.Toggle.IsChecked = false;
            Check(field is { Hidden.Password: "", Box.Text: "", IsDirty: false }, "Hide");
            field.SetValue("new-secret");
            field.Toggle.IsChecked = true;
            Check(field is { Box.Text: "new-secret", IsDirty: true }, "Edited secret");
            page.UpdateDocument();
            Check(page.Document.Get("VDI_SECRET") == "new-secret", "Edited secret was not applied");
            field.Toggle.IsChecked = false;
            Check(field.StateText.Text == "Changed" && page.UnsavedBanner.Text == "1 unsaved change.", "Unsaved changes");

            var groups = EnvSchema.GroupsFor(role);
            var cards = page.FieldPanel.Children.Cast<Border>().Select(card => ((StackPanel)card.Child).Children.OfType<ISettingField>().Count());
            Check(cards.SequenceEqual(groups.Select(group => group.Fields.Count)), $"{role} groups");
        }

        var manager = window.ManagerPage;
        var users = (UsersField)manager.Fields.Single(item => item.Definition.Key == "WINDOWS_USERS");
        users.Rows.Add(new UserRow { Subject = "two", Sid = "S-1-5-21-1-2-3-1002" });
        users.Rows.Add(new UserRow());
        var list = WindowsUsers.Parse(manager.UpdateDocument().Get("WINDOWS_USERS")!);
        Check(list.Count == 2 && list[1].Subject == "two", "User list");
        var limit = (TextField)manager.Fields.Single(item => item.Definition.Key == "MAX_SESSIONS");
        limit.Box.Text = "4";
        Check(manager.UnsavedBanner.Text == "3 unsaved changes.", "Unsaved list and number");
        Check(manager.UpdateDocument().Get("MAX_SESSIONS") == "4", "Optional number");
        limit.Box.Text = "";
        Check(manager.UpdateDocument().Get("MAX_SESSIONS") is null, "Cleared optional number");
    }

    private static void CheckStatus(MainWindow window)
    {
        foreach (var lines in new string[][] { ["[ERROR] Invalid port."], ["STREAMIO-REPORT {broken"], [] })
        {
            window.ShowStatus(SetupStatus.FromOutput(lines, 1));
            Check(window.Status!.Report is null && window.Checks.Items.Count == 1, "Missing report");
            Check(window.SummaryHeadline.Text == "The status could not be read." && window.SummaryCounts.Visibility == Visibility.Collapsed, "Missing report summary");
        }
        const string sample = """
            STREAMIO-REPORT {"version":1,"root":"C:\\Streamio","settings":{},"checks":[{"Id":"install-path","State":"ok","Text":"C:\\Streamio"}],"roles":[{"role":"gateway","service":"StreamioGateway","status":"Missing","port":8080,"config":"C:\\x","logs":"C:\\y","checks":[{"Id":"service","State":"fail","Text":"Missing"},{"Id":"firewall","State":"warn","Text":"No rule"}]}]}
            """;
        // Exit code 1 with a report is the normal result on a new host.
        window.ShowStatus(SetupStatus.FromOutput(["[fail] gateway service", sample], 1));
        Check(window.SummaryHeadline.Text == "This host is not ready yet" && window.SummaryDetail.Text == "gateway service, gateway firewall", "Summary");
        Check(window is { SummaryOk.Text: "1 ok", SummaryWarnings.Text: "1 warn", SummaryFailures.Text: "1 fail" }, "Summary counts");
        Check(window.OverviewPath.Text.Contains(" · last checked "), "Time of the last check");
        Check(window.GatewayRow.StateChip.Content is "Missing" && window.ManagerRow.StateChip.Content is "Not selected", "Role state");
        Check(window is { FirewallGatewayChip.Content: "Warn", FirewallGatewayState.Text: "No rule", FirewallManagerState.Text: "Rule state unknown" }, "Firewall state");
        Check(window is { OverviewItem.Status: "2 to fix", GatewayItem.Status: "Missing", FirewallItem.Status: "1 rule missing" }, "Navigation states");

        Check(window.AttentionFilter.IsChecked == true && window.Checks.Items.Count == 2, "Default filter");
        window.AllFilter.IsChecked = true;
        window.AllFilter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(window.Checks.Items.Count == 3, "All checks");
        window.ShowStatus(window.Status!);
        Check(window.AllFilter.IsChecked == true && window.Checks.Items.Count == 3, "A new report changed the chosen filter");

        foreach (var (state, primary) in new[] { ("Stopped", "Start"), ("Disabled", "Start"), ("Running", null), ("Paused", null), ("Missing", "Install") })
        {
            window.ShowStatus(SetupStatus.FromOutput([sample.Replace("\"status\":\"Missing\"", $"\"status\":\"{state}\"")], 1));
            Check(window.GatewayRow.PrimaryButton?.Content as string == primary, $"Primary button for {state}");
            Check(window.GatewayRow.InstallButton.Content is string label && label == (state == "Missing" ? "Install" : "Reinstall"), $"Install button for {state}");
            Check(window.GatewayPage.UnsavedBanner.Text.Contains("running service") == (state == "Running"), $"Unsaved changes for {state}");
        }
    }

    private static void CheckOutput(MainWindow window)
    {
        Check(window.Output.Visibility == Visibility.Collapsed && window.OutputToggle.Content is "Show output", "Output at the start");
        window.ShowActivity("sample.cmd");
        Check(window.Output.Visibility == Visibility.Visible && !window.RefreshButton.IsEnabled && window.Activity.Text == "Running sample.cmd", "Output during an action");
        window.ShowActivity(null);
        Check(window.Output.Visibility == Visibility.Collapsed && window.RefreshButton.IsEnabled && window.Activity.Text == "Ready", "Output after an action");
        window.ShowActivity("sample.cmd");
        window.ShowActivity(null, succeeded: false);
        Check(window.Output.Visibility == Visibility.Visible, "Output after a failed action");
        window.OutputToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(window.Output.Visibility == Visibility.Collapsed, "Hidden output");
    }

    /// <summary>Lays out every page off-screen, which also applies the control templates.</summary>
    private static void CheckLayout(MainWindow window, string? imageDirectory)
    {
        var size = new Size(1280, 900);
        // A window that was never shown gives its content unlimited space, so move the content to a host of a fixed size.
        var content = (FrameworkElement)window.Content;
        window.Content = null;
        var host = new Border { Resources = window.Resources, Background = Brushes.White, Width = size.Width, Height = size.Height, Child = content };
        FrameworkElement[] pages = [window.OverviewPage, window.GeneralPage, window.GatewayPage, window.ManagerPage, window.FirewallPage, window.LogsPage];
        var items = window.Navigation.Items.OfType<NavigationItem>().ToList();
        Check(items.Count == pages.Length, "Navigation items");
        foreach (var (item, page) in items.Zip(pages))
        {
            item.IsSelected = true;
            Check(pages.All(other => other.Visibility == (other == page ? Visibility.Visible : Visibility.Collapsed)), $"{item.Content} page selection");
            host.Measure(size);
            host.Arrange(new Rect(size));
            // Bindings and data grid columns finish in later dispatcher operations.
            host.Dispatcher.Invoke(host.UpdateLayout, DispatcherPriority.ContextIdle);
            Check(page.ActualHeight > 0, $"Empty {item.Content} page");
            if (imageDirectory is null) continue;
            var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(host);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(Directory.CreateDirectory(imageDirectory).FullName, $"{item.Content}.png"));
            encoder.Save(file);
        }
    }
}
