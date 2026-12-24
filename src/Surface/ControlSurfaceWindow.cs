using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;
using InfiniDesktop.Native;

namespace InfiniDesktop.Surface
{
    /// <summary>
    /// The control surface (design doc §8; decisions in docs/phase6-control-surface-decisions.md): a separate window,
    /// usually on a second (touch) monitor, holding
    ///   • the top row (Phase 42): Home, Back/Forward, Up, the display menu, the breadcrumb (B2, whose › separators drop
    ///     down that level's folders), then ☰ and ✕ at the right as in a window's title bar;
    ///   • the per-desktop toolbar (C1/C2): bookmarks and buttons for files, programs and plugins, saved with the desktop;
    ///   • the pages: the map (D1–D3), the stack/folder overview (D4), windows and settings (B3).
    /// ☰ opens a sheet over the top of the page with the display mode, preview, Edit zones and placement (B1), and the
    /// page tabs; choosing a page or pressing anywhere on the page closes it.
    /// It floats, docks to a monitor edge as an app bar, or fills a monitor (A2), remembered per monitor arrangement.
    /// </summary>
    internal sealed class ControlSurfaceWindow : Window
    {
        private readonly ISurfaceHost _host;
        private IntPtr _hwnd;
        private AppBar _appBar;
        private SurfaceMode _mode = SurfaceMode.Floating;
        private bool _closingForShutdown;
        private DispatcherTimer _replace;
        private static readonly uint TaskbarCreated = NativeMethods.RegisterWindowMessage("TaskbarCreated");

        private readonly DockPanel _topRow = new DockPanel { LastChildFill = true, Background = Brushes.Transparent }; // Phase 42
        private readonly Border _sheet; // Phase 42: the ☰ sheet
        private DockPanel _secondRow; // Phase 43: bookmarks, then the page tabs at the right
        private ToggleButton _menuButton;
        private Button _displayButton;
        private readonly StackPanel _crumbs = new StackPanel { Orientation = Orientation.Horizontal };
        private readonly ScrollViewer _crumbScroll;
        private readonly WrapPanel _deskRow = new WrapPanel();
        private readonly Border _deskBand;
        private readonly ContentControl _page = new ContentControl();
        private readonly MinimapView _map;
        /// <summary>#2 (Phase 21): the desktops list beside the map, and the Map tab's page holding both.</summary>
        private readonly OverviewPanel _mapList;
        private readonly Grid _mapPage;
        private Button _fitButton;
        private readonly OverviewPanel _overview;
        private readonly SettingsPanel _settingsPage;
        private readonly StackPanel _mapTools = new StackPanel { Orientation = Orientation.Horizontal };
        private RadioButton _tabMap, _tabOverview, _tabSettings, _tabWindows;
        private readonly WindowsPanel _windows; // Phase 36 (#85)

        private Button _home, _back, _forward, _up;
        private RadioButton _modeNormal, _modeDots, _modeFisheye;
        private ToggleButton _preview, _editZones, _fitToggle, _drawToggle;
        private string _shownFolder;
        private bool _syncing; // updating controls from state: don't treat it as user input

        public event Action HideRequested;
        /// <summary>Backlog #20: Exit InfiniDesktop was chosen and confirmed.</summary>
        public event Action ExitRequested;

        public ControlSurfaceWindow(ISurfaceHost host)
        {
            _host = host;
            Title = "InfiniDesktop";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.CanResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Background = SurfaceTheme.B(SurfaceTheme.Window);
            Foreground = SurfaceTheme.B(SurfaceTheme.Text);
            Resources.MergedDictionaries.Add(SurfaceTheme.Resources);
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(6),
                GlassFrameThickness = new Thickness(0),
                UseAeroCaptionButtons = false,
                CornerRadius = new CornerRadius(0),
            });
            Width = 420; Height = 720; // replaced by the placement

            SurfaceTheme.SetCornerRadius(host.Settings.SurfaceCornerRadius); // Phase 42
            _crumbScroll = new ScrollViewer
            {
                Content = _crumbs,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                PanningMode = PanningMode.HorizontalOnly, // finger-scrollable when the path is long
                Margin = new Thickness(2, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            BuildTopRow();
            _deskBand = new Border { Background = SurfaceTheme.B(SurfaceTheme.PerDesktop), Child = _deskRow, Padding = new Thickness(4, 2, 4, 2) };
            _deskBand.AllowDrop = true;
            _deskBand.DragOver += OnDeskDragOver;
            _deskBand.Drop += OnDeskDrop;

            _map = new MinimapView(host) { Margin = new Thickness(6) };
            _map.DrawModeEnded += () => { if (_drawToggle != null) _drawToggle.IsChecked = false; };
            _map.ZoomChanged += () => { if (_fitButton != null) _fitButton.Visibility = _map.Zoomed ? Visibility.Visible : Visibility.Collapsed; };
            _mapList = new OverviewPanel(host, compact: true);
            BuildMapTools();
            _mapPage = BuildMapPage();
            _overview = new OverviewPanel(host);
            _settingsPage = new SettingsPanel(host);
            _windows = new WindowsPanel(host);
            _sheet = BuildSheet();
            // Phase 43: the page tabs always showing, at the right of the bookmark row (bookmarks wrap before reaching them).
            var tabs = BuildTabs();
            DockPanel.SetDock(tabs, Dock.Right);
            var secondRow = _secondRow = new DockPanel { LastChildFill = true, Background = Brushes.Transparent };
            secondRow.Children.Add(tabs);
            secondRow.Children.Add(_deskBand);
            secondRow.SizeChanged += (s, e) => FitTabs();

            var pageArea = new Grid();
            pageArea.Children.Add(_page);
            pageArea.Children.Add(_sheet); // over the top of the page while open
            var root = new DockPanel { LastChildFill = true };
            foreach (var top in new UIElement[] { _topRow, secondRow })
            {
                DockPanel.SetDock(top, Dock.Top);
                root.Children.Add(top);
            }
            root.Children.Add(pageArea);
            Content = root;

            // Floating: drag the window by any empty part of the top rows.
            var grips = new FrameworkElement[] { _topRow, secondRow, _deskBand };
            foreach (var grip in grips)
                grip.MouseLeftButtonDown += (s, e) => { if (e.OriginalSource == s && _mode == SurfaceMode.Floating) { try { DragMove(); } catch (InvalidOperationException) { } } };
            var touch = new SurfaceTouch.Settings // a finger too (#64)
            {
                IsWindowGrip = hit => _mode == SurfaceMode.Floating && Array.IndexOf(grips, hit) >= 0,
                WindowMoved = OnMovedOrResized,
                TakesPress = CloseSheetFrom, // Phase 42
            };

            _host.StateChanged += Sync;
            SourceInitialized += (s, e) =>
            {
                _hwnd = new WindowInteropHelper(this).Handle;
                var src = HwndSource.FromHwnd(_hwnd);
                _appBar = new AppBar(_hwnd);
                _appBar.Moved += () => _host.SurfacePlacementChanged();
                src.AddHook(_appBar.WndProc);
                src.AddHook(WndProc);
                // #64: a tap or click here leaves the keyboard with the window you were in (a touch strip, a panel beside it).
                NativeMethods.SetExStyle(_hwnd, NativeMethods.GetExStyle(_hwnd) | NativeMethods.WS_EX_NOACTIVATE);
                SurfaceTouch.Attach(this, src, touch); // #64: and a finger here doesn't move the cursor
            };
            // …except in a text box (search, port, paths): typing needs the keyboard, so a click there takes it (a finger: SurfaceTouch).
            PreviewMouseDown += (s, e) =>
            {
                if (CloseSheetFrom(e.OriginalSource as DependencyObject)) { e.Handled = true; return; } // Phase 42
                TakeKeyboardForText(e.OriginalSource);
            };
            Closed += (s, e) => { _host.StateChanged -= Sync; _host.WindowsChanged -= _windows.Refresh; _appBar?.Undock(); };
            Sync();
            SelectTab(_tabMap);
        }

        // ───────────────────────── Top row (Phase 42) ─────────────────────────

        /// <summary>Home, Back, Forward, Up and the display menu at the left; ☰ and ✕ at the right; the breadcrumb between.</summary>
        private void BuildTopRow()
        {
            _topRow.Margin = new Thickness(4, 4, 4, 0);
            _home = SurfaceTheme.Button(SurfaceTheme.Glyph(SurfaceTheme.GHome), "Home (your Desktop folder)", (s, e) => _host.GoHome());
            _back = SurfaceTheme.Button(SurfaceTheme.Glyph(SurfaceTheme.GBack), "Back", (s, e) => _host.GoHistory(-1));
            _forward = SurfaceTheme.Button(SurfaceTheme.Glyph(SurfaceTheme.GForward), "Forward", (s, e) => _host.GoHistory(+1));
            _up = SurfaceTheme.Button(SurfaceTheme.Glyph(SurfaceTheme.GUp), "Up to the parent folder", (s, e) => _host.GoUp());
            var left = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var b in new[] { _home, _back, _forward, _up }) left.Children.Add(b);

            // #14: which monitor's desktop this is; with several, a menu to follow another one.
            _displayButton = SurfaceTheme.Button(null, "The display whose desktop this panel shows: the one you last clicked or scrolled on. Click to pick another.");
            _displayButton.MinWidth = 0;
            _displayButton.Padding = new Thickness(8, 0, 6, 0);
            _displayButton.BorderBrush = SurfaceTheme.B(Color.FromArgb(0x90, SurfaceTheme.Accent.R, SurfaceTheme.Accent.G, SurfaceTheme.Accent.B));
            _displayButton.BorderThickness = new Thickness(1);
            _displayButton.Margin = new Thickness(6, 6, 2, 6);
            _displayButton.Click += (s, e) => Menus.OpenBelow(DisplayMenu(), _displayButton);
            left.Children.Add(_displayButton);

            // Built here, shown in the ☰ sheet.
            _modeNormal = ModeButton("Normal", "Plain panning", DisplayMode.Normal);
            _modeDots = ModeButton("Dots", "Edge dots for off-screen icons", DisplayMode.EdgeDots);
            _modeFisheye = ModeButton("Fisheye", "The whole canvas at once", DisplayMode.Fisheye);
            _preview = SurfaceTheme.Toggle(SurfaceTheme.Glyph(SurfaceTheme.GPreview), "Show the next desktop in the background");
            _preview.Click += (s, e) => { if (!_syncing) _host.SetPreview(_preview.IsChecked == true); };
            _editZones = SurfaceTheme.Toggle(SurfaceTheme.GlyphText(SurfaceTheme.GEdit, "Zones"), "Edit zones");
            _editZones.Click += (s, e) => { if (!_syncing) _host.SetEditZones(_editZones.IsChecked == true); };

            _menuButton = SurfaceTheme.Toggle(SurfaceTheme.Glyph(SurfaceTheme.GMenu), "Display mode, preview, zones, and where this panel goes");
            _menuButton.Click += (s, e) => ShowSheet(_menuButton.IsChecked == true);
            var hide = SurfaceTheme.Button(SurfaceTheme.Glyph(SurfaceTheme.GClose), "Hide (bring it back with " + HotkeyText() + ")", (s, e) => HideRequested?.Invoke());
            hide.ToolTipOpening += (s, e) => hide.ToolTip = "Hide (bring it back with " + HotkeyText() + ")"; // the shortcut may have changed
            var right = new StackPanel { Orientation = Orientation.Horizontal };
            right.Children.Add(_menuButton);
            right.Children.Add(hide);

            DockPanel.SetDock(left, Dock.Left);
            DockPanel.SetDock(right, Dock.Right);
            _topRow.Children.Add(left);
            _topRow.Children.Add(right);
            _topRow.Children.Add(_crumbScroll); // fills what's left
        }

        private ContextMenu DisplayMenu()
        {
            var s = _host.State;
            var m = new ContextMenu();
            for (int i = 0; i < s.Displays.Count; i++)
            {
                int index = i;
                m.Items.Add(Menus.Item(s.Displays[i], () => _host.ShowDisplay(index), isChecked: i == s.DisplayIndex));
            }
            return m;
        }

        // ───────────────────────── The ☰ sheet (Phase 42) ─────────────────────────

        /// <summary>Display mode, preview, Edit zones and placement (Phase 43: the page tabs moved to the bookmark row).</summary>
        private Border BuildSheet()
        {
            var modes = new WrapPanel();
            foreach (var b in new[] { _modeNormal, _modeDots, _modeFisheye }) modes.Children.Add(b);
            modes.Children.Add(Divider());
            modes.Children.Add(_preview);
            modes.Children.Add(_editZones);
            modes.Children.Add(Divider());
            var place = SurfaceTheme.Button(SurfaceTheme.Glyph(SurfaceTheme.GDock), "Where this panel goes (and Exit)");
            place.Click += (s, e) => Menus.OpenBelow(PlacementMenu(), place);
            modes.Children.Add(place);

            return new Border
            {
                Child = modes,
                Background = SurfaceTheme.B(SurfaceTheme.Panel),
                BorderBrush = SurfaceTheme.B(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(0, 1, 0, 1),
                Padding = new Thickness(4, 2, 4, 4),
                VerticalAlignment = VerticalAlignment.Top,
                Visibility = Visibility.Collapsed,
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Direction = 270, Opacity = 0.55 },
            };
        }

        private void ShowSheet(bool open)
        {
            _menuButton.IsChecked = open;
            if (open == (_sheet.Visibility == Visibility.Visible)) return;
            _sheet.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (open) _sheet.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(100)));
        }

        /// <summary>
        /// A press while the sheet is open: outside it (and ☰), it closes. True if the press was on the page, which it then
        /// doesn't reach (as a click outside a menu only closes the menu); a press on the rows above still does its job.
        /// </summary>
        private bool CloseSheetFrom(DependencyObject hit)
        {
            if (_sheet == null || _sheet.Visibility != Visibility.Visible || !(hit is Visual v) || PresentationSource.FromVisual(v)?.RootVisual != this) return false;
            if (IsWithin(hit, _sheet) || IsWithin(hit, _menuButton)) return false;
            ShowSheet(false);
            return IsWithin(hit, _page);
        }

        private static bool IsWithin(DependencyObject d, DependencyObject ancestor)
        {
            for (; d != null; d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
                if (d == ancestor) return true;
            return false;
        }

        private string HotkeyText() => string.IsNullOrEmpty(_host.Settings.SurfaceHotkey) || !_host.SurfaceHotkeyWorks ? "the tray icon" : _host.Settings.SurfaceHotkey;

        private RadioButton ModeButton(string text, string tip, DisplayMode mode)
        {
            var b = new RadioButton { Content = text, ToolTip = tip, GroupName = "mode" };
            b.Click += (s, e) => { if (!_syncing) _host.SetDisplayMode(mode); };
            return b;
        }

        private static FrameworkElement Divider() => new Border
        {
            Width = 1, Margin = new Thickness(6, 10, 6, 10), Background = SurfaceTheme.B(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
        };

        // ───────────────────────── Breadcrumb (B2) ─────────────────────────

        private void BuildBreadcrumb(SurfaceState s)
        {
            _crumbs.Children.Clear();
            if (!s.HasNavigation) return;
            // Leading chevron: the top-level stack.
            _crumbs.Children.Add(Chevron(null, s.Breadcrumb.Count > 0 ? s.Breadcrumb[0].path : null));
            for (int i = 0; i < s.Breadcrumb.Count; i++)
            {
                var (label, path) = s.Breadcrumb[i];
                bool current = i == s.Breadcrumb.Count - 1;
                var b = SurfaceTheme.Button(new TextBlock { Text = label, FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal, Foreground = current ? SurfaceTheme.B(SurfaceTheme.Text) : SurfaceTheme.B(SurfaceTheme.Accent) },
                                            path, (o, e) => _host.Navigate(path));
                b.Padding = new Thickness(6, 0, 6, 0);
                b.MinWidth = 0;
                _crumbs.Children.Add(b);
                string next = i + 1 < s.Breadcrumb.Count ? s.Breadcrumb[i + 1].path : null;
                _crumbs.Children.Add(Chevron(path, next));
            }
            _crumbScroll.ScrollToRightEnd();
            Dispatcher.BeginInvoke(new Action(_crumbScroll.ScrollToRightEnd), DispatcherPriority.Loaded);
        }

        /// <summary>A › that drops down the folders under <paramref name="parent"/> (null: the top-level stack); <paramref name="current"/> is ticked.</summary>
        private Button Chevron(string parent, string current)
        {
            var b = SurfaceTheme.Button(SurfaceTheme.Glyph(SurfaceTheme.GChevron, 11), parent == null ? "Desktops" : "Folders in " + _host.Label(parent));
            b.MinWidth = 32;
            b.Padding = new Thickness(4, 0, 4, 0);
            b.Click += (s, e) =>
            {
                var menu = new ContextMenu();
                var entries = parent == null ? _host.TopLevel : _host.Subfolders(parent);
                const int Max = 300;
                foreach (var path in entries.Take(Max))
                {
                    string p = path;
                    menu.Items.Add(Menus.Item(_host.Label(p), () => _host.Navigate(p), isChecked: current != null && Navigation.NavigationModel.Same(p, current)));
                }
                if (entries.Count > Max) menu.Items.Add(Menus.Item($"… {entries.Count - Max} more", null, enabled: false));
                if (entries.Count == 0) menu.Items.Add(Menus.Item("(no folders)", null, enabled: false));
                Menus.OpenBelow(menu, b);
            };
            return b;
        }

        // ───────────────────────── Per-desktop toolbar (C1–C3) ─────────────────────────

        private void BuildDeskRow(SurfaceState s)
        {
            _deskRow.Children.Clear();
            _deskBand.Visibility = s.HasNavigation ? Visibility.Visible : Visibility.Collapsed;
            if (!s.HasNavigation) return;

            // #87 (Phase 35): an action, not one of the bookmarks: a "+" instead of the star, an accent tint and an
            // edge, and a divider before the bookmarks themselves.
            var save = SurfaceTheme.Button(SurfaceTheme.GlyphText(SurfaceTheme.GAdd, "Save view"), "Bookmark the current view (or draw one on the map)", (o, e) => _host.AddBookmark(null));
            save.Background = SurfaceTheme.B(Color.FromArgb(0x38, SurfaceTheme.Accent.R, SurfaceTheme.Accent.G, SurfaceTheme.Accent.B));
            save.BorderBrush = SurfaceTheme.B(Color.FromArgb(0x90, SurfaceTheme.Accent.R, SurfaceTheme.Accent.G, SurfaceTheme.Accent.B));
            save.BorderThickness = new Thickness(1);
            _deskRow.Children.Add(save);
            if (s.Bookmarks.Count > 0 || s.GlobalBookmarks.Count > 0) _deskRow.Children.Add(Divider());
            foreach (var bm in s.Bookmarks) _deskRow.Children.Add(BookmarkChip(bm, s));
            // #29 (Phase 21): the global bookmarks, on every desktop, after this desktop's own.
            if (s.GlobalBookmarks.Count > 0 && s.Bookmarks.Count > 0) _deskRow.Children.Add(Divider());
            foreach (var bm in s.GlobalBookmarks) _deskRow.Children.Add(BookmarkChip(bm, s));

            if (s.Shortcuts.Count > 0 || s.Bookmarks.Count > 0 || s.GlobalBookmarks.Count > 0) _deskRow.Children.Add(Divider());
            for (int i = 0; i < s.Shortcuts.Count; i++)
            {
                int index = i;
                var sc = s.Shortcuts[i];
                object content;
                if (sc.Kind == ShortcutInfo.Plugin)
                    content = SurfaceTheme.GlyphText(SurfaceTheme.GPlug, sc.Name);
                else if (sc.Kind == ShortcutInfo.Portal) // #30: shows or hides one portal; lit while it's open
                    content = new TextBlock { Text = "◳  " + Shorten(sc.Name, 18), VerticalAlignment = VerticalAlignment.Center,
                                              Foreground = SurfaceTheme.B(sc.Active ? SurfaceTheme.Accent : SurfaceTheme.Text), FontWeight = sc.Active ? FontWeights.SemiBold : FontWeights.Normal };
                else
                {
                    var p = new StackPanel { Orientation = Orientation.Horizontal };
                    var icon = sc.Missing ? null : ShellIcons.For(sc.Target);
                    if (icon != null) p.Children.Add(new Image { Source = icon, Width = 24, Height = 24 });
                    p.Children.Add(new TextBlock { Text = Shorten(sc.Name, 18), Margin = new Thickness(icon != null ? 6 : 0, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
                    content = p;
                }
                string tip = sc.Kind == ShortcutInfo.Plugin ? $"Add a {sc.Name} here" : sc.Kind == ShortcutInfo.Portal ? $"Show or hide the portal onto {sc.Name}" : sc.Target;
                if (sc.Missing) tip += " (missing)";
                var b = SurfaceTheme.Button(content, tip, (o, e) => _host.RunShortcut(index));
                if (sc.Missing) b.Opacity = 0.45;
                Menus.AttachContextMenu(b, () =>
                {
                    var m = new ContextMenu();
                    m.Items.Add(Menus.Item("Move left", () => _host.MoveShortcut(index, index - 1), enabled: index > 0));
                    m.Items.Add(Menus.Item("Move right", () => _host.MoveShortcut(index, index + 1), enabled: index < s.Shortcuts.Count - 1));
                    m.Items.Add(new Separator());
                    m.Items.Add(Menus.Item("Remove from this desktop's toolbar", () => _host.RemoveShortcut(index)));
                    return m;
                });
                _deskRow.Children.Add(b);
            }

            var add = SurfaceTheme.Button(SurfaceTheme.Glyph(SurfaceTheme.GAdd), "Add a button to this desktop's toolbar (or drop files here)");
            add.Click += (o, e) =>
            {
                var m = new ContextMenu();
                m.Items.Add(Menus.Item("A file or program…", BrowseForShortcut));
                var plugins = _host.AvailablePlugins;
                if (plugins.Count > 0)
                {
                    m.Items.Add(new Separator());
                    foreach (var (id, name) in plugins)
                    {
                        string pid = id;
                        m.Items.Add(Menus.Item($"Plugin: {name}", () => _host.AddPluginShortcut(pid)));
                    }
                }
                Menus.OpenBelow(m, add);
            };
            _deskRow.Children.Add(add);
            FitTabs(); // Phase 43
        }

        /// <summary>A bookmark's chip: a tap goes there; hold or right-click to rename it, list it on every desktop, or delete it.</summary>
        private Button BookmarkChip(Bookmark bm, SurfaceState s)
        {
            // A global bookmark of another desktop says which one ("Plans · Projects").
            bool elsewhere = bm.Global && !Navigation.NavigationModel.Same(bm.Desktop, s.CurrentFolder);
            string text = elsewhere ? bm.Name + " · " + _host.Label(bm.Desktop) : bm.Name;
            string tip = bm.Global ? $"Go to “{bm.Name}” on {_host.Label(bm.Desktop)} (on every desktop; hold or right-click for more)"
                                   : $"Go to “{bm.Name}” (hold or right-click for more)";
            var chip = SurfaceTheme.Button(SurfaceTheme.GlyphText(bm.Global ? SurfaceTheme.GStarFill : SurfaceTheme.GStar, Shorten(text, 28)), tip, (o, e) => _host.GoToBookmark(bm));
            chip.Foreground = SurfaceTheme.B(Color.FromRgb(0xF0, 0xC0, 0x60));
            Menus.AttachContextMenu(chip, () =>
            {
                var m = new ContextMenu();
                m.Items.Add(Menus.Item("Rename…", () =>
                {
                    string name = PromptWindow.Ask(this, "Rename bookmark", bm.Name);
                    if (!string.IsNullOrWhiteSpace(name)) _host.RenameBookmark(bm, name);
                }));
                m.Items.Add(Menus.Item(bm.Global && !_host.CanMakeLocal(bm) ? "On every desktop (go to its desktop to change)" : "On every desktop",
                                       () => _host.SetBookmarkGlobal(bm, !bm.Global), isChecked: bm.Global, enabled: !bm.Global || _host.CanMakeLocal(bm)));
                m.Items.Add(Menus.Item("Delete", () => _host.DeleteBookmark(bm)));
                return m;
            });
            return chip;
        }

        private static string Shorten(string s, int max) => s == null || s.Length <= max ? s : s.Substring(0, max - 1) + "…";

        private void BrowseForShortcut()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Add to this desktop's toolbar",
                Filter = "Programs and shortcuts|*.exe;*.lnk;*.url;*.bat;*.cmd|All files|*.*",
                DereferenceLinks = false, // keep the .lnk itself: it carries the icon and arguments
            };
            if (dlg.ShowDialog(this) == true) _host.AddShortcut(dlg.FileName);
        }

        private void OnDeskDragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Link : DragDropEffects.None;
            e.Handled = true;
        }

        private void OnDeskDrop(object sender, DragEventArgs e)
        {
            if (!(e.Data.GetData(DataFormats.FileDrop) is string[] paths)) return;
            foreach (var p in paths.Take(20)) _host.AddShortcut(p);
            e.Handled = true;
        }

        // ───────────────────────── Tabs: Map / Overview / Settings ─────────────────────────

        private StackPanel _tabStrip;
        private readonly List<(RadioButton tab, string glyph, string text)> _tabLooks = new List<(RadioButton, string, string)>();
        private bool _tabsCompact;
        private double _tabsFullWidth;

        private FrameworkElement BuildTabs()
        {
            _tabMap = Tab(SurfaceTheme.GMap, "Map");
            _tabOverview = Tab(SurfaceTheme.GTree, "Desktops");
            _tabWindows = Tab("", "Windows"); // Phase 36 (#85): a taskbar for plugin windows
            _tabSettings = Tab(SurfaceTheme.GSettings, "Settings");
            _tabStrip = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Top };
            foreach (var t in new[] { _tabMap, _tabOverview, _tabWindows, _tabSettings }) _tabStrip.Children.Add(t);
            return _tabStrip;
        }

        private RadioButton Tab(string glyph, string text)
        {
            var t = Tab(SurfaceTheme.GlyphText(glyph, text));
            _tabLooks.Add((t, glyph, text));
            return t;
        }

        /// <summary>
        /// Phase 43: the tabs share the bookmark row. When the bookmarks wouldn't fit beside the full tabs (a narrow docked
        /// panel), the tabs show only their icons (names in tooltips); the bookmarks wrap only if that's still not enough.
        /// </summary>
        private void FitTabs()
        {
            if (_tabStrip == null || _secondRow == null || _secondRow.ActualWidth <= 0) return;
            if (!_tabsCompact) { _tabStrip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); _tabsFullWidth = _tabStrip.DesiredSize.Width; }
            double bookmarks = 0;
            foreach (UIElement c in _deskRow.Children) { c.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); bookmarks += c.DesiredSize.Width; }
            bookmarks += _deskBand.Padding.Left + _deskBand.Padding.Right + 4;
            bool compact = bookmarks + _tabsFullWidth > _secondRow.ActualWidth;
            if (compact == _tabsCompact) return;
            _tabsCompact = compact;
            foreach (var (tab, glyph, text) in _tabLooks)
            {
                tab.Content = compact ? (object)SurfaceTheme.Glyph(glyph) : SurfaceTheme.GlyphText(glyph, text);
                tab.ToolTip = compact ? text : null;
                tab.MinWidth = 0;
            }
        }

        private RadioButton Tab(object content)
        {
            var t = new RadioButton { Content = content, GroupName = "tabs" };
            t.Checked += (s, e) => SelectTab(t);
            return t;
        }

        /// <summary>#57: the Settings tab, brought forward.</summary>
        public void ShowSettings()
        {
            SelectTab(_tabSettings);
            Activate();
        }

        /// <summary>Phase 36 (#85): the Windows tab, brought forward (from the window strip's "All windows…").</summary>
        public void ShowWindows() => SelectTab(_tabWindows);

        private void SelectTab(RadioButton tab)
        {
            if (tab.IsChecked != true) { tab.IsChecked = true; return; } // re-enters through Checked
            _page.Content = tab == _tabMap ? (object)_mapPage : tab == _tabOverview ? (object)_overview : tab == _tabWindows ? (object)_windows : _settingsPage;
            if (tab == _tabMap) _mapList.Refresh();
            if (tab == _tabOverview) _overview.Refresh();
            if (tab == _tabSettings) _settingsPage.Refresh();
            if (tab == _tabWindows) _windows.Refresh();
        }

        private void BuildMapTools()
        {
            _fitToggle = SurfaceTheme.Toggle(SurfaceTheme.Glyph(SurfaceTheme.GWhole), "Show the whole canvas (only the view and bookmarks)");
            _fitToggle.IsChecked = _map.ExtentMode == MapExtentMode.WholeCanvas;
            _fitToggle.Click += (s, e) => _map.ExtentMode = _fitToggle.IsChecked == true ? MapExtentMode.WholeCanvas : MapExtentMode.Content;
            _drawToggle = SurfaceTheme.Toggle(SurfaceTheme.GlyphText(SurfaceTheme.GRect, "Draw"), "Draw a bookmark on the map");
            _drawToggle.Click += (s, e) => _map.DrawMode = _drawToggle.IsChecked == true;
            _mapTools.Children.Add(_fitToggle);
            _mapTools.Children.Add(_drawToggle);
            // #1: shown while the wheel has zoomed the map.
            _fitButton = SurfaceTheme.Button(SurfaceTheme.GlyphText(SurfaceTheme.GFit, "Fit"), "Back to the whole desktop (or double-click the map)", (s, e) => _map.ResetZoom());
            _fitButton.Visibility = Visibility.Collapsed;
            _mapTools.Children.Add(_fitButton);
        }

        /// <summary>
        /// #2 (Phase 21): the Map tab is the desktops list and the map side by side, with a divider to drag. Dragged nearly
        /// shut, the list hides (the divider stays, to drag it back); a double-click on the divider hides or shows it.
        /// </summary>
        private Grid BuildMapPage()
        {
            var grid = new Grid();
            double width = _host.Settings.MapListWidth;
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width), MinWidth = 0 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 120 });
            Grid.SetColumn(_mapList, 0);
            var splitter = new GridSplitter
            {
                Width = 8, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                ResizeBehavior = GridResizeBehavior.PreviousAndNext, ResizeDirection = GridResizeDirection.Columns,
                Background = SurfaceTheme.B(Color.FromArgb(0x01, 0, 0, 0)), Cursor = Cursors.SizeWE, Focusable = false,
                ToolTip = "Drag to resize the desktops list (double-click to hide or show it)",
                Template = SplitterTemplate(),
            };
            Grid.SetColumn(splitter, 1);
            Grid.SetColumn(_map, 2);
            grid.Children.Add(_mapList);
            grid.Children.Add(splitter);
            grid.Children.Add(_map);
            // Phase 42: the map's own buttons, in its top-right corner (the tab row they were on is in the ☰ sheet now).
            var tools = new Border
            {
                Child = _mapTools, Background = SurfaceTheme.B(Color.FromArgb(0xC0, SurfaceTheme.Window.R, SurfaceTheme.Window.G, SurfaceTheme.Window.B)),
                CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 10, 10, 0),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            };
            Grid.SetColumn(tools, 2);
            grid.Children.Add(tools);
            _mapList.Visibility = width > 0 ? Visibility.Visible : Visibility.Collapsed;

            void Apply(double w)
            {
                if (w < 60) w = 0; // nearly shut: hidden
                grid.ColumnDefinitions[0].Width = new GridLength(w);
                _mapList.Visibility = w > 0 ? Visibility.Visible : Visibility.Collapsed;
                if (w > 0) _mapList.Refresh();
                _host.Settings.MapListWidth = w;
                _host.Settings.Save();
            }
            // While dragging, the column follows; the hidden list shows again as soon as the divider moves out.
            splitter.DragDelta += (s, e) => { if (_mapList.Visibility != Visibility.Visible && grid.ColumnDefinitions[0].ActualWidth > 0) { _mapList.Visibility = Visibility.Visible; _mapList.Refresh(); } };
            splitter.DragCompleted += (s, e) => Apply(grid.ColumnDefinitions[0].ActualWidth);
            splitter.MouseDoubleClick += (s, e) =>
            {
                Apply(grid.ColumnDefinitions[0].ActualWidth > 0 ? 0 : AppSettings.DefaultMapListWidth);
                e.Handled = true;
            };
            return grid;
        }

        /// <summary>A thin visible line in the middle of the splitter's wider grab area.</summary>
        private static ControlTemplate SplitterTemplate()
        {
            var root = new FrameworkElementFactory(typeof(Border));
            root.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            var line = new FrameworkElementFactory(typeof(Border));
            line.SetValue(FrameworkElement.WidthProperty, 2.0);
            line.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            line.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 12, 0, 12));
            line.SetValue(Border.CornerRadiusProperty, new CornerRadius(1));
            line.SetValue(Border.BackgroundProperty, SurfaceTheme.B(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)));
            root.AppendChild(line);
            return new ControlTemplate(typeof(GridSplitter)) { VisualTree = root };
        }

        // ───────────────────────── State → controls ─────────────────────────

        private void Sync()
        {
            var s = _host.State;
            _syncing = true;
            try
            {
                _home.IsEnabled = s.HasNavigation && !s.AtHome && !s.EditZones;
                _back.IsEnabled = s.CanBack && !s.EditZones;
                _forward.IsEnabled = s.CanForward && !s.EditZones;
                _up.IsEnabled = s.CanUp && !s.EditZones;
                _modeNormal.IsChecked = s.Mode == DisplayMode.Normal;
                _modeDots.IsChecked = s.Mode == DisplayMode.EdgeDots;
                _modeFisheye.IsChecked = s.Mode == DisplayMode.Fisheye;
                _preview.IsChecked = s.Preview;
                _preview.IsEnabled = s.HasNavigation;
                _editZones.IsChecked = s.EditZones;
                BuildBreadcrumb(s);
                BuildDeskRow(s);
                // #14 / Phase 42: the display menu, with several monitors.
                _displayButton.Visibility = s.Displays.Count > 1 && s.MonitorLabel != null ? Visibility.Visible : Visibility.Collapsed;
                if (s.MonitorLabel != null)
                {
                    var label = new StackPanel { Orientation = Orientation.Horizontal };
                    label.Children.Add(new TextBlock { Text = s.MonitorLabel, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
                    label.Children.Add(new TextBlock { Text = SurfaceTheme.GChevronDown, FontFamily = new FontFamily("Segoe MDL2 Assets, Segoe UI Symbol"), FontSize = 9, Margin = new Thickness(6, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center });
                    _displayButton.Content = label;
                }
            }
            finally { _syncing = false; }

            // C2: the per-desktop row swaps with a quick fade instead of animating with the canvas.
            if (!string.Equals(_shownFolder, s.CurrentFolder, StringComparison.OrdinalIgnoreCase))
            {
                bool first = _shownFolder == null;
                _shownFolder = s.CurrentFolder;
                if (!first) _deskRow.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
                if (_page.Content == _overview) _overview.Refresh();
                if (_page.Content == _mapPage && _mapList.Visibility == Visibility.Visible) _mapList.Refresh(); // #2
                if (_page.Content == _settingsPage) _settingsPage.Refresh(); // its "This desktop" section
            }
            // Phase 11: the pan mode changed from the canvas menu while the Settings tab is open.
            // Deferred: this often runs inside the click on one of that page's own buttons.
            // Phase 18: likewise the settings that moved in from the menus (display mode, preview, snap, edit zones).
            else if (((s.PanAxis, s.PageFraction) != _shownPan || (s.Mode, s.Preview, s.EdgeDotsNearest, s.SnapToGrid, s.EditZones, s.DisplayIndex, _host.WindowMode) != _shownToggles)
                     && _page.Content == _settingsPage) Dispatcher.BeginInvoke(new Action(_settingsPage.Refresh));
            _shownPan = (s.PanAxis, s.PageFraction);
            _shownToggles = (s.Mode, s.Preview, s.EdgeDotsNearest, s.SnapToGrid, s.EditZones, s.DisplayIndex, _host.WindowMode);

            // A desktop was made, renamed, pinned or removed while its list is open.
            bool listed = _page.Content == _overview || _page.Content == _mapPage && _mapList.Visibility == Visibility.Visible;
            string desktops = listed ? string.Join("|", _host.TopLevel.Select(p => p + "=" + _host.Label(p))) : null;
            if (listed && _shownDesktops != null && desktops != _shownDesktops)
                Dispatcher.BeginInvoke(new Action(() => { if (_page.Content == _overview) _overview.Refresh(); else if (_page.Content == _mapPage) _mapList.Refresh(); }));
            _shownDesktops = desktops;

            // Phase 12: an agent connected or left, or the listener was switched: the Settings tab's list follows.
            string remote = $"{_host.AcceptingRemotePlugins}|{_host.RemoteListening}|" + string.Join(",", _host.AllowedComputers.Select(c => $"{c.address}={c.name}:{c.online}"))
                          + "|" + string.Join(",", _host.CanvasMonitors) + "|" + string.Join(",", _host.TaskbarEdges); // Phase 44: monitors, and our taskbar on each
            if (remote != _shownRemote && _shownRemote != null && _page.Content == _settingsPage) Dispatcher.BeginInvoke(new Action(_settingsPage.Refresh));
            _shownRemote = remote;
        }

        private string _shownRemote;

        private (Canvas.PanAxis, double) _shownPan;
        private (DisplayMode, bool, bool, bool, bool, int, Shell.CanvasWindowMode) _shownToggles;
        private string _shownDesktops;

        // ───────────────────────── Placement (A2) ─────────────────────────

        /// <summary>Shows the surface where it was last placed for this monitor arrangement (a sensible default otherwise).</summary>
        public void ShowOnPreferredMonitor()
        {
            if (WindowState != WindowState.Normal) WindowState = WindowState.Normal; // Win+M / Win+Down minimized it (no taskbar button)
            if (!IsVisible)
            {
                new WindowInteropHelper(this).EnsureHandle();
                ApplyPlacement(); // before showing, so it doesn't flash somewhere else first
                Show();
            }
            ApplyPlacement();
            Activate();
        }

        public void HideSurface()
        {
            _appBar?.Undock(); // give the screen space back
            Hide();
        }

        public void CloseForShutdown()
        {
            _closingForShutdown = true;
            _host.StateChanged -= Sync;
            _appBar?.Undock();
            Close();
        }

        /// <summary>
        /// The virtual desktop entry on the Desktops tab under a screen point (physical pixels), or null: canvas icons
        /// dragged there are added to it (Phase 7 A4).
        /// </summary>
        public string VirtualDesktopAt(int sx, int sy)
        {
            // The Desktops tab, or (#2) the list beside the map.
            var panel = _page.Content == _overview ? _overview : _page.Content == _mapPage && _mapList.Visibility == Visibility.Visible ? _mapList : null;
            if (!IsVisible || panel == null || _hwnd == IntPtr.Zero) return null;
            if (!NativeMethods.GetWindowRect(_hwnd, out RECT w) || sx < w.Left || sx >= w.Right || sy < w.Top || sy >= w.Bottom) return null;
            try { return panel.VirtualDesktopAt(panel.PointFromScreen(new Point(sx, sy))); }
            catch (InvalidOperationException) { return null; } // not connected to a presentation source
        }

        public const string HintMap = "map", HintPanel = "panel";

        /// <summary>Phase 42, for the hints: <see cref="HintMap"/> over the map page's map, <see cref="HintPanel"/> elsewhere on this panel, null off it (or covered).</summary>
        public string HintArea(POINT pt)
        {
            if (!IsVisible || _hwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(_hwnd, out RECT w) || pt.X < w.Left || pt.X >= w.Right || pt.Y < w.Top || pt.Y >= w.Bottom) return null;
            var top = NativeMethods.WindowFromPoint(pt);
            if (top != _hwnd && !NativeMethods.IsChild(_hwnd, top)) return null; // a menu or another window over it
            try
            {
                var hit = InputHitTest(PointFromScreen(new Point(pt.X, pt.Y))) as DependencyObject;
                if (_page.Content == _mapPage && IsWithin(hit, _map)) return HintMap;
            }
            catch (InvalidOperationException) { }
            return HintPanel;
        }

        /// <summary>True if the surface covers any part of <paramref name="r"/> (physical pixels).</summary>
        public bool Overlaps(RECT r) => _hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(_hwnd, out RECT w) && Monitors.Overlap(w, r) > 0;

        private SurfacePlacement CurrentPlacement(bool create)
        {
            var monitors = Monitors.All();
            string key = Monitors.Arrangement(monitors);
            var p = _host.Settings.SurfacePlacements.FirstOrDefault(x => x.Arrangement == key);
            if (p != null || !create) return p;
            p = DefaultPlacement(monitors);
            p.Arrangement = key;
            _host.Settings.SurfacePlacements.Add(p);
            return p;
        }

        /// <summary>A second monitor: fill it (the "cockpit"). One monitor: a floating panel at the right of the screen.</summary>
        private SurfacePlacement DefaultPlacement(List<MonitorInfo> monitors)
        {
            // Phase 44: one without a canvas first; and it doesn't cover the only canvas when the main monitor's is off.
            var secondary = monitors.FirstOrDefault(m => !m.Primary && !_host.HasCanvas(m)) ??
                            (monitors.Any(m => m.Primary && _host.HasCanvas(m)) ? monitors.FirstOrDefault(m => !m.Primary) : null);
            if (secondary != null) return new SurfacePlacement { ModeValue = SurfaceMode.FullMonitor, Monitor = secondary.Key };
            var primary = monitors.OrderByDescending(m => _host.HasCanvas(m)).ThenByDescending(m => m.Primary).FirstOrDefault();
            var p = new SurfacePlacement { ModeValue = SurfaceMode.Floating };
            if (primary != null)
            {
                var wa = primary.WorkArea;
                int w = (int)(440 * primary.Scale), h = Math.Min(wa.Height - 80, (int)(760 * primary.Scale));
                p.X = wa.Right - w - 40; p.Y = wa.Top + 40; p.Width = w; p.Height = h;
            }
            return p;
        }

        private void ApplyPlacement()
        {
            if (_hwnd == IntPtr.Zero) _hwnd = new WindowInteropHelper(this).EnsureHandle();
            var p = CurrentPlacement(create: true);
            var monitors = Monitors.All();
            var monitor = Monitors.Find(monitors, p.Monitor) ?? monitors.FirstOrDefault(m => !m.Primary) ?? monitors.FirstOrDefault(m => m.Primary);
            _mode = p.ModeValue;
            if (monitor == null) return;

            switch (_mode)
            {
                case SurfaceMode.Docked:
                    var edge = Enum.TryParse(p.Edge, out AppBar.Edge e) ? e : AppBar.Edge.Right;
                    double thickness = p.Thickness > 0 ? p.Thickness : 380;
                    _appBar?.Dock(edge, monitor.Bounds, (int)(thickness * monitor.Scale));
                    break;
                case SurfaceMode.FullMonitor:
                    _appBar?.Undock();
                    SetBounds(monitor.WorkArea);
                    break;
                default:
                    _appBar?.Undock();
                    var r = new RECT { Left = (int)p.X, Top = (int)p.Y, Right = (int)(p.X + p.Width), Bottom = (int)(p.Y + p.Height) };
                    // Off every monitor now (a monitor was unplugged): back to the default spot.
                    if (p.Width < 200 || p.Height < 200 || Monitors.Containing(monitors, r) == null)
                    {
                        var d = DefaultPlacement(monitors.Where(m => m.Primary).ToList());
                        r = new RECT { Left = (int)d.X, Top = (int)d.Y, Right = (int)(d.X + d.Width), Bottom = (int)(d.Y + d.Height) };
                    }
                    SetBounds(r);
                    break;
            }
            // A move to a monitor with another DPI makes WPF resize the window after the fact: put it back.
            Dispatcher.BeginInvoke(new Action(() => { if (IsVisible) Reassert(); }), DispatcherPriority.Background);
            _host.SurfacePlacementChanged();
        }

        private void Reassert()
        {
            var p = CurrentPlacement(create: false);
            if (p == null) return;
            var monitor = Monitors.Find(Monitors.All(), p.Monitor);
            if (p.ModeValue == SurfaceMode.FullMonitor && monitor != null) SetBounds(monitor.WorkArea);
            else if (p.ModeValue == SurfaceMode.Docked && monitor != null && Enum.TryParse(p.Edge, out AppBar.Edge e))
                _appBar?.Dock(e, monitor.Bounds, (int)((p.Thickness > 0 ? p.Thickness : 380) * monitor.Scale));
        }

        private void SetBounds(RECT r) =>
            NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, 0x0004 /* NOZORDER */ | 0x0010 /* NOACTIVATE */);

        private MonitorInfo CurrentMonitor()
        {
            var monitors = Monitors.All();
            if (_hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(_hwnd, out RECT w) && Monitors.Containing(monitors, w) is MonitorInfo m) return m;
            return monitors.FirstOrDefault(x => x.Primary) ?? monitors.FirstOrDefault();
        }

        private void SetMode(SurfaceMode mode, string edge = null, MonitorInfo monitor = null)
        {
            var p = CurrentPlacement(create: true);
            var current = CurrentMonitor();
            if (p.ModeValue == SurfaceMode.Floating) RememberFloatingRect(p); // so going back to floating restores it
            monitor = monitor ?? current;
            p.ModeValue = mode;
            if (monitor != null) p.Monitor = monitor.Key;
            if (edge != null) p.Edge = edge;
            if (mode == SurfaceMode.Floating && monitor != null && monitor != current)
            {
                // Moving a floating panel to another monitor: same size, centred there.
                var wa = monitor.WorkArea;
                double w = Math.Min(p.Width > 0 ? p.Width : 440, wa.Width), h = Math.Min(p.Height > 0 ? p.Height : 700, wa.Height);
                p.X = wa.Left + (wa.Width - w) / 2; p.Y = wa.Top + (wa.Height - h) / 2; p.Width = w; p.Height = h;
            }
            Log.Info($"Control surface: {mode}{(mode == SurfaceMode.Docked ? " " + p.Edge : "")} on {p.Monitor}");
            _host.Settings.Save();
            ApplyPlacement();
        }

        private void RememberFloatingRect(SurfacePlacement p)
        {
            if (_hwnd == IntPtr.Zero || !IsVisible || !NativeMethods.GetWindowRect(_hwnd, out RECT r)) return;
            p.X = r.Left; p.Y = r.Top; p.Width = r.Width; p.Height = r.Height;
        }

        private ContextMenu PlacementMenu()
        {
            var p = CurrentPlacement(create: true);
            var m = new ContextMenu();
            m.Items.Add(Menus.Item("Floating window", () => SetMode(SurfaceMode.Floating), p.ModeValue == SurfaceMode.Floating));
            var dock = Menus.Item("Dock to an edge", null, p.ModeValue == SurfaceMode.Docked);
            foreach (var edge in new[] { "Left", "Top", "Right", "Bottom" })
            {
                string ed = edge;
                dock.Items.Add(Menus.Item(edge, () => SetMode(SurfaceMode.Docked, ed), p.ModeValue == SurfaceMode.Docked && p.Edge == ed));
            }
            m.Items.Add(dock);
            m.Items.Add(Menus.Item("Fill this monitor", () => SetMode(SurfaceMode.FullMonitor), p.ModeValue == SurfaceMode.FullMonitor));
            var monitors = Monitors.All();
            if (monitors.Count > 1)
            {
                var move = Menus.Item("Move to monitor", null);
                var current = CurrentMonitor();
                int n = 1;
                foreach (var mon in monitors.OrderBy(x => x.Bounds.Left).ThenBy(x => x.Bounds.Top))
                {
                    var target = mon;
                    string label = $"Display {n++}{(mon.Primary ? " (main)" : "")}{(_host.HasCanvas(mon) ? "" : ", no canvas")} – {mon.Bounds.Width}×{mon.Bounds.Height}";
                    move.Items.Add(Menus.Item(label, () => SetMode(CurrentPlacement(true).ModeValue, null, target), current != null && current.Key == mon.Key));
                }
                m.Items.Add(move);
            }
            if (_host.WindowModesAvailable)
            {
                // #5 (Phase 14): where the canvas lives.
                var canvas = Menus.Item("Canvas", null);
                foreach (var mode in Shell.CanvasWindowModes.All)
                {
                    var cm = mode;
                    canvas.Items.Add(Menus.Item(Shell.CanvasWindowModes.Name(cm), () => _host.SetWindowMode(cm), _host.WindowMode == cm));
                }
                m.Items.Add(new Separator());
                m.Items.Add(canvas);
            }
            m.Items.Add(new Separator());
            m.Items.Add(Menus.Item("Hide  (" + HotkeyText() + ")", () => HideRequested?.Invoke()));
            m.Items.Add(new Separator());
            m.Items.Add(Menus.Item("Exit InfiniDesktop…", ConfirmExit));
            return m;
        }

        /// <summary>Backlog #20: quitting from the surface, after a confirmation (No is the default answer).</summary>
        private void ConfirmExit()
        {
            var answer = MessageBox.Show(this, "Exit InfiniDesktop?\n\nThe canvas closes, and Windows' own desktop is back until you start InfiniDesktop again.",
                                         "InfiniDesktop", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer == MessageBoxResult.Yes) ExitRequested?.Invoke();
        }

        /// <summary>#64: the surface takes the keyboard only for typing: when a text box is pressed.</summary>
        private void TakeKeyboardForText(object source)
        {
            for (var d = source as DependencyObject; d != null; d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
                if (d is TextBox || d is PasswordBox || d is ComboBox c && c.IsEditable)
                {
                    if (!IsActive) Activate();
                    return;
                }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_EXITSIZEMOVE = 0x0232, WM_DISPLAYCHANGE = 0x007E, WM_SETTINGCHANGE = 0x001A, WM_SYSCOMMAND = 0x0112, SC_CLOSE = 0xF060;
            const int WM_MOUSEACTIVATE = 0x0021, MA_NOACTIVATE = 3, WM_POINTERACTIVATE = 0x024B, PA_NOACTIVATE = 3;
            // #64: clicks and touches never activate it (WS_EX_NOACTIVATE says so too; this covers every path).
            if (msg == WM_MOUSEACTIVATE) { handled = true; SurfaceTouch.RaiseWithoutFocus(_hwnd); return new IntPtr(MA_NOACTIVATE); }
            if (msg == WM_POINTERACTIVATE) { handled = true; return new IntPtr(PA_NOACTIVATE); }
            // Alt+F4 hides it (it comes back with the hotkey). Only that: app shutdown closes the window for real, and
            // must not record it as hidden.
            if (msg == WM_SYSCOMMAND && (wParam.ToInt64() & 0xFFF0) == SC_CLOSE && !_closingForShutdown)
            {
                handled = true;
                Dispatcher.BeginInvoke(new Action(() => HideRequested?.Invoke()));
                return IntPtr.Zero;
            }
            if (msg == WM_EXITSIZEMOVE) Dispatcher.BeginInvoke(new Action(OnMovedOrResized));
            else if (msg == WM_DISPLAYCHANGE || (msg == WM_SETTINGCHANGE && wParam.ToInt64() == 0x002F /* SPI_SETWORKAREA */ && _mode == SurfaceMode.FullMonitor))
            {
                // Monitors came or went (or the taskbar moved): use the placement remembered for the new arrangement, once
                // things settle (a hot-plug sends a burst of these).
                if (_replace == null)
                {
                    _replace = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(600) };
                    _replace.Tick += (s, e) => { _replace.Stop(); if (IsVisible) ApplyPlacement(); };
                }
                _replace.Stop();
                _replace.Start();
            }
            else if (msg == (int)TaskbarCreated && TaskbarCreated != 0)
            {
                // Explorer restarted and forgot every app bar: register again.
                _appBar?.Forget();
                if (_mode == SurfaceMode.Docked && IsVisible) Dispatcher.BeginInvoke(new Action(ApplyPlacement), DispatcherPriority.Background);
            }
            return IntPtr.Zero;
        }

        /// <summary>The user moved or resized the window: remember it (floating rect, or the docked strip's thickness).</summary>
        private void OnMovedOrResized()
        {
            var p = CurrentPlacement(create: true);
            if (!NativeMethods.GetWindowRect(_hwnd, out RECT r)) return;
            if (p.ModeValue == SurfaceMode.Floating) RememberFloatingRect(p);
            else if (p.ModeValue == SurfaceMode.Docked)
            {
                var mon = Monitors.Find(Monitors.All(), p.Monitor) ?? CurrentMonitor();
                double scale = mon?.Scale ?? 1;
                bool vertical = p.Edge == "Left" || p.Edge == "Right";
                p.Thickness = Math.Max(120, (vertical ? r.Width : r.Height) / scale);
                ApplyPlacement(); // snap back to the edge with the new thickness
            }
            else ApplyPlacement(); // a full-monitor panel doesn't move
            _host.Settings.Save();
            _host.SurfacePlacementChanged();
        }
    }
}
