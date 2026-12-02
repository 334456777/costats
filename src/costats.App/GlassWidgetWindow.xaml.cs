using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Navigation;
using costats.App.Services;
using costats.App.ViewModels;
using costats.Application.Settings;

namespace costats.App
{
    public partial class GlassWidgetWindow : Window
    {
        // A tray click arrives just after the click on the taskbar took the focus away and closed the widget.
        private static readonly TimeSpan TrayClickWindow = TimeSpan.FromMilliseconds(400);

        private readonly SettingsWindow _settingsWindow;
        private readonly AppSettings _settings;
        private DateTime _closedOnDeactivateAt = DateTime.MinValue;

        public GlassWidgetWindow(PulseViewModel viewModel, SettingsWindow settingsWindow, ThemeService theme, AppSettings settings)
        {
            InitializeComponent();
            DataContext = viewModel;
            _settingsWindow = settingsWindow;
            _settings = settings;
            theme.Attach(this);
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

        /// <summary>
        /// True once right after the widget closed because a click elsewhere took the focus: the tray click
        /// that caused it should leave it closed instead of opening it again. Reading it clears it, so the
        /// next click opens the widget at once.
        /// </summary>
        public bool ConsumeClosedByClickElsewhere()
        {
            var justClosed = DateTime.UtcNow - _closedOnDeactivateAt < TrayClickWindow;
            _closedOnDeactivateAt = DateTime.MinValue;
            return justClosed;
        }

        private void OnDeactivated(object? sender, EventArgs e)
        {
            // The widget is a flyout: it closes when it loses focus, unless the setting keeps it open.
            if (_settings.WidgetStaysOpen || !IsVisible)
            {
                return;
            }

            _closedOnDeactivateAt = DateTime.UtcNow;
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
