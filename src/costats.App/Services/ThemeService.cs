using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using costats.Application.Settings;
using costats.Infrastructure.Windows;
using Microsoft.Win32;

namespace costats.App.Services;

/// <summary>
/// Applies the color theme: WPF's Fluent theme (<see cref="System.Windows.Application.ThemeMode"/>) for controls
/// and brushes, and the matching light or dark backdrop tint on every window that <see cref="Attach"/> registered.
/// </summary>
public sealed class ThemeService : IDisposable
{
    public static IReadOnlyList<string> Choices { get; } = ["System", "Light", "Dark"];

    private readonly GlassBackdropService _backdrop;
    private readonly List<(Window Window, BackdropKind Kind)> _windows = [];
    private string _choice;

    public ThemeService(AppSettings settings, GlassBackdropService backdrop)
    {
        _backdrop = backdrop;
        _choice = Normalize(settings.Theme);
        ApplyThemeMode();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    /// <summary>Whether the effective theme is dark (the Windows app setting when the choice is "System").</summary>
    public bool IsDark => _choice switch
    {
        "Dark" => true,
        "Light" => false,
        _ => SystemUsesDarkTheme()
    };

    public void Apply(string choice)
    {
        _choice = Normalize(choice);
        ApplyThemeMode();
        RefreshWindows();
    }

    /// <summary>
    /// Gives a borderless window the DWM backdrop. Its background must be transparent for the backdrop to show;
    /// where DWM has no backdrop (before Windows 11 22H2) the window gets the theme's solid background instead.
    /// </summary>
    public void Attach(Window window, BackdropKind kind)
    {
        _windows.Add((window, kind));
        window.SourceInitialized += (_, _) => ApplyBackdrop(window, kind);
    }

    public void Dispose() => SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;

    private void ApplyThemeMode()
    {
#pragma warning disable WPF0001 // Fluent ThemeMode is marked experimental in .NET 10.
        System.Windows.Application.Current.ThemeMode = _choice switch
        {
            "Light" => ThemeMode.Light,
            "Dark" => ThemeMode.Dark,
            _ => ThemeMode.System
        };
#pragma warning restore WPF0001
    }

    private void RefreshWindows()
    {
        foreach (var (window, kind) in _windows)
        {
            ApplyBackdrop(window, kind);
        }
    }

    private void ApplyBackdrop(Window window, BackdropKind kind)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        if (_backdrop.IsSupported)
        {
            window.Background = Brushes.Transparent;
            if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
            {
                target.BackgroundColor = Colors.Transparent;
            }
        }
        else
        {
            window.SetResourceReference(Window.BackgroundProperty,"SolidBackgroundFillColorBaseBrush");
        }

        _backdrop.ApplyBackdrop(hwnd, kind, IsDark);
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (_choice == "System" && e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(RefreshWindows);
        }
    }

    private static string Normalize(string? choice)
        => Choices.FirstOrDefault(c => c.Equals(choice, StringComparison.OrdinalIgnoreCase)) ?? "System";

    private static bool SystemUsesDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch
        {
            return false;
        }
    }
}
