using System.Windows;
using System.Windows.Input;

namespace VPrintRouter;

/// <summary>Small themed confirmation dialog with a header, a question, optional details and two buttons.</summary>
public partial class ConfirmWindow : Window
{
    public ConfirmWindow(string header, string title, string message, string confirmText, string cancelText = "Отмена")
    {
        InitializeComponent();
        HeaderText.Text = header;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmText;
        CancelButton.Content = cancelText;

        // Focus Cancel by default so that an accidental Enter cancels a destructive action.
        Loaded += (_, _) => CancelButton.Focus();
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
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
