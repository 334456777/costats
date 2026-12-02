using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using Serilog;
using static costats.Infrastructure.Windows.NativeMethods;

namespace costats.App.Services;

/// <summary>
/// Registers the global toggle hotkey (<c>AppSettings.Hotkey</c>, default Ctrl+Alt+U) with
/// <c>RegisterHotKey</c> on a message-only window and toggles the widget when it fires.
/// </summary>
public sealed class HotkeyService : IDisposable
{
    private const int HotkeyId = 1;

    private readonly HwndSource _window;
    private readonly Action _onHotkey;

    public HotkeyService(string? hotkey, Action onHotkey)
    {
        _onHotkey = onHotkey;
        _window = new HwndSource(new HwndSourceParameters("costats-hotkey") { ParentWindow = HwndMessage });
        _window.AddHook(WndProc);

        var (key, modifiers) = ParseHotkey(hotkey);
        if (!RegisterHotKey(_window.Handle, HotkeyId, ToNative(modifiers) | ModNoRepeat, (uint)KeyInterop.VirtualKeyFromKey(key)))
        {
            Log.Warning("Could not register hotkey {Hotkey} (Win32 error {Error}); another app may own it",
                hotkey, Marshal.GetLastPInvokeError());
        }
    }

    public void Dispose()
    {
        UnregisterHotKey(_window.Handle, HotkeyId);
        _window.Dispose();
    }

    /// <summary>Parses "Ctrl+Alt+U"-style text; a missing key or modifier falls back to Ctrl+Alt+U.</summary>
    internal static (Key Key, ModifierKeys Modifiers) ParseHotkey(string? hotkey)
    {
        var modifiers = ModifierKeys.None;
        var key = Key.None;

        foreach (var token in (hotkey ?? string.Empty).Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (token.ToLowerInvariant())
            {
                case "ctrl" or "control": modifiers |= ModifierKeys.Control; break;
                case "alt": modifiers |= ModifierKeys.Alt; break;
                case "shift": modifiers |= ModifierKeys.Shift; break;
                case "win" or "windows": modifiers |= ModifierKeys.Windows; break;
                default: key = Enum.TryParse(token, ignoreCase: true, out Key parsed) ? parsed : Key.None; break;
            }
        }

        return (key == Key.None ? Key.U : key,
                modifiers == ModifierKeys.None ? ModifierKeys.Control | ModifierKeys.Alt : modifiers);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            _onHotkey();
            handled = true;
        }

        return IntPtr.Zero;
    }

    private static uint ToNative(ModifierKeys modifiers)
        => (modifiers.HasFlag(ModifierKeys.Alt) ? ModAlt : 0)
         | (modifiers.HasFlag(ModifierKeys.Control) ? ModControl : 0)
         | (modifiers.HasFlag(ModifierKeys.Shift) ? ModShift : 0)
         | (modifiers.HasFlag(ModifierKeys.Windows) ? ModWin : 0);
}
