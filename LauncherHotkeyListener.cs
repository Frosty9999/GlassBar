using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace GlassBar
{
    /// <summary>
    /// The system-wide shortcut that opens quick search (Alt+Space by default). Uses RegisterHotKey, so the keys are
    /// taken from other apps only while GlassBar runs. If another program already owns the shortcut (PowerToys Run
    /// also likes Alt+Space), registering fails and <see cref="Conflict"/> says so; pick another one in settings.
    /// </summary>
    internal sealed class LauncherHotkeyListener : IDisposable
    {
        private const int HotkeyId = 0x4742; // "GB"
        private const int WM_HOTKEY = 0x0312;
        private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_NOREPEAT = 0x4000;
        private const uint VK_SPACE = 0x20;

        private readonly Action _pressed;
        private readonly HwndSource _window;
        private bool _registered;

        /// <summary>True when the chosen shortcut is already taken by another program.</summary>
        public static bool Conflict { get; private set; }

        public LauncherHotkeyListener(Action pressed)
        {
            _pressed = pressed;

            // A hidden message-only window to receive WM_HOTKEY.
            HwndSourceParameters parameters = new HwndSourceParameters("GlassBarLauncherHotkey")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0,
                ParentWindow = new IntPtr(-3) // HWND_MESSAGE
            };
            _window = new HwndSource(parameters);
            _window.AddHook(WndProc);

            Register();
            Settings.Instance.PropertyChanged += Settings_PropertyChanged;
        }

        private void Settings_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Settings.LauncherHotkey))
            {
                Register();
            }
        }

        private void Register()
        {
            if (_registered)
            {
                UnregisterHotKey(_window.Handle, HotkeyId);
                _registered = false;
            }

            Conflict = false;
            uint modifiers;
            switch (Settings.Instance.LauncherHotkey)
            {
                case LauncherHotkey.AltSpace: modifiers = MOD_ALT; break;
                case LauncherHotkey.CtrlSpace: modifiers = MOD_CONTROL; break;
                case LauncherHotkey.CtrlAltSpace: modifiers = MOD_CONTROL | MOD_ALT; break;
                case LauncherHotkey.AltShiftSpace: modifiers = MOD_ALT | MOD_SHIFT; break;
                default: return; // Off
            }

            _registered = RegisterHotKey(_window.Handle, HotkeyId, modifiers | MOD_NOREPEAT, VK_SPACE);
            if (!_registered)
            {
                Conflict = true;
                App.LogError("Quick search shortcut " + Settings.Instance.LauncherHotkey + " is in use by another program",
                    new Win32Exception(Marshal.GetLastWin32Error()));
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
            {
                handled = true;
                _pressed();
            }

            return IntPtr.Zero;
        }

        public void Dispose()
        {
            Settings.Instance.PropertyChanged -= Settings_PropertyChanged;
            if (_registered)
            {
                UnregisterHotKey(_window.Handle, HotkeyId);
                _registered = false;
            }

            _window.RemoveHook(WndProc);
            _window.Dispose();
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);

        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    }
}
