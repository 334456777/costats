using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using costats.App.Services;
using costats.App.ViewModels;

namespace costats.App;

public partial class SettingsWindow : Window
{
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
    /// A closed drop-down ignores the mouse wheel, so scrolling the page never changes a setting by
    /// accident. The wheel is passed on to the parent, so the page scrolls as it would anywhere else.
    /// </summary>
    private void OnComboBoxPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ComboBox { IsDropDownOpen: false } comboBox) return;

        e.Handled = true;
        if (VisualTreeHelper.GetParent(comboBox) is UIElement parent)
        {
            parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = MouseWheelEvent,
                Source = comboBox
            });
        }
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
