using Avalonia.Controls;
using Avalonia.Interactivity;

namespace UI.Widgets;

/// <summary>Touch-friendly numeric keypad.</summary>
public partial class Keypad : UserControl
{
    public event EventHandler? Confirmed;
    public event EventHandler? Cancelled;

    public Keypad() => InitializeComponent();

    public string Text
    {
        get => Entry.Text ?? string.Empty;
        set => Entry.Text = value;
    }

    private void OnDigitClicked(object? sender, RoutedEventArgs e)
    {
        var digit = (string)((Button)sender!).Content!;
        Text = Text == "0" ? digit : Text + digit;
    }

    private void OnPeriodClicked(object? sender, RoutedEventArgs e)
    {
        if (!Text.Contains('.'))
            Text = Text.Length == 0 ? "0." : Text + ".";
    }

    private void OnBackspaceClicked(object? sender, RoutedEventArgs e)
    {
        if (Text.Length > 0)
            Text = Text[..^1];
    }

    private void OnConfirmClicked(object? sender, RoutedEventArgs e) => Confirmed?.Invoke(this, EventArgs.Empty);

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Cancelled?.Invoke(this, EventArgs.Empty);
}
