using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using StreamioSetup.Core;

namespace StreamioSetup.Window;

/// <summary>The service.env editor of one role.</summary>
public partial class RolePage : UserControl
{
    private MainWindow window = null!;
    private string role = "";

    public RolePage()
    {
        InitializeComponent();
        Buttons = [CreateButton, ValidateButton, SaveButton, ReloadButton];
    }

    internal IReadOnlyList<Button> Buttons { get; }
    /// <summary>Null while there is no readable file.</summary>
    internal EnvDocument? Document { get; private set; }
    internal IReadOnlyList<ISettingField> Fields { get; private set; } = [];

    internal void Connect(MainWindow owner, string name)
    {
        window = owner;
        role = name;
        TitleText.Text = SetupStatus.GetTitle(name);
        AutomationProperties.SetName(Scroller, $"{TitleText.Text} settings");
        ShowStatus();
        CreateButton.Click += (_, _) => window.Safely(() =>
            window.StartAction(new SetupAction(window.Workspace.Root, "service-control.cmd", "init", role), _ => window.StartRefresh()));
        ValidateButton.Click += (_, _) => window.Safely(() =>
        {
            Test();
            // The result appears only in the output.
            window.ShowOutput();
        });
        SaveButton.Click += (_, _) => window.Safely(Save);
        ReloadButton.Click += (_, _) => window.Safely(Open);
    }

    /// <summary>Shows the service state and what it means for unsaved edits.</summary>
    internal void ShowStatus()
    {
        StateChip.Show(window.Status?.GetRoleLabel(role) ?? new StatusLabel("Unknown", StatusTone.Neutral));
        ShowUnsaved();
    }

    private void ShowUnsaved() => UnsavedBanner.Show(SettingEdits.DescribeUnsaved(
        Fields.Count(field => field.IsDirty), window.Status?.FindRole(role)?.Status == nameof(ServiceState.Running)));

    internal void Open()
    {
        Document = null;
        Fields = [];
        FieldPanel.Children.Clear();
        var path = window.Workspace.GetSettingsPath(role);
        var exists = window.Workspace.HasSettings(role);
        PathText.Text = path ?? "";
        NoticeBanner.Show("");
        ShowUnsaved();
        Show(CreateButton, path is not null && !exists);
        foreach (var button in new[] { ValidateButton, SaveButton, ReloadButton }) Show(button, exists);
        if (path is null) NoticeBanner.Show("The data directory is unknown. Correct service-config.cmd first.");
        if (path is null || !exists) return;
        try
        {
            var document = EnvDocument.Read(path);
            var fields = new List<ISettingField>();
            foreach (var group in EnvSchema.GroupsFor(role))
            {
                var controls = group.Fields.Select(field => CreateField(document, field)).ToList();
                FieldPanel.Children.Add(CreateCard(group, controls));
                fields.AddRange(controls);
            }
            Fields = fields;
            Document = document;
            ShowNotice();
        }
        catch (Exception error)
        {
            Show(ValidateButton, false);
            Show(SaveButton, false);
            NoticeBanner.Show(error.Message);
        }
    }

    private static void Show(UIElement control, bool visible) => control.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    private ISettingField CreateField(EnvDocument document, EnvField field)
    {
        ISettingField control = field.Kind == EnvFieldKind.Users ? new UsersField(document, field)
            : field.Masked ? new SecretField(document, field, window)
            : new TextField(document, field);
        control.Changed += () => window.Safely(ShowUnsaved);
        return control;
    }

    private static Border CreateCard(EnvGroup group, IEnumerable<ISettingField> fields)
    {
        var title = new TextBlock { Text = group.Title };
        title.SetResourceReference(StyleProperty, "CardTitle");
        var hint = new TextBlock { Text = group.Hint };
        hint.SetResourceReference(StyleProperty, "Secondary");
        var content = new StackPanel { Children = { title, hint } };
        foreach (var field in fields) content.Children.Add((UIElement)field);
        var card = new Border { Child = content };
        card.SetResourceReference(StyleProperty, "Card");
        return card;
    }

    /// <summary>Applies the edited fields to the document in memory and returns it.</summary>
    internal EnvDocument UpdateDocument()
    {
        var document = Document ?? throw new SetupException("Reload the settings first.");
        foreach (var field in Fields) field.Apply(document);
        return document;
    }

    private void ShowNotice() => NoticeBanner.Show(string.Join('\n', EnvSchema.FindProblems(Document!, role).Select(problem => problem.Text)
        .Concat(Fields.Select(field => field.Problem).OfType<string>())));

    private ConfigCheckResult Test()
    {
        var document = UpdateDocument();
        ShowNotice();
        var result = window.Workspace.Test(document, role);
        window.AddOutput(result.IsValid ? $"The {role} settings are valid." : $"The {role} settings are not valid. {result.Message}");
        return result;
    }

    private void Save()
    {
        var result = Test();
        var document = Document!;
        var status = window.Status?.FindRole(role)?.Status;
        if (!result.IsValid)
        {
            // A service that is installed, or may be, must never find incomplete settings at its next start.
            if (status != nameof(ServiceState.Missing)) throw new SetupException($"The {role} settings were not saved. {result.Message}");
            if (!window.Confirm($"The settings are not complete. {result.Message}\n\nThe {role} service is not installed. Save them as unfinished?")) return;
        }
        try { window.Workspace.Save(document, role, allowIncomplete: !result.IsValid); }
        catch (SetupException error) when (error.Message.StartsWith(EnvDocumentStore.SavedWithChangedAccess, StringComparison.Ordinal))
        {
            // The library reports a changed owner or access rule after the content is already in place.
            Open();
            window.AddOutput($"[WARNING] {error.Message}");
            window.ShowNotice(error.Message);
            window.StartRefresh();
            return;
        }
        window.AddOutput($"Saved {document.Path}");
        Open();
        if (status == nameof(ServiceState.Running))
        {
            window.ShowNotice($"Saved. The running {role} service keeps its old settings until you press Restart on the Overview page.",
                MessageBoxImage.Information);
        }
        window.StartRefresh();
    }
}
