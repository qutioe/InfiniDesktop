using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace InfiniDesktop.Surface
{
    /// <summary>
    /// The settings page (Phase 6 decision B3): what the tray and canvas menus offer, plus the values they don't (parallax,
    /// fisheye focus, the hotkey, plugin approvals). The tray and menus keep their quick items.
    /// Phase 18 (#58, docs/phase18-settings-map-decisions.md): grouped by category buttons, one group shown at a time, with
    /// a search box above them that shows the matching sections from every group. The menu-only settings are here too.
    /// </summary>
    internal sealed class SettingsPanel : DockPanel
    {
        /// <summary>The groups, in button order. Each section below belongs to one.</summary>
        public static readonly string[] Categories = { "Display", "Desktops", "This desktop", "Background", "Control panel", "Computers", "Plugins", "Starting" };

        private readonly ISurfaceHost _host;
        private readonly StackPanel _body = new StackPanel { Margin = new Thickness(10, 0, 10, 16) };
        private readonly TextBox _search = new TextBox { Margin = new Thickness(10, 6, 10, 2), ToolTip = "Find a setting by a word in it" };
        private readonly WrapPanel _categoryBar = new WrapPanel { Margin = new Thickness(8, 2, 8, 4) };
        private readonly List<RadioButton> _categoryButtons = new List<RadioButton>();
        private readonly List<(string category, StackPanel panel)> _sections = new List<(string, StackPanel)>();
        private StackPanel _current; // the section being built
        private string _currentCategory;
        /// <summary>The group shown; kept across rebuilds and while the surface is hidden.</summary>
        private static string s_category = Categories[0];
        private bool _syncing;

        public SettingsPanel(ISurfaceHost host)
        {
            _host = host;
            System.Windows.Documents.TextElement.SetForeground(this, SurfaceTheme.B(SurfaceTheme.Text)); // a panel has no Foreground of its own
            // The search box and the buttons are made once (a rebuild must not take the keyboard away from the search).
            var hint = new TextBlock { Text = "Search settings…", Foreground = SurfaceTheme.B(SurfaceTheme.Dim), IsHitTestVisible = false, Margin = new Thickness(16, 9, 0, 0) };
            _search.TextChanged += (s, e) => { hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; ApplyFilter(); };
            var searchHost = new Grid();
            searchHost.Children.Add(_search);
            searchHost.Children.Add(hint);
            foreach (var c in Categories)
            {
                string category = c;
                var b = new RadioButton { Content = c, GroupName = "settingscategory", Margin = new Thickness(2), IsChecked = c == s_category };
                b.Checked += (s, e) => { s_category = category; if (_search.Text.Length > 0) _search.Text = ""; ApplyFilter(); };
                _categoryButtons.Add(b);
                _categoryBar.Children.Add(b);
            }
            var top = new StackPanel();
            top.Children.Add(searchHost);
            top.Children.Add(_categoryBar);
            SetDock(top, Dock.Top);
            Children.Add(top);
            Children.Add(new ScrollViewer
            {
                Content = _body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, PanningMode = PanningMode.VerticalOnly,
            });
        }

        /// <summary>Shows one group (the "Settings…" entry opens the first one unless another was chosen).</summary>
        public void ShowCategory(string category)
        {
            int i = Array.IndexOf(Categories, category);
            if (i >= 0) _categoryButtons[i].IsChecked = true;
        }

        public void Refresh()
        {
            _syncing = true;
            try { Build(); ApplyFilter(); }
            finally { _syncing = false; }
        }

        // ───────────────────────── Sections and the filter ─────────────────────────

        /// <summary>Starts a section (a heading and what follows it) in a group.</summary>
        private void Section(string category, string heading)
        {
            _currentCategory = category;
            _current = new StackPanel();
            _current.Children.Add(SurfaceTheme.Heading(heading));
            _sections.Add((category, _current));
            _body.Children.Add(_current);
        }

        private void Add(UIElement element) => _current.Children.Add(element);

        /// <summary>One group's sections; or, while searching, every section with the words in it (its heading or any text).</summary>
        private void ApplyFilter()
        {
            string[] words = _search.Text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            _categoryBar.Opacity = words.Length > 0 ? 0.5 : 1; // the groups don't apply while searching
            int shown = 0;
            foreach (var (category, panel) in _sections)
            {
                bool show = words.Length == 0 ? category == s_category
                    : words.All(w => TextOf(panel).IndexOf(w, StringComparison.CurrentCultureIgnoreCase) >= 0);
                panel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                if (show) shown++;
            }
            if (_none == null) _none = new TextBlock { Margin = new Thickness(4, 10, 4, 4), Foreground = SurfaceTheme.B(SurfaceTheme.Dim), TextWrapping = TextWrapping.Wrap };
            if (!_body.Children.Contains(_none)) _body.Children.Add(_none);
            _none.Text = words.Length > 0 && shown == 0 ? "No setting has those words." : "";
            _none.Visibility = _none.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private TextBlock _none;

        /// <summary>All the words in a section: headings, labels, check boxes, buttons, tooltips.</summary>
        private static string TextOf(DependencyObject root)
        {
            var parts = new List<string>();
            void Walk(object o)
            {
                switch (o)
                {
                    case TextBlock t: parts.Add(t.Text); break;
                    case string s: parts.Add(s); break;
                }
                if (o is FrameworkElement fe && fe.ToolTip is string tip) parts.Add(tip);
                if (o is DependencyObject d) foreach (var child in LogicalTreeHelper.GetChildren(d)) Walk(child);
            }
            Walk(root);
            return string.Join(" ", parts);
        }

        // ───────────────────────── The settings ─────────────────────────

        private void Build()
        {
            var s = _host.Settings;
            var state = _host.State;
            _body.Children.Clear();
            _sections.Clear();

            // ── Display ──
            Section("Display", "HOW DESKTOPS ARE SHOWN");
            var modes = new WrapPanel();
            foreach (var (mode, name) in new[] { (DisplayMode.Normal, "Normal"), (DisplayMode.EdgeDots, "Edge dots for off-screen icons"), (DisplayMode.Fisheye, "Fisheye (whole canvas)") })
            {
                var m = mode;
                modes.Children.Add(Choice("displaymode", name, state.Mode == m, () => _host.SetDisplayMode(m)));
            }
            Add(modes);
            Add(Check("Edge dots stay level with their icons", s.EdgeDotsNearest, v => _host.SetEdgeDotsNearest(v)));
            Add(Slider("Fisheye: share of the screen at true size", 0.3, 0.95, s.FisheyeFocus, v => { s.FisheyeFocus = v; _host.SettingsEdited(); }));
            Add(Slider("Fisheye: labels in the border disappear when an icon shrinks below (100% = no labels there)", 0, 1, s.FisheyeLabelMinScale, v => { s.FisheyeLabelMinScale = v; _host.SettingsEdited(); }, "0%", 0.05));
            Add(Slider("Glow behind icon labels (0 = a thin shadow)", 0, 1, s.LabelGlow, v => { s.LabelGlow = v; _host.SettingsEdited(); }));
            Add(Slider("Background parallax (0 = fixed, 1 = moves with the desktop)", 0, 1, s.ParallaxFactor, v => { s.ParallaxFactor = v; _host.SettingsEdited(); }));

            Section("Display", "NEXT DESKTOP IN THE BACKGROUND");
            Add(Check("Show the next desktop in the background", s.BackgroundPreview, v => _host.SetPreview(v), state.HasNavigation));
            Add(Slider("Next desktop: visibility", 0.05, 1, s.PreviewOpacity, v => { s.PreviewOpacity = v; _host.SettingsEdited(); }));
            Add(Slider("Next desktop: blur (0 = sharp)", 0, 1, s.PreviewBlur, v => { s.PreviewBlur = v; _host.SettingsEdited(); }, "0.0", 0.2));
            Add(Slider("Next desktop: size (smaller = further back)", 0.5, 1, s.PreviewScale, v => { s.PreviewScale = v; _host.SettingsEdited(); }));

            if (_host.WindowModesAvailable)
            {
                // #5 (Phase 14): on the desktop, or in a window of its own.
                Section("Display", state.MonitorLabel != null ? $"WHERE THE CANVAS LIVES ON {state.MonitorLabel.ToUpperInvariant()}" : "WHERE THE CANVAS LIVES");
                var places = new WrapPanel();
                foreach (var mode in Shell.CanvasWindowModes.All)
                {
                    var m = mode;
                    places.Children.Add(Choice("windowmode", Shell.CanvasWindowModes.Name(m), m == _host.WindowMode, () => _host.SetWindowMode(m)));
                }
                Add(places);
                if (_host.WindowMode != Shell.CanvasWindowMode.Desktop)
                    Add(Note("Maximize the window (or press F11) to drop its frame; Esc or F11 brings it back. Rest the pointer at the top edge for Restore, Minimize and Close."));
            }

            // Phase 37: the taskbar on an edge of the canvas.
            Section("Display", "TASKBAR");
            var taskbars = _host.TaskbarEdges; // Phase 44: each monitor's own
            for (int i = 0; i < taskbars.Count; i++)
            {
                int index = i;
                if (taskbars.Count > 1) Add(Note($"InfiniDesktop's taskbar on {taskbars[i].label}:"));
                var edges = new WrapPanel();
                foreach (var (side, name) in new[] { (Rendering.TaskbarSide.Bottom, "Bottom"), (Rendering.TaskbarSide.Left, "Left"), (Rendering.TaskbarSide.Right, "Right"), (Rendering.TaskbarSide.Off, "Off") })
                {
                    var sd = side;
                    edges.Children.Add(Choice("taskbarside" + i, name, taskbars[i].side == sd, () => _host.SetTaskbarEdge(index, sd)));
                }
                Add(edges);
            }
            Add(Check("Hide it until the pointer rests at that edge", s.TaskbarAutoHide, v => { s.TaskbarAutoHide = v; _host.SettingsEdited(); }));
            Add(Note("Plugins pinned to it (on every desktop, or on one) are there all the time; others while they have a window on the desktop. " +
                     "Right-click a button, a window or a launcher icon to pin. Shift+click opens a new window."));

            // Phase 44: buttons on Windows' own taskbar.
            Section("Display", "WINDOWS' TASKBAR");
            Add(Note("Give the canvas's windows buttons of their own on Windows' taskbar:"));
            var buttons = new WrapPanel();
            foreach (var (mode, name) in new[] { (TaskbarButtonMode.Shown, "Desktops on screen"), (TaskbarButtonMode.All, "All desktops"), (TaskbarButtonMode.Off, "Off") })
            {
                var md = mode;
                buttons.Children.Add(Choice("taskbarbuttons", name, s.TaskbarButtonMode == md, () => { s.TaskbarButtonMode = md; _host.SettingsEdited(); }));
            }
            Add(buttons);
            Add(Check("Going to a window minimizes the programs covering it (its button again brings them back)", s.TaskbarButtonsUncover, v => { s.TaskbarButtonsUncover = v; _host.SettingsEdited(); }));

            // Phase 24: a monitor can be left alone (a virtual display holding windows you watch as live pictures).
            var monitors = _host.CanvasMonitors;
            if (monitors.Count > 1)
            {
                Section("Display", "MONITORS");
                foreach (var (name, label, canvas, canChange) in monitors)
                {
                    string n = name;
                    Add(Check($"{label}: InfiniDesktop shows a canvas here", canvas, v => _host.SetMonitorIgnored(n, !v), canChange));
                }
                Add(Note("Turned off, that monitor shows Windows' own desktop. Windows' icons can only be shown or hidden on all monitors at once, " +
                         "so they show again while the main monitor's canvas is off. Windows on a monitor without a canvas can still be shown " +
                         "on the canvas as live pictures. At least one monitor keeps its canvas."));
            }

            // ── Desktops ──
            Section("Desktops", "MOVING BETWEEN DESKTOPS");
            Add(Check("The wheel over empty canvas switches between top-level desktops (instead of sibling folders)", s.WheelCyclesStack, v => { s.WheelCyclesStack = v; _host.SettingsEdited(); }, state.HasNavigation));
            Add(Check("Go back to Home after a while without any input", s.IdleHome, v => { s.IdleHome = v; _host.SettingsEdited(); }, state.HasNavigation));
            Add(Slider("Minutes without input before going Home", 1, 60, s.IdleHomeMinutes, v => { s.IdleHomeMinutes = v; _host.SettingsEdited(); }, "0", 1));
            Add(Note("The order of the top-level stack, pinned folders and virtual desktops are on the Desktops tab."));

            Section("Desktops", "ICONS");
            var icons = _host.ExplorerIconsVisible;
            Add(Check("Hide Explorer's own desktop icons", icons == false, v => _host.SetExplorerIconsVisible(!v), icons != null));
            Add(Check("Show the icons all users of this computer share (the Public Desktop), as Windows does", s.ShowPublicDesktop, v => { s.ShowPublicDesktop = v; _host.SettingsEdited(); }));
            Add(Check("Delete counts down first (a few seconds to cancel)", s.DeleteCountdown, v => { s.DeleteCountdown = v; _host.SettingsEdited(); }));

            // ── This desktop ──
            if (state.HasNavigation)
            {
                Section("This desktop", "ICONS AND ZONES ON THIS DESKTOP");
                Add(Check("Snap icons to grid (lines them up now, and as they're moved)", state.SnapToGrid, v => _host.SetSnapToGrid(v)));
                Add(Check("Edit zones (drag empty space to add one; drag a zone or its edges)", state.EditZones, v => _host.SetEditZones(v)));

                // Phase 11: this desktop's pan mode, as touch-sized toggle buttons.
                Section("This desktop", "PANNING ON THIS DESKTOP");
                var pan = new Canvas.PanPolicy { Axis = state.PanAxis, PageFraction = state.PageFraction };
                var panModes = new WrapPanel();
                for (int i = 0; i < Canvas.PanPolicy.ModeNames.Length; i++)
                {
                    int m = i;
                    panModes.Children.Add(Choice("panmode", Canvas.PanPolicy.ModeNames[i], m == pan.ModeIndex, () => _host.SetPanModeIndex(m)));
                }
                Add(panModes);
                if (pan.Paged)
                {
                    Add(new TextBlock { Text = "Page size:", Margin = new Thickness(4, 6, 4, 2) });
                    var sizes = new WrapPanel();
                    foreach (var (fraction, name) in Canvas.PanPolicy.PagePresets)
                    {
                        double f = fraction;
                        sizes.Children.Add(Choice("pagesize", name, Math.Abs(f - state.PageFraction) < 0.001, () => { _host.SetPanMode(state.PanAxis, f); }));
                    }
                    Add(sizes);
                }
            }

            // ── Background ──
            Section("Background", "BACKGROUND");
            var bgRow = new WrapPanel();
            bgRow.Children.Add(SurfaceTheme.Button("This desktop…", "This desktop's own colour or picture", (o, e) => _host.EditBackground(global: false)));
            bgRow.Children.Add(SurfaceTheme.Button("All desktops (default)…", "The background of desktops without one of their own, and the grid", (o, e) => _host.EditBackground(global: true)));
            if (state.MonitorLabel != null && !state.MainMonitor)
                bgRow.Children.Add(SurfaceTheme.Button($"This monitor ({state.MonitorLabel})…", "A background just for this monitor, whatever desktop it shows", (o, e) => _host.EditMonitorBackground()));
            Add(bgRow);
            Add(Note("Colour, picture, how it fits, and the grid (its opacity too) are in the background editor."));

            // ── Control surface ──
            Section("Control panel", "SHOWING THIS PANEL");
            Add(new TextBlock { Text = "Show or hide this panel from anywhere with:", Margin = new Thickness(4, 2, 4, 4), TextWrapping = TextWrapping.Wrap });
            var row = new DockPanel();
            var box = new TextBox { Text = s.SurfaceHotkey ?? "", ToolTip = "For example Win+Alt+Space or Ctrl+Shift+F12. Empty for none. (Keyboard shortcut, hotkey.)" };
            var status = new TextBlock { Margin = new Thickness(4, 4, 4, 0), TextWrapping = TextWrapping.Wrap, Foreground = SurfaceTheme.B(SurfaceTheme.Dim) };
            var apply = SurfaceTheme.Button("Apply", "Use this key combination", (o, e) =>
            {
                status.Text = _host.SetSurfaceHotkey(box.Text, out string error) ? "Saved." : error;
            });
            DockPanel.SetDock(apply, Dock.Right);
            row.Children.Add(apply);
            row.Children.Add(box);
            Add(row);
            Add(status);
            Add(Note("It also opens from the tray icon, and from Settings… at the bottom of the desktop's right-click menu."));

            // Phase 42
            Section("Control panel", "LOOK OF THIS PANEL");
            Add(Slider("How round its buttons are (0 = square corners)", 0, AppSettings.MaxSurfaceCornerRadius, s.SurfaceCornerRadius,
                       v => { s.SurfaceCornerRadius = v; SurfaceTheme.SetCornerRadius(v); _host.SettingsEdited(); }, "0", 1));
            Section("Control panel", "HINTS AND NOTICES");
            Add(Check("Hints: a small panel at the side of the screen saying what the mouse and keys do where the pointer is", s.ShowHints, v => { s.ShowHints = v; _host.SettingsEdited(); }));
            Add(Check("When a window is closed, say how to open it again", s.NoticeWhenWindowClosed, v => { s.NoticeWhenWindowClosed = v; _host.SettingsEdited(); }));
            var welcome = SurfaceTheme.Button("Show the welcome card", "The card from the first start", (o, e) => _host.ShowWelcome());
            welcome.HorizontalAlignment = HorizontalAlignment.Left;
            Add(welcome);

            // ── Computers (Phase 12): plugins running on other computers, through InfiniDesktop Agent there ──
            Section("Computers", "PLUGINS FROM OTHER COMPUTERS");
            Add(Check("Accept plugins from other computers (through InfiniDesktop Agent on them)", _host.AcceptingRemotePlugins, v => _host.SetAcceptRemotePlugins(v), state.HasNavigation));
            if (_host.AcceptingRemotePlugins)
                Add(Note(_host.RemoteListening ? $"Listening on port {s.RemotePort}. The first time, Windows Firewall asks whether to allow it on your networks."
                                               : $"Not listening: {_host.RemoteError ?? "unknown problem"}"));
            Add(Note("⚠ The connection isn't encrypted, and computers are recognized only by their address. Use this on a network you trust (your home network, a VPN), never on a public one, and don't open the port to the internet."));
            Add(Check("Accept files the allowed computers send (saved in Downloads)", s.AcceptFilesFromComputers, v => { s.AcceptFilesFromComputers = v; _host.SettingsEdited(); }));
            var portRow = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var portBox = new TextBox { Text = s.RemotePort.ToString(), Width = 90, ToolTip = "The agents on your other computers must use the same port." };
            var portStatus = new TextBlock { Margin = new Thickness(4, 2, 4, 0), TextWrapping = TextWrapping.Wrap, Foreground = SurfaceTheme.B(SurfaceTheme.Dim) };
            var portApply = SurfaceTheme.Button("Apply", "Use this port", (o, e) =>
            {
                if (!int.TryParse(portBox.Text.Trim(), out int port)) { portStatus.Text = "That isn't a number."; return; }
                portStatus.Text = _host.SetRemotePort(port, out string error) ? "Saved." : error;
            });
            DockPanel.SetDock(portApply, Dock.Right);
            portRow.Children.Add(portApply);
            portRow.Children.Add(new TextBlock { Text = "Port:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 6, 0) });
            portRow.Children.Add(portBox);
            Add(portRow);
            Add(portStatus);
            var computers = _host.AllowedComputers;
            Add(Note(computers.Count == 0 ? "No computers allowed yet. When one's agent first connects, you're asked." : "Allowed computers:"));
            foreach (var (address, name, online) in computers)
            {
                string a = address;
                var line = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                var remove = SurfaceTheme.Button("Remove", "It's asked about again the next time its agent connects", (o, e) => { _host.RemoveAllowedComputer(a); Refresh(); });
                DockPanel.SetDock(remove, Dock.Right);
                line.Children.Add(remove);
                line.Children.Add(new TextBlock { Text = $"{(online ? "●" : "○")}  {name}  ({address}){(online ? " — connected" : "")}", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0), TextWrapping = TextWrapping.Wrap });
                Add(line);
            }

            // ── #49 (Phase 26): other computers' views of a synced desktop ──
            Section("Computers", "SYNCED DESKTOPS");
            Add(Check("Show where other computers are looking on the maps", _host.ShowOtherComputersViews, v => _host.SetShowOtherComputersViews(v)));
            Add(Note("For a desktop folder kept in sync between computers (e.g. by Resilio Sync): each computer's view is a green box with its name, a few seconds behind. (How it and the other boxes on the maps look is set in settings.json, under \"MapLook\".)"));

            // ── Plugins ──
            Section("Plugins", "WINDOWS"); // Phase 43
            Add(Check("Outline the active window when it has no title bar (bar on hover, or frameless)", s.OutlineActiveWindow, v => { s.OutlineActiveWindow = v; _host.SettingsEdited(); }));
            Add(Note("A window with a title bar shows it's the active one by its blue bar."));
            Section("Plugins", "PLUGINS YOU ALLOWED TO RUN");
            var approved = _host.ApprovedPlugins;
            if (approved.Count == 0) Add(Note("None yet. A plugin asks the first time it runs."));
            foreach (var (id, name) in approved)
            {
                string pid = id;
                var line = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                var revoke = SurfaceTheme.Button("Revoke", "It will ask again the next time it starts", (o, e) => { _host.RevokePlugin(pid); Refresh(); });
                DockPanel.SetDock(revoke, Dock.Right);
                line.Children.Add(revoke);
                line.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0) });
                Add(line);
            }
            StartingSection(s);
        }

        // (Phase 40, #76: starting and stopping; called at the end of the list.)
        private void StartingSection(AppSettings s)
        {
            Section("Starting", "STARTING AND STOPPING");
            Add(Check("Start InfiniDesktop when I sign in to Windows", s.StartAtLogin, v => { s.StartAtLogin = v; _host.SettingsEdited(); }));
            Add(Check("Start it again by itself if it stops unexpectedly or freezes", s.RestartAfterCrash, v => { s.RestartAfterCrash = v; _host.SettingsEdited(); }));
            Add(Note($"A small watcher (this program, waiting in the background) starts it again after a crash, or after the canvas hasn't answered for {(s.FrozenSeconds > 0 ? s.FrozenSeconds + " seconds" : "a while (freezes aren't checked: FrozenSeconds is 0)")}, " +
                     "and puts Explorer's icons back if it can't. After 3 restarts within 2 minutes it stops trying. Exit from the tray menu is never undone."));

            Section("Starting", "REMOVING INFINIDESKTOP");
            Add(Note("If you stop using InfiniDesktop on this computer: takes away what it set up in Windows, its settings and, if you like, the arrangements saved in your folders. You see what there is and choose first."));
            var remove = SurfaceTheme.Button("Remove InfiniDesktop's traces…", "Uninstall: shows what there is; nothing is removed until you confirm", (o, e) => _host.RemoveTraces());
            remove.HorizontalAlignment = HorizontalAlignment.Left;
            Add(remove);
        }

        private static TextBlock Note(string text) =>
            new TextBlock { Text = text, Margin = new Thickness(4, 2, 4, 4), TextWrapping = TextWrapping.Wrap, Foreground = SurfaceTheme.B(SurfaceTheme.Dim) };

        /// <summary>One of a group of toggle buttons (only one is down).</summary>
        private FrameworkElement Choice(string group, string text, bool isChecked, Action chosen)
        {
            var r = new RadioButton { Content = text, GroupName = group, IsChecked = isChecked, Margin = new Thickness(2) };
            r.Checked += (s, e) => { if (!_syncing) chosen(); };
            return r;
        }

        private FrameworkElement Check(string text, bool value, Action<bool> changed, bool enabled = true)
        {
            var c = new CheckBox { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 11.5 }, IsChecked = value, IsEnabled = enabled, Margin = new Thickness(2, 2, 2, 2) };
            c.Click += (s, e) => { if (!_syncing) changed(c.IsChecked == true); };
            return c;
        }

        private FrameworkElement Slider(string text, double min, double max, double value, Action<double> changed, string format = "0.00", double step = 0)
        {
            var panel = new StackPanel { Margin = new Thickness(4, 8, 4, 4) };
            var label = new TextBlock { Text = $"{text}: {value.ToString(format)}", TextWrapping = TextWrapping.Wrap, Foreground = SurfaceTheme.B(SurfaceTheme.Text) };
            var slider = new Slider { Minimum = min, Maximum = max, Value = value, SmallChange = step > 0 ? step : 0.05, LargeChange = step > 0 ? step * 5 : 0.1, IsSnapToTickEnabled = step > 0, TickFrequency = step > 0 ? step : 1 };
            slider.ValueChanged += (s, e) =>
            {
                label.Text = $"{text}: {slider.Value.ToString(format)}";
                if (!_syncing) changed(step > 0 ? Math.Round(slider.Value / step) * step : Math.Round(slider.Value, 2));
            };
            panel.Children.Add(label);
            panel.Children.Add(slider);
            return panel;
        }
    }
}
