using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using StreamioSetup.Core;

namespace StreamioSetup.Window;

/// <summary>State and actions of one role on the Overview page. The tag of a button is its action.</summary>
public partial class RoleRow : UserControl
{
    public RoleRow()
    {
        InitializeComponent();
        Buttons = [StartButton, RestartButton, StopButton, CheckButton, InstallButton];
    }

    internal IReadOnlyList<Button> Buttons { get; }
    /// <summary>Null when no action stands out.</summary>
    internal Button? PrimaryButton { get; private set; }

    /// <param name="status">Null until the first check has ended.</param>
    internal void Show(string role, SetupStatus? status)
    {
        TitleText.Text = SetupStatus.GetTitle(role);
        StateChip.Show(status?.GetRoleLabel(role) ?? new StatusLabel("Unknown", StatusTone.Neutral));
        StateText.Text = status?.DescribeRole(role) ?? "Not checked yet.";
        var actions = RoleAction.GetAvailable(status?.FindRole(role)?.Status);
        PrimaryButton = null;
        foreach (var button in Buttons) button.Visibility = Visibility.Collapsed;
        for (var index = 0; index < actions.Count; index++)
        {
            var action = actions[index];
            var button = Buttons.Single(item => (string)item.Tag == action.Name);
            button.Content = action.Label;
            button.Visibility = Visibility.Visible;
            button.SetResourceReference(StyleProperty, action.IsPrimary ? "PrimaryButton" : "SecondaryButton");
            AutomationProperties.SetName(button, $"{action.Label}, {TitleText.Text}");
            if (action.IsPrimary) PrimaryButton = button;
            if (ButtonPanel.Children.IndexOf(button) == index) continue;
            ButtonPanel.Children.Remove(button);
            ButtonPanel.Children.Insert(index, button);
        }
    }
}
