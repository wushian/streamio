using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using StreamioSetup.Core;

namespace StreamioSetup.Window;

/// <summary>A short status word on a coloured background.</summary>
public sealed class Chip : ContentControl
{
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(nameof(Tone), typeof(StatusTone), typeof(Chip));

    public StatusTone Tone { get => (StatusTone)GetValue(ToneProperty); set => SetValue(ToneProperty, value); }

    internal void Show(StatusLabel label) => (Content, Tone) = (label.Text, label.Tone);
}

/// <summary>A message across the page.</summary>
public sealed class Banner : ContentControl
{
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(nameof(Tone), typeof(StatusTone), typeof(Banner));

    public StatusTone Tone { get => (StatusTone)GetValue(ToneProperty); set => SetValue(ToneProperty, value); }

    /// <summary>An empty text hides the banner.</summary>
    internal void Show(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        // Inside a user control the text would keep the colour of the page instead of the one in the banner style.
        block.SetResourceReference(TextBlock.ForegroundProperty, $"Banner{Tone}Brush");
        Content = block;
        Text = text;
        Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal string Text { get; private set; } = "";
}

/// <summary>A page in the navigation, with an optional short status.</summary>
public sealed class NavigationItem : ListBoxItem
{
    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(nameof(Status), typeof(string), typeof(NavigationItem));
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(nameof(Tone), typeof(StatusTone), typeof(NavigationItem));

    public string? Status { get => (string?)GetValue(StatusProperty); set => SetValue(StatusProperty, value); }
    public StatusTone Tone { get => (StatusTone)GetValue(ToneProperty); set => SetValue(ToneProperty, value); }

    internal void Show(StatusLabel label)
    {
        (Status, Tone) = (label.Text, label.Tone);
        AutomationProperties.SetName(this, label.Text.Length > 0 ? $"{Content}, {label.Text}" : (string)Content);
    }
}
