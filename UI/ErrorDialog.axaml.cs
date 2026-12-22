using Avalonia.Controls;
using Avalonia.Interactivity;

namespace UI;

public partial class ErrorDialog : Window
{
    // Used by the XAML previewer
    public ErrorDialog() => InitializeComponent();

    public ErrorDialog(string message) : this() => MessageLabel.Text = message;

    private void OnOkClicked(object? sender, RoutedEventArgs e) => Close();
}
