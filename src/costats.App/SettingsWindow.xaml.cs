using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using costats.App.Services;
using costats.App.ViewModels;
using costats.Infrastructure.Windows;

namespace costats.App
{
    public partial class SettingsWindow : Window
    {
        public SettingsWindow(SettingsViewModel viewModel, ThemeService theme)
        {
            InitializeComponent();
            DataContext = viewModel;
            theme.Attach(this, BackdropKind.Mica);
            MouseLeftButtonDown += OnMouseLeftButtonDown;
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

        private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                DragMove();
            }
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

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            Hide();
        }

        private async void OnSaveClaudeSessionKeyClick(object sender, RoutedEventArgs e)
        {
            if (DataContext is SettingsViewModel viewModel)
            {
                await viewModel.SaveClaudeSessionKeyAsync(ClaudeSessionKeyBox.Password);
                ClaudeSessionKeyBox.Clear();
            }
        }

        private async void OnClearClaudeSessionKeyClick(object sender, RoutedEventArgs e)
        {
            if (DataContext is SettingsViewModel viewModel)
            {
                await viewModel.SaveClaudeSessionKeyAsync(string.Empty);
                ClaudeSessionKeyBox.Clear();
            }
        }

        private async void OnSaveClaudeAdminKeyClick(object sender, RoutedEventArgs e)
        {
            if (DataContext is SettingsViewModel viewModel)
            {
                await viewModel.SaveClaudeAdminKeyAsync(ClaudeAdminKeyBox.Password);
                ClaudeAdminKeyBox.Clear();
            }
        }

        private async void OnClearClaudeAdminKeyClick(object sender, RoutedEventArgs e)
        {
            if (DataContext is SettingsViewModel viewModel)
            {
                await viewModel.SaveClaudeAdminKeyAsync(string.Empty);
                ClaudeAdminKeyBox.Clear();
            }
        }
    }
}
