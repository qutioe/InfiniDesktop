using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using InfiniDesktop.Native;

namespace InfiniDesktop.Surface
{
    /// <summary>
    /// Phase 42: the hints panel. A small card pinned to the right edge of the main monitor that says what the mouse and
    /// keys do where the pointer is (AppController.Hints decides what). It never takes the keyboard or a click away from
    /// the canvas, and its ✕ turns it off (the Settings page turns it back on).
    /// </summary>
    internal sealed class HintsWindow : Window
    {
        public const double CardWidth = 300;
        private readonly TextBlock _title = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        private readonly Grid _lines = new Grid();
        private string _shownKey;
        private IntPtr _hwnd;

        /// <summary>Where not to sit (the control surface, physical pixels), or null.</summary>
        public Func<RECT?> Avoid = () => null;

        /// <summary>The ✕: hints off.</summary>
        public event Action TurnOffRequested;

        public HintsWindow()
        {
            Title = "InfiniDesktop hints";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            SizeToContent = SizeToContent.Height;
            Width = CardWidth;
            Resources.MergedDictionaries.Add(SurfaceTheme.Resources);

            _title.Foreground = SurfaceTheme.B(SurfaceTheme.Accent);
            var close = new Button
            {
                Content = SurfaceTheme.Glyph(SurfaceTheme.GClose, 10), ToolTip = "Turn hints off (Settings ▸ Control panel turns them on again)",
                MinWidth = 26, MinHeight = 26, Padding = new Thickness(0), Margin = new Thickness(0),
            };
            close.Click += (s, e) => TurnOffRequested?.Invoke();
            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            DockPanel.SetDock(close, Dock.Right);
            header.Children.Add(close);
            header.Children.Add(_title);

            _lines.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) }); // fixed, so long inputs wrap
            _lines.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var body = new StackPanel();
            body.Children.Add(header);
            body.Children.Add(_lines);
            Content = new Border
            {
                Child = body,
                Background = SurfaceTheme.B(Color.FromArgb(0xEE, SurfaceTheme.Panel.R, SurfaceTheme.Panel.G, SurfaceTheme.Panel.B)),
                BorderBrush = SurfaceTheme.B(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 8, 8, 10),
            };

            SourceInitialized += (s, e) =>
            {
                _hwnd = new WindowInteropHelper(this).Handle;
                NativeMethods.SetExStyle(_hwnd, NativeMethods.GetExStyle(_hwnd) | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW);
                HwndSource.FromHwnd(_hwnd).AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
                {
                    const int WM_MOUSEACTIVATE = 0x0021, MA_NOACTIVATE = 3;
                    if (msg == WM_MOUSEACTIVATE) { handled = true; return new IntPtr(MA_NOACTIVATE); }
                    return IntPtr.Zero;
                });
            };
            SizeChanged += (s, e) => Place();
        }

        /// <summary>Moves it if what it avoids moved (cheap: called with every hint update).</summary>
        public void Replace() { if (IsVisible) Place(); }

        /// <summary>Is screen point (physical pixels) on this card?</summary>
        public bool Contains(POINT pt) => IsVisible && _hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(_hwnd, out RECT r) && pt.X >= r.Left && pt.X < r.Right && pt.Y >= r.Top && pt.Y < r.Bottom;

        /// <summary>Shows <paramref name="hint"/> (null: nothing to say here, the card hides).</summary>
        public void Show(Hint hint)
        {
            if (hint == null) { if (IsVisible) Hide(); _shownKey = null; return; }
            if (hint.Key != _shownKey)
            {
                _shownKey = hint.Key;
                _title.Text = hint.Title;
                _lines.Children.Clear();
                _lines.RowDefinitions.Clear();
                foreach (var (how, what) in hint.Lines)
                {
                    int row = _lines.RowDefinitions.Count;
                    _lines.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var a = new TextBlock { Text = how, FontSize = 12, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 10, 2), Foreground = SurfaceTheme.B(SurfaceTheme.Text) };
                    var b = new TextBlock { Text = what, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2), Foreground = SurfaceTheme.B(SurfaceTheme.Dim) };
                    Grid.SetRow(a, row); Grid.SetRow(b, row); Grid.SetColumn(b, 1);
                    _lines.Children.Add(a);
                    _lines.Children.Add(b);
                }
            }
            if (!IsVisible)
            {
                Opacity = 0;
                base.Show();
                BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)));
                Place();
            }
        }

        /// <summary>The monitor it goes on (Phase 44: the main one, if it has a canvas).</summary>
        public System.Func<MonitorInfo> On;

        /// <summary>At the right edge of its monitor's work area, a little below the middle.</summary>
        private void Place()
        {
            if (_hwnd == IntPtr.Zero) return;
            var m = On?.Invoke();
            if (m == null) { var all = Monitors.All(); m = all.FirstOrDefault(x => x.Primary) ?? all.FirstOrDefault(); }
            if (m == null) return;
            var wa = m.WorkArea;
            int w = (int)Math.Round(ActualWidth * m.Scale), h = (int)Math.Round(ActualHeight * m.Scale), margin = (int)(12 * m.Scale);
            if (w <= 0 || h <= 0) return;
            int x = wa.Right - w - margin, y = wa.Top + (int)((wa.Height - h) * 0.62);
            // Not over the control surface (docked or floating at the right): beside it instead.
            if (Avoid() is RECT a && x < a.Right && x + w > a.Left && y < a.Bottom && y + h > a.Top && a.Left - w - margin >= wa.Left) x = a.Left - w - margin;
            NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, x, y, 0, 0, 0x0001 /* NOSIZE */ | 0x0004 /* NOZORDER */ | 0x0010 /* NOACTIVATE */);
        }
    }
}
