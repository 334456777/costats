using static costats.Infrastructure.Windows.NativeMethods;

namespace costats.Infrastructure.Windows;

/// <summary>
/// DWM rounded corners, the Mica backdrop and its light or dark tint for borderless windows.
/// Both windows use Mica: Acrylic lets a bright wallpaper through, so in dark mode the widget came out
/// more than twice as bright as Settings.
/// </summary>
public sealed class GlassBackdropService
{
    /// <summary>True on Windows 11 22H2 and later, where DWM draws Mica.</summary>
    public bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);

    public void ApplyBackdrop(IntPtr hwnd, bool dark)
    {
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            return;
        }

        SetAttribute(hwnd, DwmwaWindowCornerPreference, DwmwcpRound);

        // The backdrop takes its tint from the window's immersive dark mode flag.
        SetAttribute(hwnd, DwmwaUseImmersiveDarkMode, dark ? 1 : 0);

        if (IsSupported)
        {
            SetAttribute(hwnd, DwmwaSystemBackdropType, DwmsbtMainWindow);
        }
    }

    private static void SetAttribute(IntPtr hwnd, int attribute, int value)
        => DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int));
}
