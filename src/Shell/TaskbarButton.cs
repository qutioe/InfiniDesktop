using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using InfiniDesktop.Native;
using static InfiniDesktop.Native.NativeMethods;

namespace InfiniDesktop.Shell
{
    /// <summary>
    /// Phase 44 (docs/phase44-decisions.md): a button on Windows' own taskbar standing for a window on the canvas. Windows
    /// gives buttons to top-level windows only, so this is one: fully transparent, click-through, a few pixels big, placed on
    /// the canvas window's monitor (which decides whose taskbar shows it). Its picture on hover is ours (a DWM "iconic
    /// thumbnail"); its clicks, minimize and close arrive as window messages and are passed on.
    /// WS_EX_NOACTIVATE keeps Windows from picking it as the next window when a program is closed or minimized; the taskbar
    /// and Alt+Tab still activate it, which is what tells us the user chose it.
    /// </summary>
    internal sealed class TaskbarButton : IDisposable
    {
        public const string ClassName = "InfiniDesktopTaskbarButton";
        private static readonly Dictionary<IntPtr, TaskbarButton> s_all = new Dictionary<IntPtr, TaskbarButton>();
        private static WndProc s_proc; // rooted for the lifetime of the class registration

        public IntPtr Handle { get; private set; }
        public readonly string Key;

        /// <summary>The user chose it (the taskbar, Alt+Tab).</summary>
        public event Action Chosen;
        /// <summary>Its button was clicked while it was active (Windows asks the window to minimize).</summary>
        public event Action MinimizeRequested;
        /// <summary>The ✕ on its picture, Close window in its menu, Alt+F4.</summary>
        public event Action CloseRequested;
        /// <summary>Windows wants its picture, at most this big (pixels). Answer with <see cref="SetPicture"/>, now or later.</summary>
        public event Action<int, int> PictureWanted;
        /// <summary>A keyboard message while it is the active window. True: handled.</summary>
        public Func<int, IntPtr, IntPtr, bool> KeyPressed;

        private string _title;
        private RECT _place;
        private IntPtr _bigIcon, _smallIcon;
        private bool _quiet, _supplied;

        public TaskbarButton(string key, string groupId, string title, RECT monitor)
        {
            Key = key;
            _title = title ?? "";
            Register();
            _place = Spot(monitor);
            const int WS_CAPTION = 0x00C00000, WS_SYSMENU = 0x00080000, WS_MINIMIZEBOX = 0x00020000;
            const int WS_EX_APPWINDOW = 0x00040000, WS_EX_TRANSPARENT = 0x20;
            Handle = CreateWindowEx(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_APPWINDOW, ClassName, _title,
                                    WS_POPUP | WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX, _place.Left, _place.Top, _place.Width, _place.Height,
                                    IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
            if (Handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowEx(taskbar button)");
            s_all[Handle] = this;
            SetLayeredWindowAttributes(Handle, 0, 0, LWA_ALPHA);
            Attribute(7 /* FORCE_ICONIC_REPRESENTATION */);
            Attribute(10 /* HAS_ICONIC_BITMAP */);
            Attribute(11 /* DISALLOW_PEEK: there is nothing at its own place to peek at */);
            Attribute(12 /* EXCLUDED_FROM_PEEK */);
            SetGroup(groupId);
        }

        public static bool Is(IntPtr hwnd) => s_all.ContainsKey(hwnd);

        private void Attribute(int attribute) { int on = 1; DwmSetWindowAttribute(Handle, attribute, ref on, 4); }

        /// <summary>Shows the button (after its icon is set, so it doesn't appear with another).</summary>
        public void Show() => SetWindowPos(Handle, new IntPtr(1) /* HWND_BOTTOM */, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);

        /// <summary>The middle of a monitor: well inside it, whatever the scale and wherever its neighbours are.</summary>
        internal static RECT Spot(RECT monitor)
        {
            int x = monitor.Left + monitor.Width / 2, y = monitor.Top + monitor.Height / 2;
            return new RECT { Left = x, Top = y, Right = x + 16, Bottom = y + 16 };
        }

        public void Update(string title, RECT monitor)
        {
            title = title ?? "";
            if (title != _title) { _title = title; SetWindowText(Handle, title); }
            var spot = Spot(monitor);
            if (!spot.Equals(_place))
            {
                _place = spot;
                SetWindowPos(Handle, IntPtr.Zero, spot.Left, spot.Top, spot.Width, spot.Height, SWP_NOZORDER | SWP_NOACTIVATE);
            }
        }

        /// <summary>Takes over both icons.</summary>
        public void SetIcons(IntPtr big, IntPtr small)
        {
            SendMessage(Handle, 0x0080 /* WM_SETICON */, (IntPtr)1, big);
            SendMessage(Handle, 0x0080, IntPtr.Zero, small);
            FreeIcons();
            _bigIcon = big;
            _smallIcon = small;
        }

        private void FreeIcons()
        {
            if (_bigIcon != IntPtr.Zero) DestroyIcon(_bigIcon);
            if (_smallIcon != IntPtr.Zero) DestroyIcon(_smallIcon);
            _bigIcon = _smallIcon = IntPtr.Zero;
        }

        /// <summary>Makes it the active window without counting as the user choosing it (its window on the canvas got the keyboard).</summary>
        public void ActivateQuietly()
        {
            _quiet = true;
            try { SetForegroundWindow(Handle); }
            finally { _quiet = false; }
        }

        /// <summary>The picture Windows asked for (a 32-bit bitmap no bigger than it said; the caller keeps ownership).</summary>
        public void SetPicture(IntPtr bitmap)
        {
            int hr = DwmSetIconicThumbnail(Handle, bitmap, 0);
            if (hr != 0) Log.Info($"Taskbar button picture refused: 0x{hr:X8}");
            _supplied = hr == 0;
        }

        /// <summary>What it shows changed: Windows drops the picture it has, and asks again when it needs one.</summary>
        public void PictureChanged()
        {
            if (!_supplied) return;
            _supplied = false;
            DwmInvalidateIconicBitmaps(Handle);
        }

        /// <summary>Windows holds a picture of ours, which a change would make stale.</summary>
        public bool HasPicture => _supplied;

        private static void Register()
        {
            if (s_proc != null) return;
            WndProc proc = Proc;
            var wc = new WNDCLASSEX { cbSize = Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc), hInstance = GetModuleHandle(null), lpszClassName = ClassName };
            if (RegisterClassEx(ref wc) == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "RegisterClassEx(taskbar button)");
            s_proc = proc;
        }

        /// <summary>The pointer is over Windows' taskbar (either kind of monitor's).</summary>
        private static bool PointerOnTaskbar()
        {
            if (!GetCursorPos(out POINT p)) return false;
            string root = GetClassName(GetAncestor(WindowFromPoint(p), 2 /* GA_ROOT */));
            return root == "Shell_TrayWnd" || root == "Shell_SecondaryTrayWnd";
        }

        private static IntPtr Proc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (!s_all.TryGetValue(hwnd, out var self)) return DefWindowProc(hwnd, msg, wParam, lParam);
            switch (msg)
            {
                case 0x0006: // WM_ACTIVATE (not WA_INACTIVE)
                    if ((wParam.ToInt64() & 0xFFFF) != 0 && !self._quiet) self.Chosen?.Invoke();
                    break;
                case 0x0112: // WM_SYSCOMMAND
                    switch ((int)(wParam.ToInt64() & 0xFFF0))
                    {
                        case 0xF060: self.CloseRequested?.Invoke(); return IntPtr.Zero; // SC_CLOSE
                        case 0xF020: // SC_MINIMIZE: from its button if it's the active window; "minimize all" may ask any window
                            // The taskbar doesn't notice our control window becoming active (it has no button), so it takes the
                            // last active stand-in for the active one still, and asks to minimize it. The user chose it.
                            bool active = GetForegroundWindow() == hwnd, fromTaskbar = PointerOnTaskbar();
                            Log.Info($"Taskbar button {self._title}: minimize asked (active {active}, pointer on the taskbar {fromTaskbar})");
                            if (active) self.MinimizeRequested?.Invoke();
                            else if (fromTaskbar) self.Chosen?.Invoke();
                            return IntPtr.Zero;
                        case 0xF010: case 0xF000: case 0xF030: return IntPtr.Zero; // SC_MOVE, SC_SIZE, SC_MAXIMIZE
                    }
                    break;
                // A bare WM_CLOSE is a program asking InfiniDesktop to exit (taskkill sends one to every window): the control
                // window does that. It must not close windows on the canvas.
                case 0x0010: return IntPtr.Zero;
                case 0x0323: // WM_DWMSENDICONICTHUMBNAIL
                    self.PictureWanted?.Invoke((int)((lParam.ToInt64() >> 16) & 0xFFFF), (int)(lParam.ToInt64() & 0xFFFF));
                    return IntPtr.Zero;
                case 0x02E0: return IntPtr.Zero; // WM_DPICHANGED: its size doesn't matter
                case 0x0014: return new IntPtr(1); // WM_ERASEBKGND
                case 0x0100: case 0x0101: case 0x0102: case 0x0104: case 0x0105: // keys and characters
                    if (self.KeyPressed?.Invoke((int)msg, wParam, lParam) == true) return IntPtr.Zero;
                    break;
            }
            return DefWindowProc(hwnd, msg, wParam, lParam);
        }

        public void Dispose()
        {
            if (Handle == IntPtr.Zero) return;
            SetGroup(null);
            IntPtr h = Handle;
            s_all.Remove(h);
            DestroyWindow(h);
            Handle = IntPtr.Zero;
            FreeIcons();
        }

        // ───────────────────────── Grouping (the shell's window properties) ─────────────────────────

        /// <summary>Buttons with the same id are one group on the taskbar (one plugin's windows). Null removes the properties.</summary>
        private void SetGroup(string id)
        {
            try
            {
                var iid = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
                if (SHGetPropertyStoreForWindow(Handle, ref iid, out IPropertyStore store) != 0 || store == null) return;
                try
                {
                    // Not pinnable: a pin would start InfiniDesktop.exe, not the plugin. (Set before the id, or it's ignored.)
                    var prevent = new PROPERTYKEY { fmtid = AppUserModel, pid = 9 };
                    var appId = new PROPERTYKEY { fmtid = AppUserModel, pid = 5 };
                    var yes = id == null ? default : new PROPVARIANT { vt = 11 /* VT_BOOL */, value = new IntPtr(0xFFFF) };
                    store.SetValue(ref prevent, ref yes);
                    IntPtr text = id == null ? IntPtr.Zero : Marshal.StringToCoTaskMemUni(id);
                    var value = id == null ? default : new PROPVARIANT { vt = 31 /* VT_LPWSTR */, value = text };
                    store.SetValue(ref appId, ref value);
                    store.Commit();
                    if (text != IntPtr.Zero) Marshal.FreeCoTaskMem(text);
                }
                finally { Marshal.ReleaseComObject(store); }
            }
            catch (Exception ex) when (ex is COMException || ex is EntryPointNotFoundException) { Log.Info("Taskbar button group: " + ex.Message); }
        }

        /// <summary>A group id: at most 128 characters, no spaces.</summary>
        internal static string GroupId(string pluginKey)
        {
            var sb = new System.Text.StringBuilder("InfiniDesktop.Canvas.");
            foreach (char c in pluginKey ?? "") sb.Append(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_' ? c : '_');
            return sb.Length <= 128 ? sb.ToString() : sb.ToString(0, 128);
        }

        private static readonly Guid AppUserModel = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

        [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct PROPERTYKEY { public Guid fmtid; public uint pid; }
        [StructLayout(LayoutKind.Sequential)] private struct PROPVARIANT { public ushort vt, r1, r2, r3; public IntPtr value, more; }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
            [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
            [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);
            [PreserveSig] int Commit();
        }

        [DllImport("shell32")] private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid, out IPropertyStore store);
        [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
        [DllImport("dwmapi")] private static extern int DwmSetIconicThumbnail(IntPtr hwnd, IntPtr bitmap, uint flags);
        [DllImport("dwmapi")] private static extern int DwmInvalidateIconicBitmaps(IntPtr hwnd);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool SetWindowText(IntPtr hwnd, string text);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32")] private static extern bool DestroyIcon(IntPtr icon);
    }
}
