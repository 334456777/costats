using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Navigation;
using costats.App.Services;
using costats.App.ViewModels;
using costats.Application.Settings;
using costats.Infrastructure.Settings;
using Serilog;

namespace costats.App
{
    public partial class GlassWidgetWindow : Window
    {
        // A tray click arrives just after the click on the taskbar took the focus away and closed the widget.
        private static readonly TimeSpan TrayClickWindow = TimeSpan.FromMilliseconds(400);

        private const double DefaultHeight = 640;
        private const int WmEnterSizeMove = 0x0231;
        private const int WmExitSizeMove = 0x0232;

        private readonly SettingsWindow _settingsWindow;
        private readonly AppSettings _settings;
        private readonly JsonSettingsStore _settingsStore;
        private DateTime _closedOnDeactivateAt = DateTime.MinValue;

        public GlassWidgetWindow(
            PulseViewModel viewModel,
            SettingsWindow settingsWindow,
            ThemeService theme,
            AppSettings settings,
            JsonSettingsStore settingsStore)
        {
            InitializeComponent();
            DataContext = viewModel;
            _settingsWindow = settingsWindow;
            _settings = settings;
            _settingsStore = settingsStore;
            Height = settings.WidgetHeight is { } saved && saved >= MinHeight ? saved : DefaultHeight;
            theme.Attach(this);
            SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(OnWindowMessage);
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

        /// <summary>True while the user drags an edge (or the window): the tray then leaves its position alone.</summary>
        public bool IsInSizeMove { get; private set; }

        private IntPtr OnWindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == WmEnterSizeMove)
            {
                IsInSizeMove = true;
            }
            else if (message == WmExitSizeMove)
            {
                IsInSizeMove = false;
                SaveHeight();
            }

            return IntPtr.Zero;
        }

        /// <summary>Keeps the height the user dragged the widget to, for the next start.</summary>
        private void SaveHeight()
        {
            var height = Math.Round(ActualHeight);
            if (height == (_settings.WidgetHeight ?? DefaultHeight))
            {
                return;
            }

            _settings.WidgetHeight = height;
            _ = _settingsStore.SaveAsync(_settings, CancellationToken.None).ContinueWith(
                t => Log.Warning(t.Exception!.GetBaseException(), "Saving the widget height failed"),
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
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
