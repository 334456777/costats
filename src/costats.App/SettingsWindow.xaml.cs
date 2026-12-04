using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using costats.App.Services;
using costats.App.ViewModels;

namespace costats.App;

public partial class SettingsWindow : Window
{
    private const double WheelLinePixels = 16;

    private readonly SettingsViewModel _viewModel;

    public SettingsWindow(SettingsViewModel viewModel, ThemeService theme)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
        theme.Attach(this);
        MouseLeftButtonDown += (_, e) => this.TryDragMove(e);
    }

    /// <summary>Shows the window centered in the work area and brings it to the front.</summary>
    public void ShowCentered()
    {
        if (!IsVisible)
        {
            Show();
        }

        // SizeToContent sets the height only once the window has been laid out.
        UpdateLayout();
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - ActualWidth) / 2;
        Top = workArea.Top + (workArea.Height - ActualHeight) / 2;
        Activate();
    }

    /// <summary>
    /// The wheel always scrolls the page, wherever the pointer is. Without this, controls under the
    /// pointer take the wheel first: a PasswordBox's inner ScrollViewer marks it handled even when it
    /// has nothing to scroll, and a closed drop-down would change its setting. An open drop-down's list
    /// lives in its own popup window and keeps the wheel for itself.
    /// </summary>
    private void OnPagePreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Mouse.Captured is ComboBox { IsDropDownOpen: true }
            || (e.OriginalSource is Visual source
                && PresentationSource.FromVisual(source) != PresentationSource.FromVisual(this)))
        {
            return;
        }

        // The same distance as WPF's own wheel scrolling: WheelScrollLines lines of 16px per notch.
        var scrollViewer = (ScrollViewer)sender;
        scrollViewer.ScrollToVerticalOffset(
            scrollViewer.VerticalOffset - e.Delta / (double)Mouse.MouseWheelDeltaForOneLine * SystemParameters.WheelScrollLines * WheelLinePixels);
        e.Handled = true;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Hide();

    // The view model reports failures in its status text, so these handlers never throw.
    private async void OnSaveClaudeSessionKeyClick(object sender, RoutedEventArgs e)
        => await SaveSecretAsync(ClaudeSessionKeyBox, _viewModel.SaveClaudeSessionKeyAsync, clear: false);

    private async void OnClearClaudeSessionKeyClick(object sender, RoutedEventArgs e)
        => await SaveSecretAsync(ClaudeSessionKeyBox, _viewModel.SaveClaudeSessionKeyAsync, clear: true);

    private async void OnSaveClaudeAdminKeyClick(object sender, RoutedEventArgs e)
        => await SaveSecretAsync(ClaudeAdminKeyBox, _viewModel.SaveClaudeAdminKeyAsync, clear: false);

    private async void OnClearClaudeAdminKeyClick(object sender, RoutedEventArgs e)
        => await SaveSecretAsync(ClaudeAdminKeyBox, _viewModel.SaveClaudeAdminKeyAsync, clear: true);

    /// <summary>Saves the box's content (or clears the secret) and empties the box, so the secret never stays on screen.</summary>
    private static async Task SaveSecretAsync(PasswordBox box, Func<string, Task> save, bool clear)
    {
        await save(clear ? string.Empty : box.Password);
        box.Clear();
    }
}
