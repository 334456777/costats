using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using H.NotifyIcon;
using costats.App.ViewModels;
using costats.Application.Pulse;
using Microsoft.Win32;
using Serilog;

namespace costats.App.Services
{
    public sealed class TrayHost : IDisposable
    {
        private readonly TaskbarIcon _taskbarIcon;
        private readonly GlassWidgetWindow _widgetWindow;
        private readonly SettingsWindow _settingsWindow;
        private readonly PulseOrchestrator _pulseOrchestrator;
        private readonly PulseViewModel _viewModel;
        private readonly TaskbarPositionService _taskbarPosition;
        private HwndSource? _menuOwner;

        public TrayHost(
            PulseViewModel viewModel,
            GlassWidgetWindow widgetWindow,
            SettingsWindow settingsWindow,
            PulseOrchestrator pulseOrchestrator,
            TaskbarPositionService taskbarPosition)
        {
            _viewModel = viewModel;
            _widgetWindow = widgetWindow;
            _settingsWindow = settingsWindow;
            _pulseOrchestrator = pulseOrchestrator;
            _taskbarPosition = taskbarPosition;

            _taskbarIcon = new TaskbarIcon();
            _taskbarIcon.Icon = CreateIcon();
            _taskbarIcon.ToolTipText = "costats";
            _taskbarIcon.TrayLeftMouseUp += OnTrayLeftClick;
            // The second of two quick clicks arrives as a double click, and its button-up is not reported.
            _taskbarIcon.TrayMouseDoubleClick += OnTrayLeftClick;
            _taskbarIcon.TrayRightMouseUp += OnTrayRightClick;
            _taskbarIcon.ForceCreate(enablesEfficiencyMode: false);

            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            _widgetWindow.SizeChanged += OnWidgetSizeChanged;
        }

        private void OnTrayLeftClick(object? sender, EventArgs e)
        {
            ToggleWidget();
        }

        private static Icon CreateIcon()
        {
            using var stream = typeof(TrayHost).Assembly.GetManifestResourceStream("costats.App.Resources.tray-icon.ico")
                ?? throw new InvalidOperationException("程序中缺少托盘图标资源。");
            // Ask for the tray's own size (16 px at 100% scaling, 24 px at 150%) so Windows does not
            // shrink the 32 px frame; the small frames are drawn without grid lines to stay sharp.
            var size = GetSystemMetrics(SmallIconWidth);
            return new Icon(stream, size, size);
        }

        private const int SmallIconWidth = 49; // SM_CXSMICON

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        private enum MenuCommand
        {
            ShowWidget = 1,
            Refresh,
            Settings,
            Exit
        }

        private void OnTrayRightClick(object? sender, EventArgs e) => ShowTrayMenu();

        /// <summary>
        /// Shows the tray menu as a classic Win32 popup menu, like Explorer's own tray menus. It opens
        /// with its bottom-left corner at the cursor; Windows flips it when that does not fit on screen.
        /// </summary>
        private void ShowTrayMenu()
        {
            var menu = CreatePopupMenu();
            if (menu == IntPtr.Zero)
            {
                Log.Warning("Creating the tray menu failed (error {Error})", Marshal.GetLastWin32Error());
                return;
            }

            try
            {
                AppendMenu(menu, MfString, (nuint)MenuCommand.ShowWidget, "显示小组件");
                AppendMenu(menu, MfString, (nuint)MenuCommand.Refresh, "立即刷新");
                AppendMenu(menu, MfSeparator, 0, null);
                AppendMenu(menu, MfString, (nuint)MenuCommand.Settings, "设置…");
                AppendMenu(menu, MfSeparator, 0, null);
                AppendMenu(menu, MfString, (nuint)MenuCommand.Exit, "退出");
                // The default item is drawn in bold, as the action a left click also takes.
                SetMenuDefaultItem(menu, (uint)MenuCommand.ShowWidget, 0);

                // The menu's owner must be in the foreground, or the menu stays open after a click elsewhere.
                // A window of our own owns the menu: one owned by H.NotifyIcon's window closes as soon as it opens.
                _menuOwner ??= new HwndSource(new HwndSourceParameters("costats tray menu")
                {
                    Width = 0,
                    Height = 0,
                    WindowStyle = WsPopup
                });
                var owner = _menuOwner.Handle;
                GetCursorPos(out var cursor);
                SetForegroundWindow(owner);
                var command = TrackPopupMenuEx(
                    menu, TpmBottomAlign | TpmRightButton | TpmReturnCmd | TpmNoNotify, cursor.X, cursor.Y, owner, IntPtr.Zero);
                // Lets the menu close properly the next time it is opened (see TrackPopupMenu's remarks).
                PostMessage(owner, WmNull, IntPtr.Zero, IntPtr.Zero);
                Run((MenuCommand)command);
            }
            finally
            {
                DestroyMenu(menu);
            }
        }

        private void Run(MenuCommand command)
        {
            switch (command)
            {
                case MenuCommand.ShowWidget:
                    ShowWidget();
                    break;
                case MenuCommand.Refresh:
                    _ = _pulseOrchestrator.RefreshAsync(showProgress: true);
                    break;
                case MenuCommand.Settings:
                    ShowSettings();
                    break;
                case MenuCommand.Exit:
                    System.Windows.Application.Current.Shutdown();
                    break;
            }
        }

        private const uint MfString = 0x0000;
        private const uint MfSeparator = 0x0800;
        private const uint TpmRightButton = 0x0002;
        private const uint TpmBottomAlign = 0x0020;
        private const uint TpmNoNotify = 0x0080;
        private const uint TpmReturnCmd = 0x0100;
        private const uint WmNull = 0x0000;
        private const int WsPopup = unchecked((int)0x80000000);

        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)]
        private static extern bool AppendMenu(IntPtr menu, uint flags, nuint id, string? text);

        [DllImport("user32.dll")]
        private static extern bool SetMenuDefaultItem(IntPtr menu, uint item, uint byPosition);

        [DllImport("user32.dll")]
        private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr owner, IntPtr parameters);

        [DllImport("user32.dll")]
        private static extern bool DestroyMenu(IntPtr menu);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out NativePoint point);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        public void ShowSettings() => _settingsWindow.ShowCentered();

        public void ShowWidget()
        {
            PositionWidget();

            var wasVisible = _widgetWindow.IsVisible;

            if (!wasVisible)
            {
                _widgetWindow.Show();
            }

            _widgetWindow.Activate();

            // Silently refresh Claude when the panel opens
            if (!wasVisible)
            {
                _ = _viewModel.RefreshSilentlyAsync().ContinueWith(
                    t => Log.Warning(t.Exception!.GetBaseException(), "Silent provider refresh failed"),
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            }
        }

        public void HideWidget()
        {
            _widgetWindow.Hide();
        }

        public void ToggleWidget()
        {
            if (_widgetWindow.IsVisible)
            {
                HideWidget();
            }
            else if (!_widgetWindow.ConsumeClosedByClickElsewhere())
            {
                ShowWidget();
            }
        }

        public void Dispose()
        {
            _widgetWindow.SizeChanged -= OnWidgetSizeChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _taskbarIcon.Dispose();
            _menuOwner?.Dispose();
            _widgetWindow.Close();
            _settingsWindow.Close();
        }

        private void OnWidgetSizeChanged(object sender, SizeChangedEventArgs e)
        {
            // The height follows the content, so the widget is placed again to stay just above the taskbar.
            if (_widgetWindow.IsVisible)
            {
                PositionWidget();
            }
        }

        private void OnDisplaySettingsChanged(object? sender, EventArgs e)
        {
            if (_widgetWindow.IsVisible)
            {
                PositionWidget();
            }
        }

        private void PositionWidget()
        {
            const double margin = 12;
            // The widget is as tall as its content, up to the screen's work area; beyond that the content scrolls.
            _widgetWindow.MaxHeight = SystemParameters.WorkArea.Height - 2 * margin;
            var height = _widgetWindow.ActualHeight > 0 ? _widgetWindow.ActualHeight : _widgetWindow.MaxHeight;
            var position = _taskbarPosition.GetWidgetPosition(_widgetWindow.Width, height, margin);
            _widgetWindow.Left = position.X;
            _widgetWindow.Top = position.Y;
        }
    }
}
