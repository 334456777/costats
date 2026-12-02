using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using Serilog;

namespace costats.App.Services
{
    /// <summary>
    /// Registers the global toggle hotkey (<c>AppSettings.Hotkey</c>, default Ctrl+Alt+U) with
    /// <c>RegisterHotKey</c> on a message-only window and toggles the widget when it fires.
    /// </summary>
    public sealed class HotkeyService : IDisposable
    {
        private const int HotkeyId = 1;
        private const int WM_HOTKEY = 0x0312;
        private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;
        private static readonly IntPtr HWND_MESSAGE = new(-3);

        private readonly HwndSource _window;
        private readonly Action _onHotkey;

        public HotkeyService(string? hotkey, Action onHotkey)
        {
            _onHotkey = onHotkey;
            _window = new HwndSource(new HwndSourceParameters("costats-hotkey") { ParentWindow = HWND_MESSAGE });
            _window.AddHook(WndProc);

            var (key, modifiers) = ParseHotkey(hotkey);
            if (!RegisterHotKey(_window.Handle, HotkeyId, ToNative(modifiers) | MOD_NOREPEAT, (uint)KeyInterop.VirtualKeyFromKey(key)))
            {
                Log.Warning("Could not register hotkey {Hotkey} (Win32 error {Error}); another app may own it",
                    hotkey, Marshal.GetLastWin32Error());
            }
        }

        public void Dispose()
        {
            UnregisterHotKey(_window.Handle, HotkeyId);
            _window.Dispose();
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
            {
                _onHotkey();
                handled = true;
            }

            return IntPtr.Zero;
        }

        private static uint ToNative(ModifierKeys modifiers)
            => (modifiers.HasFlag(ModifierKeys.Alt) ? MOD_ALT : 0)
             | (modifiers.HasFlag(ModifierKeys.Control) ? MOD_CONTROL : 0)
             | (modifiers.HasFlag(ModifierKeys.Shift) ? MOD_SHIFT : 0)
             | (modifiers.HasFlag(ModifierKeys.Windows) ? MOD_WIN : 0);

        /// <summary>Parses "Ctrl+Alt+U"-style text; a missing key or modifier falls back to Ctrl+Alt+U.</summary>
        internal static (Key key, ModifierKeys modifiers) ParseHotkey(string? hotkey)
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
                    default: key = Enum.TryParse(token, true, out Key parsed) ? parsed : Key.None; break;
                }
            }

            return (key == Key.None ? Key.U : key,
                    modifiers == ModifierKeys.None ? ModifierKeys.Control | ModifierKeys.Alt : modifiers);
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    }
}
