using System.Windows;
using System.Windows.Input;

namespace Nothing;

public partial class AlertWindow : Window
{
    private Shortcut _dismiss;
    private AlertWindow() => InitializeComponent();

    internal static bool Present(Window parent, string title, string message, string action, string? cancel,
        string? details, Shortcut dismiss, CancellationToken cancellation)
    {
        bool parentVisible = parent.IsVisible;
        var dialog = new AlertWindow
        {
            Title = title, Owner = parentVisible ? parent : null, Topmost = !parentVisible || parent.Topmost,
            WindowStartupLocation = parentVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            _dismiss = dismiss,
        };
        dialog.Heading.Text = title;
        dialog.Message.Text = message;
        dialog.Accept.Content = action;
        dialog.Back.Content = cancel;
        dialog.Back.Visibility = cancel is null ? Visibility.Collapsed : Visibility.Visible;
        dialog.DetailPanel.Visibility = string.IsNullOrWhiteSpace(details) ? Visibility.Collapsed : Visibility.Visible;
        dialog.Details.Text = details ?? "";
        dialog.Loaded += (_, _) =>
        {
            if (!parentVisible) Desktop.Place(dialog, Desktop.ActiveScreen());
            Keyboard.Focus(cancel is null ? dialog.Accept : dialog.Back);
        };
        using var closeOnCancel = cancellation.Register(() => dialog.Dispatcher.BeginInvoke(() =>
        {
            if (dialog.IsVisible) dialog.Close();
        }));
        return !cancellation.IsCancellationRequested && dialog.ShowDialog() == true;
    }

    private void AlertKeyDown(object sender, KeyEventArgs e)
    {
        if (!_dismiss.Matches(Shortcut.Pressed(e))) return;
        DialogResult = false;
        e.Handled = true;
    }
    private void CancelClick(object sender, RoutedEventArgs e) => DialogResult = false;
    private void AcceptClick(object sender, RoutedEventArgs e) => DialogResult = true;
    private void DragTitle(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
