using System.Windows;
using System.Windows.Input;
using VPrintRouter.Services;

namespace VPrintRouter;

/// <summary>Modal dialog for changing the custom display name of a printer.</summary>
public partial class PrinterNameWindow : Window
{
    private readonly string _realName;

    /// <summary>Custom display name chosen by the user; null means "use the Windows name".</summary>
    public string? CustomDisplayName { get; private set; }

    public PrinterNameWindow(string realName, string currentDisplayName, bool hasCustomName)
    {
        _realName = realName;
        InitializeComponent();

        RealNameText.Text = realName;
        DisplayNameTextBox.Text = currentDisplayName;
        ResetButton.Visibility = hasCustomName ? Visibility.Visible : Visibility.Collapsed;
        ResetButton.IsEnabled = hasCustomName;

        Loaded += (_, _) =>
        {
            DisplayNameTextBox.Focus();
            DisplayNameTextBox.SelectAll();
        };
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        Commit(DisplayNameTextBox.Text);
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        CustomDisplayName = null;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void Commit(string? raw)
    {
        var normalized = PrinterNames.NormalizeDisplayName(raw);
        CustomDisplayName = string.IsNullOrEmpty(normalized) ||
                            string.Equals(normalized, _realName, StringComparison.OrdinalIgnoreCase)
            ? null
            : normalized;
        DialogResult = true;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }
        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // DragMove can throw if the mouse button was already released.
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
        }
    }
}
