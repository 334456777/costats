using System.Runtime.InteropServices;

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

        int cornerPreference = DWMWCP_ROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPreference, sizeof(int));

        // The backdrop takes its tint from the window's immersive dark mode flag.
        int useDark = dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));

        if (IsSupported)
        {
            int backdropType = DWMSBT_MAINWINDOW;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdropType, sizeof(int));
        }
    }

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_MAINWINDOW = 2; // Mica

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        ref int pvAttribute,
        int cbAttribute);
}
