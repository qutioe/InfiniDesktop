using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InfiniDesktop.Native;

namespace InfiniDesktop.Surface
{
    /// <summary>Shell icons for toolbar buttons (32 px, cached per path; UI thread).</summary>
    internal static class ShellIcons
    {
        private static readonly Dictionary<string, ImageSource> Cache = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);

        public static ImageSource For(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            if (Cache.TryGetValue(path, out var cached)) return cached;
            ImageSource result = null;
            var info = new SHFILEINFO();
            try
            {
                const uint SHGFI_LARGEICON = 0;
                IntPtr ok = ShellNative.SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), ShellNative.SHGFI_ICON | SHGFI_LARGEICON);
                if (ok != IntPtr.Zero && info.hIcon != IntPtr.Zero)
                {
                    var bmp = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    bmp.Freeze();
                    result = bmp;
                }
            }
            catch (Exception ex) { Log.Info($"Icon for {path} unavailable: {ex.Message}"); }
            finally { if (info.hIcon != IntPtr.Zero) ShellNative.DestroyIcon(info.hIcon); }
            if (Cache.Count > 256) Cache.Clear();
            Cache[path] = result;
            return result;
        }
    }

    /// <summary>A small dark "name it" prompt (renaming a bookmark), owned by the control surface.</summary>
    internal sealed class PromptWindow : Window
    {
        private readonly TextBox _box;
        public string Answer { get; private set; }

        public PromptWindow(Window owner, string title, string text)
        {
            Owner = owner;
            Title = title;
            WindowStyle = WindowStyle.ToolWindow;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
            Topmost = owner == null; // from the canvas: above everything, or it could open behind other windows
            ShowInTaskbar = false;
            Background = SurfaceTheme.B(SurfaceTheme.Panel);
            Resources.MergedDictionaries.Add(SurfaceTheme.Resources);

            _box = new TextBox { Text = text ?? "", Width = 280, Margin = new Thickness(12, 12, 12, 6) };
            var ok = SurfaceTheme.Button("OK", null, (s, e) => Finish(true));
            ok.IsDefault = true;
            var cancel = SurfaceTheme.Button("Cancel", null, (s, e) => Finish(false));
            cancel.IsCancel = true;
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(8, 0, 8, 8) };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            var root = new StackPanel();
            root.Children.Add(_box);
            root.Children.Add(buttons);
            Content = root;
            Loaded += (s, e) => { _box.Focus(); _box.SelectAll(); };
        }

        private void Finish(bool ok)
        {
            Answer = ok ? _box.Text : null;
            DialogResult = ok;
        }

        public static string Ask(Window owner, string title, string text)
        {
            var w = new PromptWindow(owner, title, text);
            return w.ShowDialog() == true ? w.Answer : null;
        }
    }

    /// <summary>Menu helpers: dark-friendly default menus with touch-sized items.</summary>
    internal static class Menus
    {
        public static MenuItem Item(string header, Action click, bool isChecked = false, bool enabled = true)
        {
            var m = new MenuItem { Header = header.Replace("_", "__") /* a single one marks a key, and isn't shown */, IsChecked = isChecked, IsEnabled = enabled, MinHeight = 36, Padding = new Thickness(6, 8, 6, 8), FontSize = 14 };
            if (click != null) m.Click += (s, e) => click();
            return m;
        }

        /// <summary>Opens <paramref name="menu"/> under <paramref name="anchor"/> (a tap opens it; no right-click needed).</summary>
        public static void OpenBelow(ContextMenu menu, FrameworkElement anchor)
        {
            menu.PlacementTarget = anchor;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }

        /// <summary>
        /// Long-press (touch) or right-click opens <paramref name="build"/>'s menu (E1: long-press works as right-click).
        /// WPF's own press-and-hold turns a held finger into a right-click, so the right-click path covers both.
        /// </summary>
        public static void AttachContextMenu(FrameworkElement element, Func<ContextMenu> build)
        {
            element.ContextMenuOpening += (s, e) =>
            {
                var menu = build();
                if (menu == null || menu.Items.Count == 0) { e.Handled = true; return; }
                menu.PlacementTarget = element;
                menu.IsOpen = true;
                e.Handled = true;
            };
            element.ContextMenu = new ContextMenu(); // ContextMenuOpening only fires when one is set
            Stylus.SetIsPressAndHoldEnabled(element, true);
            SurfaceTouch.SetMenu(element, build); // #64: a held finger on the control surface (which takes touch itself)
        }
    }
}
