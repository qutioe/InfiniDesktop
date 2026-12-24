using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace InfiniDesktop.Shell
{
    /// <summary>
    /// Explorer-style in-place rename: a small borderless top-level window with a text box over the icon's label.
    /// Enter or clicking away commits; Esc cancels. Being its own top-level window, it can take keyboard focus without the
    /// canvas (which lives inside Explorer's Progman window) having to fight Explorer for focus.
    /// </summary>
    internal sealed class RenameBox : Window
    {
        private readonly TextBox _box;
        private readonly string _original;
        private readonly Action<string> _commit;
        private bool _done;

        /// <param name="at">The label's top-left corner, in screen pixels.</param>
        /// <param name="width">The label's size, in DIPs.</param>
        public static RenameBox Begin(Native.POINT at, double width, double height, string currentName, bool isFolder, Action<string> commit)
        {
            var box = new RenameBox(at, width, height, currentName, isFolder, commit);
            box.Show();
            return box;
        }

        private RenameBox(Native.POINT at, double width, double height, string currentName, bool isFolder, Action<string> commit)
        {
            _original = currentName;
            _commit = commit;

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            ShowActivated = true;
            Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x24, 0x30));
            WindowStartupLocation = WindowStartupLocation.Manual;
            Width = Math.Max(160, width + 40);
            Height = Math.Max(24, height + 6);
            // By pixels (Phase 44): WPF turns Left/Top into pixels with one monitor's scale. Again once shown: arriving on a
            // monitor with another scale, WPF resizes the window and may shift it.
            void Place() => Native.NativeMethods.SetWindowPos(new WindowInteropHelper(this).Handle, IntPtr.Zero, at.X - 3, at.Y - 3, 0, 0,
                                                              Native.NativeMethods.SWP_NOSIZE | Native.NativeMethods.SWP_NOZORDER | Native.NativeMethods.SWP_NOACTIVATE);
            SourceInitialized += (s, e) => Place();
            Loaded += (s, e) => Place();

            _box = new TextBox
            {
                Text = currentName,
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 12,
                Foreground = Brushes.White,
                Background = Brushes.Transparent,
                CaretBrush = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x73, 0xA6, 0xFF)),
                BorderThickness = new Thickness(1),
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(2, 0, 2, 0),
            };
            Content = _box;

            _box.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { Finish(commit: true); e.Handled = true; }
                else if (e.Key == Key.Escape) { Finish(commit: false); e.Handled = true; }
            };
            Deactivated += (s, e) => Finish(commit: true); // click-away commits, like Explorer

            Loaded += (s, e) =>
            {
                ShellContextMenu.ForceForeground(new WindowInteropHelper(this).Handle);
                Activate();
                _box.Focus();
                // Like Explorer: select the name without its extension (when the extension is shown at all).
                int dot = isFolder ? -1 : currentName.LastIndexOf('.');
                _box.Select(0, dot > 0 ? dot : currentName.Length);
            };
        }

        private void Finish(bool commit)
        {
            if (_done) return;
            _done = true;
            string text = _box.Text.Trim();
            Close();
            if (commit && text.Length > 0 && text != _original) _commit(text);
        }
    }
}
