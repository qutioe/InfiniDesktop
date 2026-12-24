using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace InfiniDesktop.Shell
{
    /// <summary>
    /// Phase 20 (#11): a tiny, almost invisible window put under the pointer for an instant when a canvas drag goes out to
    /// another program. Windows never saw the canvas's press (the hook claimed it), and a drag-and-drop needs a real one:
    /// so a marked press is injected while this window is under the pointer. It lands here (not on the other program),
    /// Windows now knows the button is down, and the drag-and-drop starts from this press, as in any program.
    /// </summary>
    internal sealed class PressCatcher : Form
    {
        private readonly IntPtr _marker;
        /// <summary>The injected press arrived (this window is already hidden again): start the drag-and-drop here.</summary>
        public event Action Pressed;

        public PressCatcher(IntPtr marker)
        {
            _marker = marker;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            Opacity = 0.02; // layered with a constant alpha: still hit by the pointer, practically invisible
            BackColor = Color.Black;
            Size = new Size(480, 480); // big enough that the pointer, still moving, is on it when the injected press is processed
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= 0x80 /* WS_EX_TOOLWINDOW */ | 0x08000000 /* WS_EX_NOACTIVATE */;
                return p;
            }
        }

        /// <summary>Shows it centred on the pointer (screen pixels).</summary>
        public void ShowAt(int x, int y)
        {
            SetWindowPos(Handle, (IntPtr)(-1) /* HWND_TOPMOST */, x - Width / 2, y - Height / 2, Width, Height, 0x0010 /* NOACTIVATE */ | 0x0040 /* SHOWWINDOW */);
        }

        public void HideNow() => ShowWindow(Handle, 0 /* SW_HIDE */);

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0201 /* WM_LBUTTONDOWN */ && GetMessageExtraInfo() == _marker)
            {
                ShowWindow(Handle, 0 /* SW_HIDE */); // out of the way before the drag-and-drop looks for what's under the pointer (shown the same way)
                Pressed?.Invoke();
                return;
            }
            base.WndProc(ref m);
        }

        [DllImport("user32")] private static extern IntPtr GetMessageExtraInfo();
        [DllImport("user32")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    }
}
