using Avalonia.Controls;

namespace UI;

/// <summary>Modal dialog that asks for a number using the on-screen keypad.</summary>
public partial class KeypadDialog : Window
{
    private double? _minValue;

    public KeypadDialog() => InitializeComponent();

    /// <summary>Shows the keypad and waits for it to close.</summary>
    /// <returns>The entered text, always a valid number, or null if the user cancelled.</returns>
    public static Task<string?> ShowAsync(Window owner, string title, string? initialValue, double? minValue = null)
    {
        var dialog = new KeypadDialog { Title = title, _minValue = minValue };
        dialog.Keypad.Text = initialValue ?? string.Empty;
        return dialog.ShowDialog<string?>(owner);
    }

    private void OnConfirmed(object? sender, EventArgs e)
    {
        // An emptied entry counts as zero
        var text = string.IsNullOrWhiteSpace(Keypad.Text) ? "0" : Keypad.Text;

        if (!double.TryParse(text, out var value))
            ShowError("Please enter a valid number");
        else if (value < _minValue)
            ShowError($"Value must be at least {_minValue}");
        else
            Close(text);
    }

    private void OnCancelled(object? sender, EventArgs e) => Close(null);

    private void ShowError(string message) => _ = new ErrorDialog(message).ShowDialog(this);
}
