using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using StreamioSetup.Core;

namespace StreamioSetup.Window;

/// <summary>One setting on a role page.</summary>
internal interface ISettingField
{
    EnvField Definition { get; }
    /// <summary>A note for the page when the stored text cannot be shown.</summary>
    string? Problem { get; }
    /// <summary>True when the control differs from the file.</summary>
    bool IsDirty { get; }
    /// <summary>The content of the control has changed.</summary>
    event Action? Changed;
    /// <summary>Writes an edited value to the document.</summary>
    void Apply(EnvDocument document);
}

public partial class TextField : UserControl, ISettingField
{
    private readonly EnvField definition;
    /// <summary>Validating applies edits to the document, so remember what the file holds.</summary>
    private readonly string stored;

    internal TextField(EnvDocument document, EnvField definition)
    {
        InitializeComponent();
        this.definition = definition;
        FieldLayout.Prepare(this, definition, CaptionText, Side, null);
        AutomationProperties.SetName(Box, definition.Key);
        Box.Text = stored = document.Get(definition.Key) ?? "";
        Box.IsReadOnly = definition.Kind == EnvFieldKind.Uuid;
        Box.TextChanged += (_, _) => Changed?.Invoke();
    }

    public event Action? Changed;
    public bool IsDirty => Box.Text != stored;

    EnvField ISettingField.Definition => definition;
    string? ISettingField.Problem => null;

    void ISettingField.Apply(EnvDocument document)
    {
        if (definition.Kind != EnvFieldKind.Uuid) SettingEdits.SetText(document, definition, Box.Text);
    }
}

/// <summary>A masked setting. The stored value reaches a control only when the user asks to see it.</summary>
public partial class SecretField : UserControl, ISettingField
{
    private readonly EnvDocument document;
    private readonly EnvField definition;
    private bool loading;

    internal SecretField(EnvDocument document, EnvField definition, MainWindow window)
    {
        InitializeComponent();
        this.document = document;
        this.definition = definition;
        FieldLayout.Prepare(this, definition, CaptionText, Side, Actions);
        AutomationProperties.SetName(Box, definition.Key);
        AutomationProperties.SetName(Hidden, definition.Key);
        AutomationProperties.SetName(Toggle, $"Show {definition.Key}");
        AutomationProperties.SetName(GenerateButton, $"Generate {definition.Key}");
        if (definition.Kind != EnvFieldKind.Secret) GenerateButton.Visibility = Visibility.Collapsed;
        ShowState();
        Box.TextChanged += (_, _) => window.Safely(MarkDirty);
        Hidden.PasswordChanged += (_, _) => window.Safely(MarkDirty);
        Toggle.Checked += (_, _) => window.Safely(() => SetVisible(true));
        Toggle.Unchecked += (_, _) => window.Safely(() => SetVisible(false));
        GenerateButton.Click += (_, _) => window.Safely(() => SetValue(Secrets.Generate()));
    }

    EnvField ISettingField.Definition => definition;
    string? ISettingField.Problem => null;
    public event Action? Changed;
    public bool IsDirty { get; private set; }

    void ISettingField.Apply(EnvDocument target)
    {
        if (IsDirty) SettingEdits.SetText(target, definition, Toggle.IsChecked == true ? Box.Text : Hidden.Password);
    }

    internal void SetValue(string value)
    {
        if (Toggle.IsChecked == true) Box.Text = value;
        else Hidden.Password = value;
    }

    private void MarkDirty()
    {
        if (loading) return;
        IsDirty = true;
        ShowState();
        Changed?.Invoke();
    }

    private void ShowState()
    {
        var stored = !string.IsNullOrEmpty(document.Get(definition.Key));
        StateText.Text = IsDirty ? "Changed" : stored ? "Stored" : "Not set";
        StateText.FontWeight = !IsDirty && stored ? FontWeights.Normal : FontWeights.SemiBold;
        StateText.SetResourceReference(TextBlock.ForegroundProperty,
            IsDirty ? "InfoBrush" : !stored && definition.Required ? "BadBrush" : "SecondaryBrush");
        Placeholder.Visibility = !IsDirty && stored && Toggle.IsChecked != true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetVisible(bool visible)
    {
        loading = true;
        try
        {
            if (visible)
            {
                // An untouched secret reaches the screen only here, at the user's request.
                Box.Text = IsDirty ? Hidden.Password : document.Get(definition.Key) ?? "";
                Hidden.Password = "";
            }
            else
            {
                Hidden.Password = IsDirty ? Box.Text : "";
                Box.Text = "";
            }
            Box.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            Hidden.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
            Toggle.Content = visible ? "Hide" : "Show";
            AutomationProperties.SetName(Toggle, $"{Toggle.Content} {definition.Key}");
            ShowState();
        }
        finally { loading = false; }
    }
}

/// <summary>An editable row. The grid creates new rows with the parameterless constructor.</summary>
public sealed class UserRow : INotifyPropertyChanged
{
    private string? subject;
    private string? sid;

    public string? Subject { get => subject; set => Set(ref subject, value); }
    public string? Sid { get => sid; set => Set(ref sid, value); }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set(ref string? field, string? value, [CallerMemberName] string name = "")
    {
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>The WINDOWS_USERS list.</summary>
public partial class UsersField : UserControl, ISettingField
{
    private readonly EnvField definition;
    private readonly string? problem;
    private readonly string stored;

    internal UsersField(EnvDocument document, EnvField definition)
    {
        InitializeComponent();
        this.definition = definition;
        FieldLayout.Prepare(this, definition, CaptionText, Side, null);
        AutomationProperties.SetName(Table, definition.Key);
        stored = document.Get(definition.Key) ?? "";
        Rows.CollectionChanged += (_, change) =>
        {
            foreach (UserRow row in change.NewItems ?? Array.Empty<UserRow>()) row.PropertyChanged += (_, _) => Changed?.Invoke();
            Changed?.Invoke();
        };
        try
        {
            foreach (var user in WindowsUsers.Parse(stored))
                Rows.Add(new UserRow { Subject = user.Subject, Sid = user.Sid });
        }
        catch (SetupException error) { problem = $"{error.Message} The stored text is kept until you add a row here."; }
        Table.ItemsSource = Rows;
    }

    internal ObservableCollection<UserRow> Rows { get; } = [];
    public event Action? Changed;
    public bool IsDirty => SettingEdits.HasUserChanges(stored, Users);
    private IEnumerable<WindowsUser> Users => Rows.Select(row => new WindowsUser(row.Subject ?? "", row.Sid ?? ""));
    EnvField ISettingField.Definition => definition;
    string? ISettingField.Problem => problem;

    void ISettingField.Apply(EnvDocument document)
    {
        Table.CommitEdit(DataGridEditingUnit.Cell, true);
        Table.CommitEdit(DataGridEditingUnit.Row, true);
        SettingEdits.SetUsers(document, definition, Users);
    }
}

/// <summary>The common parts of the three kinds of fields.</summary>
internal static class FieldLayout
{
    private const double NarrowWidth = 620;

    /// <param name="actions">The controls beside the input. In a narrow window they move below it.</param>
    public static void Prepare(UserControl field, EnvField definition, TextBlock caption, ColumnDefinition side, FrameworkElement? actions)
    {
        caption.Text = definition.Key;
        if (definition.Required)
        {
            var mark = new Run(" *");
            mark.SetResourceReference(TextElement.ForegroundProperty, "BadBrush");
            caption.Inlines.Add(mark);
        }
        var width = side.Width;
        var margin = actions?.Margin ?? default;
        field.SizeChanged += (_, size) =>
        {
            var narrow = size.NewSize.Width < NarrowWidth;
            side.Width = narrow ? new GridLength(0) : width;
            if (actions is null) return;
            Grid.SetRow(actions, narrow ? 1 : 0);
            Grid.SetColumn(actions, narrow ? 0 : 2);
            Grid.SetColumnSpan(actions, narrow ? 3 : 1);
            actions.HorizontalAlignment = narrow ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
            actions.Margin = narrow ? new Thickness(0, 6, 0, 0) : margin;
        };
    }
}
