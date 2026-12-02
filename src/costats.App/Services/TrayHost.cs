using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using costats.App.ViewModels;
using costats.Application;
using costats.Application.Pulse;
using costats.Infrastructure.Windows;
using H.NotifyIcon;
using Microsoft.Win32;
using Serilog;

namespace costats.App.Services;

/// <summary>The tray icon and its menu; shows, hides and places the widget.</summary>
public sealed class TrayHost : IDisposable
{
    private const double WidgetMargin = 12;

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

        _taskbarIcon = new TaskbarIcon
        {
            Icon = CreateIcon(),
            ToolTipText = "costats"
        };
        _taskbarIcon.TrayLeftMouseUp += OnTrayLeftClick;
        // The second of two quick clicks arrives as a double click, and its button-up is not reported.
        _taskbarIcon.TrayMouseDoubleClick += OnTrayLeftClick;
        _taskbarIcon.TrayRightMouseUp += OnTrayRightClick;
        _taskbarIcon.ForceCreate(enablesEfficiencyMode: false);

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        _widgetWindow.SizeChanged += OnWidgetSizeChanged;
    }

    private enum MenuCommand
    {
        ShowWidget = 1,
        Refresh,
        Settings,
        Exit
    }

    public void ShowWidget()
    {
        PositionWidget();

        var wasVisible = _widgetWindow.IsVisible;
        if (!wasVisible)
        {
            _widgetWindow.Show();
        }

        _widgetWindow.Activate();

        // Opening the widget refreshes Claude quietly.
        if (!wasVisible)
        {
            _viewModel.RefreshSilentlyAsync().Forget("Silent refresh on open");
        }
    }

    public void ToggleWidget()
    {
        if (_widgetWindow.IsVisible)
        {
            _widgetWindow.Hide();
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

    private static Icon CreateIcon()
    {
        using var stream = typeof(TrayHost).Assembly.GetManifestResourceStream("costats.App.Resources.tray-icon.ico")
            ?? throw new InvalidOperationException("程序中缺少托盘图标资源。");
        // Ask for the tray's own size (16 px at 100% scaling, 24 px at 150%) so Windows does not
        // shrink the 32 px frame; the small frames are drawn without grid lines to stay sharp.
        var size = NativeMethods.GetSystemMetrics(NativeMethods.SmCxSmIcon);
        return new Icon(stream, size, size);
    }

    private void OnTrayLeftClick(object? sender, EventArgs e) => ToggleWidget();

    private void OnTrayRightClick(object? sender, EventArgs e) => ShowTrayMenu();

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

    /// <summary>
    /// Shows the tray menu as a classic Win32 popup menu, like Explorer's own tray menus. It opens
    /// with its bottom-left corner at the cursor; Windows flips it when that does not fit on screen.
    /// </summary>
    private void ShowTrayMenu()
    {
        var menu = NativeMethods.CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            Log.Warning("Creating the tray menu failed (error {Error})", Marshal.GetLastPInvokeError());
            return;
        }

        try
        {
            NativeMethods.AppendMenu(menu, NativeMethods.MfString, (nuint)MenuCommand.ShowWidget, "显示小组件");
            NativeMethods.AppendMenu(menu, NativeMethods.MfString, (nuint)MenuCommand.Refresh, "立即刷新");
            NativeMethods.AppendMenu(menu, NativeMethods.MfSeparator, 0, null);
            NativeMethods.AppendMenu(menu, NativeMethods.MfString, (nuint)MenuCommand.Settings, "设置…");
            NativeMethods.AppendMenu(menu, NativeMethods.MfSeparator, 0, null);
            NativeMethods.AppendMenu(menu, NativeMethods.MfString, (nuint)MenuCommand.Exit, "退出");
            // The default item is drawn in bold, as the action a left click also takes.
            NativeMethods.SetMenuDefaultItem(menu, (uint)MenuCommand.ShowWidget, 0);

            // The menu's owner must be in the foreground, or the menu stays open after a click elsewhere.
            // A window of our own owns the menu: one owned by H.NotifyIcon's window closes as soon as it opens.
            _menuOwner ??= new HwndSource(new HwndSourceParameters("costats tray menu")
            {
                Width = 0,
                Height = 0,
                WindowStyle = NativeMethods.WsPopup
            });
            var owner = _menuOwner.Handle;
            NativeMethods.GetCursorPos(out var cursor);
            NativeMethods.SetForegroundWindow(owner);
            var command = NativeMethods.TrackPopupMenuEx(
                menu,
                NativeMethods.TpmBottomAlign | NativeMethods.TpmRightButton | NativeMethods.TpmReturnCmd | NativeMethods.TpmNoNotify,
                cursor.X,
                cursor.Y,
                owner,
                IntPtr.Zero);
            // Lets the menu close properly the next time it is opened (see TrackPopupMenu's remarks).
            NativeMethods.PostMessage(owner, NativeMethods.WmNull, IntPtr.Zero, IntPtr.Zero);
            Run((MenuCommand)command);
        }
        finally
        {
            NativeMethods.DestroyMenu(menu);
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
                _pulseOrchestrator.RefreshAsync(showProgress: true).Forget("Refresh from the tray menu");
                break;
            case MenuCommand.Settings:
                _settingsWindow.ShowCentered();
                break;
            case MenuCommand.Exit:
                System.Windows.Application.Current.Shutdown();
                break;
        }
    }

    private void PositionWidget()
    {
        // The widget is as tall as its content, up to the screen's work area; beyond that the content scrolls.
        _widgetWindow.MaxHeight = SystemParameters.WorkArea.Height - 2 * WidgetMargin;
        var height = _widgetWindow.ActualHeight > 0 ? _widgetWindow.ActualHeight : _widgetWindow.MaxHeight;
        var position = _taskbarPosition.GetWidgetPosition(_widgetWindow.Width, height, WidgetMargin);
        _widgetWindow.Left = position.X;
        _widgetWindow.Top = position.Y;
    }
}
