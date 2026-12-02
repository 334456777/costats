using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Navigation;
using costats.App.Services;
using costats.App.ViewModels;
using costats.Infrastructure.Windows;

namespace costats.App
{
    public partial class GlassWidgetWindow : Window
    {
        private readonly SettingsWindow _settingsWindow;

        public GlassWidgetWindow(PulseViewModel viewModel, SettingsWindow settingsWindow, ThemeService theme)
        {
            InitializeComponent();
            DataContext = viewModel;
            _settingsWindow = settingsWindow;
            theme.Attach(this, BackdropKind.Acrylic);
            MouseLeftButtonDown += OnMouseLeftButtonDown;
            Deactivated += OnDeactivated;
        }

        private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // Drag from empty space only, so clicks on buttons and links still reach them.
            if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is System.Windows.Controls.Border or System.Windows.Controls.Grid or Window)
            {
                try
                {
                    DragMove();
                }
                catch (InvalidOperationException)
                {
                    // DragMove throws when the mouse button was already released.
                }
            }
        }

        private void OnDeactivated(object? sender, EventArgs e)
        {
            // The widget is a flyout: it closes when it loses focus.
            Hide();
        }

        private void OnSettingsClick(object sender, RoutedEventArgs e) => _settingsWindow.ShowCentered();

        private void OnUsageLinkNavigate(object sender, RequestNavigateEventArgs e)
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri)
            {
                UseShellExecute = true
            });
            e.Handled = true;
        }
    }
}
