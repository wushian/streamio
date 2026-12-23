namespace StreamioSetup.Core;

/// <summary>Applies the content of an editor to a document. Unchanged values keep their line as it is.</summary>
public static class SettingEdits
{
    public static void SetText(EnvDocument document, EnvField field, string value)
    {
        if (value == (document.Get(field.Key) ?? "")) return;
        // The programs reject an empty number, so clearing it means using the default.
        if (value.Length == 0 && field.Kind == EnvFieldKind.Number) document.Remove(field.Key);
        else document.Set(field.Key, value);
    }

    /// <summary>Tells the user about edits that are not in the file yet, or returns an empty text.</summary>
    public static string DescribeUnsaved(int count, bool running) => count == 0 ? ""
        : $"{count} unsaved change{(count == 1 ? "" : "s")}." +
            (running ? " The running service keeps its old settings until you restart it on the Overview page." : "");

    /// <summary>Ignores empty rows. Stored text that cannot be read is kept until there is a row to replace it.</summary>
    public static void SetUsers(EnvDocument document, EnvField field, IEnumerable<WindowsUser> rows)
    {
        var text = FormatUsers(rows);
        if (text != FormatUsers(document.Get(field.Key) ?? "")) document.Set(field.Key, text);
    }

    /// <summary>True when the rows differ from the stored text in more than its formatting.</summary>
    public static bool HasUserChanges(string stored, IEnumerable<WindowsUser> rows) => FormatUsers(rows) != FormatUsers(stored);

    private static string FormatUsers(IEnumerable<WindowsUser> rows) =>
        WindowsUsers.Format(rows.Where(row => !string.IsNullOrWhiteSpace(row.Subject + row.Sid)));

    private static string FormatUsers(string stored)
    {
        try { return WindowsUsers.Format(WindowsUsers.Parse(stored)); }
        catch (SetupException) { return WindowsUsers.Format([]); }
    }
}
