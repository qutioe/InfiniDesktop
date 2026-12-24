using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using InfiniDesktop.Surface;
using static InfiniDesktop.Native.NativeMethods;

namespace InfiniDesktop.Shell
{
    /// <summary>
    /// #5 (Phase 14): a framed canvas maximized without its frame shows this small strip when the pointer rests at the top
    /// edge: Restore (the frame comes back), Minimize, Close. It never takes the focus.
    /// </summary>
    internal sealed class TitleStrip : Window
    {
        public TitleStrip(Action restore, Action minimize, Action close)
        {
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            SizeToContent = SizeToContent.WidthAndHeight;
            Background = SurfaceTheme.B(SurfaceTheme.Panel);
            BorderBrush = SurfaceTheme.B(SurfaceTheme.Dim);
            BorderThickness = new Thickness(1);
            Title = "InfiniDesktop";
            Resources.MergedDictionaries.Add(SurfaceTheme.Resources); // the control surface's button look

            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 3, 6, 3) };
            row.Children.Add(new TextBlock
            {
                Text = "InfiniDesktop", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 12, 0),
                Foreground = SurfaceTheme.B(SurfaceTheme.Dim),
            });
            row.Children.Add(SurfaceTheme.Button("Restore", "Bring the window's frame back (F11 or Esc)", (o, e) => restore()));
            row.Children.Add(SurfaceTheme.Button("Minimize", "Minimize the canvas window", (o, e) => minimize()));
            row.Children.Add(SurfaceTheme.Button("Close", "Exit InfiniDesktop", (o, e) => close()));
            Content = row;

            SourceInitialized += (s, e) =>
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                SetExStyle(hwnd, GetExStyle(hwnd) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
            };
        }

        /// <summary>Shows it centred at the top of <paramref name="area"/> (screen pixels).</summary>
        public void ShowAt(Native.RECT area)
        {
            if (!IsVisible) Show();
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            GetWindowRect(hwnd, out Native.RECT me);
            SetWindowPos(hwnd, new IntPtr(-1) /* HWND_TOPMOST */, area.Left + (area.Width - me.Width) / 2, area.Top, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }

        /// <summary>Its rectangle on screen (pixels), or an empty one when hidden.</summary>
        public Native.RECT ScreenRect
        {
            get
            {
                if (!IsVisible) return default;
                GetWindowRect(new WindowInteropHelper(this).Handle, out Native.RECT r);
                return r;
            }
        }
    }
}
