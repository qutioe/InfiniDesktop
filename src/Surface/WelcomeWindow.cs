using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using InfiniDesktop.Native;

namespace InfiniDesktop.Surface
{
    /// <summary>What the welcome card shows at the moment.</summary>
    internal struct WelcomeState
    {
        /// <summary>The main canvas is on the desktop (rather than in a window).</summary>
        public bool OnDesktop;
        /// <summary>There's a main canvas to put there.</summary>
        public bool CanSwitch;
        /// <summary>Explorer's own icons: showing, hidden, or (null) not found.</summary>
        public bool? ExplorerIcons;
        public bool OtherMonitorsOff;
        /// <summary>The shortcut that opens the control panel, or null.</summary>
        public string Hotkey;
    }

    /// <summary>
    /// 0.5: the welcome card, from the first start until it's closed (also over a restart). It says what this is and has
    /// the few steps to make it the real desktop, each one undone from the same place. Settings ▸ Control panel shows it again.
    /// </summary>
    internal sealed class WelcomeWindow : Window
    {
        public Func<WelcomeState> State;
        public Action<bool> UseAsDesktop, HideExplorerIcons;
        public Action OpenControlPanel;
        public Func<MonitorInfo> On;

        /// <summary>The user closed it (its button, ✕, Alt+F4), rather than InfiniDesktop closing with it still up: WPF
        /// closes every window on the way out, and then the card is to be there again next time.</summary>
        public bool ClosedByUser { get; private set; }

        private readonly StackPanel _body = new StackPanel { Margin = new Thickness(18, 14, 18, 14) };
        private readonly DispatcherTimer _follow;
        private WelcomeState? _shown;

        public WelcomeWindow()
        {
            Title = "Welcome to InfiniDesktop";
            WindowStyle = WindowStyle.ToolWindow;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.Height;
            Width = 400;
            ShowInTaskbar = true; // not kept on top: this is how to find it again behind other windows
            Background = SurfaceTheme.B(SurfaceTheme.Panel);
            Resources.MergedDictionaries.Add(SurfaceTheme.Resources);
            Content = _body;
            // The same things can be changed in the settings or the menus: the card follows.
            _follow = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            _follow.Tick += (s, e) => Update();
            SourceInitialized += (s, e) =>
            {
                Update();
                _follow.Start();
                HwndSource.FromHwnd(new WindowInteropHelper(this).Handle).AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
                {
                    const int WM_SYSCOMMAND = 0x0112, SC_CLOSE = 0xF060;
                    if (msg == WM_SYSCOMMAND && (w.ToInt64() & 0xFFF0) == SC_CLOSE) ClosedByUser = true;
                    return IntPtr.Zero;
                });
            };
            ContentRendered += (s, e) => Place();
            Closed += (s, e) => _follow.Stop();
        }

        private void Update()
        {
            var now = State();
            if (_shown is WelcomeState was && was.Equals(now)) return;
            _shown = now;
            _body.Children.Clear();
            Say(now.OnDesktop ? "InfiniDesktop is your desktop now." : "This is your Desktop folder, in a window to try out.", 15, bold: true);
            Say(now.OnDesktop ? "It's behind your windows, where Windows' own desktop was."
                              : "The canvas is much larger than your screen. Your files stay where they are, and your real desktop hasn't changed.");
            Say("• Drag an empty spot to move around.\n• Roll the wheel forward over a folder to go into it, and back to come out.\n" +
                "• Right-click an empty spot for everything you can add.\n• The hints at the right say what works where you point.", top: 8);

            Say(now.OnDesktop ? "YOUR DESKTOP" : "WHEN YOU LIKE IT", 11, dim: true, top: 14);
            var row = new WrapPanel { Margin = new Thickness(-2, 2, 0, 0) };
            row.Children.Add(Step(now.OnDesktop ? "Back to a window" : "Use as my desktop", now.CanSwitch, () => UseAsDesktop(!now.OnDesktop)));
            bool hidden = now.ExplorerIcons == false;
            row.Children.Add(Step(hidden ? "Show Explorer's icons" : "Hide Explorer's icons", now.OnDesktop && now.ExplorerIcons != null, () => HideExplorerIcons(!hidden)));
            _body.Children.Add(row);
            Say(!now.OnDesktop ? "Then hide Explorer's own icons too, so you don't see everything twice."
                : hidden ? "Explorer's own icons are hidden. They come back whenever InfiniDesktop closes."
                : "Explorer's own icons still show, so you see everything twice. Hidden, they come back whenever InfiniDesktop closes.", dim: true);
            if (now.OtherMonitorsOff) Say("Your other monitors are left alone. Settings ▸ Display ▸ Monitors gives them a canvas too.", dim: true, top: 6);

            var bottom = new DockPanel { Margin = new Thickness(-2, 14, 0, 0) };
            var close = SurfaceTheme.Button("Close", "Settings ▸ Control panel shows this again", (s, e) => { ClosedByUser = true; Close(); });
            DockPanel.SetDock(close, Dock.Right);
            bottom.Children.Add(close);
            var panel = SurfaceTheme.Button("Open the control panel", now.Hotkey == null ? null : now.Hotkey + " opens it any time", (s, e) => OpenControlPanel());
            panel.HorizontalAlignment = HorizontalAlignment.Left;
            bottom.Children.Add(panel);
            _body.Children.Add(bottom);
        }

        private Button Step(string text, bool enabled, Action action)
        {
            var b = SurfaceTheme.Button(text, null, (s, e) => { action(); Update(); });
            b.IsEnabled = enabled;
            return b;
        }

        private void Say(string text, double size = 12.5, bool bold = false, bool dim = false, double top = 4) => _body.Children.Add(new TextBlock
        {
            Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, LineHeight = size * 1.45, Margin = new Thickness(0, top, 0, 0),
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Foreground = SurfaceTheme.B(dim ? SurfaceTheme.Dim : SurfaceTheme.Text),
        });

        /// <summary>The lower left of the main monitor: the canvas window's middle and the hints stay in view.</summary>
        private void Place()
        {
            var m = On?.Invoke();
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (m == null || !NativeMethods.GetWindowRect(hwnd, out RECT r)) return;
            int margin = (int)(24 * m.Scale);
            NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, m.WorkArea.Left + margin, m.WorkArea.Bottom - r.Height - margin, 0, 0, 0x0001 /* NOSIZE */ | 0x0004 /* NOZORDER */ | 0x0010 /* NOACTIVATE */);
        }
    }
}
