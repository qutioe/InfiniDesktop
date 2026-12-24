using System;
using System.Runtime.InteropServices;

namespace InfiniDesktop.Surface
{
    /// <summary>
    /// A system-wide hotkey (Phase 6 decision F1: show/hide the control surface from anywhere), via RegisterHotKey on the
    /// app's hidden control window. Text form: modifiers and a key joined by '+', e.g. "Win+Alt+Space" or "Ctrl+Shift+F12".
    /// </summary>
    internal sealed class GlobalHotkey : IDisposable
    {
        private const int WM_HOTKEY = 0x0312, Id = 0x6D01;
        private const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8, MOD_NOREPEAT = 0x4000;

        private readonly IntPtr _hwnd;
        private bool _registered;

        public event Action Pressed;

        public GlobalHotkey(IntPtr hwnd) { _hwnd = hwnd; }

        /// <summary>Parses "Win+Alt+Space" into RegisterHotKey's modifiers and virtual key. False if it isn't a valid combination.</summary>
        public static bool TryParse(string text, out uint modifiers, out uint vk)
        {
            modifiers = 0; vk = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            foreach (var raw in text.Split('+'))
            {
                string part = raw.Trim();
                switch (part.ToLowerInvariant())
                {
                    case "win": case "windows": modifiers |= MOD_WIN; continue;
                    case "alt": modifiers |= MOD_ALT; continue;
                    case "ctrl": case "control": modifiers |= MOD_CONTROL; continue;
                    case "shift": modifiers |= MOD_SHIFT; continue;
                }
                if (vk != 0) return false; // two keys
                if (part.Length == 1 && char.IsLetterOrDigit(part[0])) { vk = char.ToUpperInvariant(part[0]); continue; }
                if (!Enum.TryParse(part, ignoreCase: true, out System.Windows.Forms.Keys key) || int.TryParse(part, out _)) return false;
                vk = (uint)(key & System.Windows.Forms.Keys.KeyCode);
                if (vk == 0) return false;
            }
            // A bare key would swallow ordinary typing everywhere: require a modifier (function keys excepted).
            // Shift alone is ordinary typing too.
            bool functionKey = vk >= 0x70 && vk <= 0x87;
            return vk != 0 && ((modifiers & ~MOD_SHIFT) != 0 || functionKey);
        }

        public bool Register(string text, out string error)
        {
            Unregister();
            error = null;
            if (string.IsNullOrWhiteSpace(text)) return true; // none wanted
            if (!TryParse(text, out uint mods, out uint vk)) { error = "not a valid key combination"; return false; }
            if (!RegisterHotKey(_hwnd, Id, mods | MOD_NOREPEAT, vk))
            {
                error = $"already in use by another program (error {Marshal.GetLastWin32Error()})";
                return false;
            }
            _registered = true;
            return true;
        }

        public void Unregister()
        {
            if (!_registered) return;
            UnregisterHotKey(_hwnd, Id);
            _registered = false;
        }

        public IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY && wParam.ToInt64() == Id)
            {
                handled = true;
                Pressed?.Invoke();
            }
            return IntPtr.Zero;
        }

        public void Dispose() => Unregister();

        [DllImport("user32", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);
        [DllImport("user32")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    }
}
