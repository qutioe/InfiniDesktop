using System;
using System.Drawing;
using System.Windows.Forms;

namespace InfiniDesktop
{
    /// <summary>
    /// Notification-area icon. The canvas sits behind the desktop icons and has no chrome, so this is the way to quit,
    /// force a re-hook, or enter zone-edit mode. Deliberately minimal; not the toolbar/settings UI from later phases.
    /// </summary>
    internal sealed class TrayIcon : IDisposable
    {
        private readonly NotifyIcon _icon;
        private readonly ToolStripMenuItem _editZones;

        public TrayIcon(Action onReattach, Action onExit, Action<bool> onEditZones = null,
                        Func<bool?> explorerIconsVisible = null, Action<bool> setExplorerIconsVisible = null)
        {
            var menu = new ContextMenuStrip();
            if (onEditZones != null)
            {
                _editZones = new ToolStripMenuItem("Edit zones") { CheckOnClick = true };
                _editZones.CheckedChanged += (s, e) => onEditZones(_editZones.Checked);
                menu.Items.Add(_editZones);
            }
            if (explorerIconsVisible != null && setExplorerIconsVisible != null)
            {
                var hide = new ToolStripMenuItem("Hide Explorer's desktop icons");
                menu.Opening += (s, e) =>
                {
                    var visible = explorerIconsVisible();
                    hide.Enabled = visible != null;
                    hide.Checked = visible == false;
                };
                hide.Click += (s, e) => setExplorerIconsVisible(hide.Checked); // checked = hidden → make visible again
                menu.Items.Add(hide);
            }
            if (menu.Items.Count > 0) menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Re-attach to desktop", null, (s, e) => onReattach());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit InfiniDesktop", null, (s, e) => onExit());

            _icon = new NotifyIcon
            {
                Icon = AppIcon.Small,
                Text = "InfiniDesktop " + AppVersion.Line, // Phase 34 (a tooltip is cut at 63 characters)
                ContextMenuStrip = menu,
                Visible = true,
            };
        }

        /// <summary>
        /// A "Display" submenu at the top (Phase 4): the background preview toggle and the three display modes (§6.6/§6.7).
        /// Check marks are read from <paramref name="state"/> each time the menu opens, so they never go stale.
        /// </summary>
        public void AddDisplayMenu(Func<(bool preview, DisplayMode mode, bool edgeDotsNearest)> state, Action<bool> setPreview, Action<DisplayMode> setMode,
                                   Action<bool> setEdgeDotsNearest)
        {
            var menu = _icon.ContextMenuStrip;
            var display = new ToolStripMenuItem("Display");
            var preview = new ToolStripMenuItem("Show next desktop in background");
            preview.Click += (s, e) => setPreview(!preview.Checked);
            display.DropDownItems.Add(preview);
            display.DropDownItems.Add(new ToolStripSeparator());
            var modes = new[] { (DisplayMode.Normal, "Normal"), (DisplayMode.EdgeDots, "Edge dots for off-screen icons"), (DisplayMode.Fisheye, "Fisheye (whole canvas)") };
            foreach (var (mode, text) in modes)
            {
                var item = new ToolStripMenuItem(text) { Tag = mode };
                item.Click += (s, e) => setMode(mode);
                display.DropDownItems.Add(item);
            }
            display.DropDownItems.Add(new ToolStripSeparator());
            var nearest = new ToolStripMenuItem("Edge dots stay level with their icons");
            nearest.Click += (s, e) => setEdgeDotsNearest(!nearest.Checked);
            display.DropDownItems.Add(nearest);
            menu.Opening += (s, e) =>
            {
                var (p, m, n) = state();
                preview.Checked = p;
                nearest.Checked = n;
                nearest.Enabled = m == DisplayMode.EdgeDots;
                foreach (ToolStripItem i in display.DropDownItems)
                    if (i is ToolStripMenuItem mi && mi.Tag is DisplayMode dm) mi.Checked = dm == m;
            };
            menu.Items.Insert(0, display);
            menu.Items.Insert(1, new ToolStripSeparator());
        }

        /// <summary>"Control panel" at the very top (Phase 6 decision F1): shows or hides it, checked while it's open.</summary>
        public void AddSurfaceItem(Func<bool> isVisible, Action toggle, Func<string> hotkey = null)
        {
            var menu = _icon.ContextMenuStrip;
            var item = new ToolStripMenuItem("Control panel");
            item.Click += (s, e) => toggle();
            menu.Opening += (s, e) =>
            {
                item.Checked = isVisible();
                string key = hotkey?.Invoke();
                item.ShortcutKeyDisplayString = string.IsNullOrEmpty(key) ? null : key;
            };
            menu.Items.Insert(0, item);
            menu.Items.Insert(1, new ToolStripSeparator());
            _icon.DoubleClick += (s, e) => toggle();
        }

        /// <summary>Phase 24: "Update from a package…" just above Exit (when the updater is installed next to InfiniDesktop).</summary>
        public void AddUpdateItem(Action update)
        {
            var menu = _icon.ContextMenuStrip;
            menu.Items.Insert(Math.Max(0, menu.Items.Count - 2), new ToolStripMenuItem("Update from a package…", null, (s, e) => update()));
        }


        /// <summary>Phase 34: "About InfiniDesktop" just above Exit (which version this is).</summary>
        public void AddAboutItem(Action open)
        {
            var menu = _icon.ContextMenuStrip;
            menu.Items.Insert(Math.Max(0, menu.Items.Count - 2), new ToolStripMenuItem("About InfiniDesktop", null, (s, e) => open()));
        }
        /// <summary>Phase 35: "Install update: …" at the top while a newer package is waiting (null: none).</summary>
        public void SetUpdateReady(string text, Action install)
        {
            var menu = _icon.ContextMenuStrip;
            if (_updateReady != null) { menu.Items.Remove(_updateReady); _updateReady.Dispose(); _updateReady = null; }
            if (text == null) return;
            _updateReady = new ToolStripMenuItem(text, null, (s, e) => install()) { Font = new Font(menu.Font, FontStyle.Bold) };
            menu.Items.Insert(0, _updateReady);
        }

        private ToolStripMenuItem _updateReady;

        /// <summary>#57: "Settings…" just above Exit.</summary>
        public void AddSettingsItem(Action open)
        {
            var menu = _icon.ContextMenuStrip;
            menu.Items.Insert(Math.Max(0, menu.Items.Count - 2), new ToolStripMenuItem("Settings…", null, (s, e) => open()));
        }

        /// <summary>Sets the "Edit zones" check (raises the same callback as clicking it).</summary>
        public bool EditZonesChecked
        {
            get => _editZones?.Checked ?? false;
            set { if (_editZones != null) _editZones.Checked = value; }
        }

        /// <summary>Phase 16: a short balloon from the tray icon (files arrived, a copy failed).</summary>
        public void ShowNotice(string title, string text)
        {
            try { _icon.ShowBalloonTip(5000, title ?? "InfiniDesktop", string.IsNullOrEmpty(text) ? " " : text, ToolTipIcon.Info); } catch { }
        }

        public void Dispose()
        {
            _icon.Visible = false;
            _icon.ContextMenuStrip?.Dispose();
            _icon.Dispose();
        }
    }
}
