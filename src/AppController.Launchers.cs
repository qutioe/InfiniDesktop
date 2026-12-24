using System;
using System.Collections.Generic;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Native;
using InfiniDesktop.Plugins;
using InfiniDesktop.Shell;

namespace InfiniDesktop
{
    /// <summary>
    /// Phase 37 (docs/phase37-decisions.md): launching plugins other than from the canvas menu. Launcher icons on the
    /// canvas (Add ▸ Launcher icon, or from a window's or the taskbar's menu) and pins on the taskbar (every desktop, or
    /// this one). Both name a plugin by key (Canvas.PluginKeys), so another computer's plugin works when its agent is
    /// connected and shows faded otherwise.
    /// </summary>
    internal sealed partial class AppController
    {
        private const int CmdAddLauncher = ShellContextMenu.FirstCustomId + 1300;   // + plugin index (up to MaxAddPlugin)
        private const int CmdChooseWindow = ShellContextMenu.FirstCustomId + 1400;  // + window index (up to 40)
        private const int CmdKeyNewWindow = ShellContextMenu.FirstCustomId + 1450, CmdKeyPinEverywhere = CmdKeyNewWindow + 1,
                          CmdKeyPinHere = CmdKeyNewWindow + 2, CmdKeyMakeLauncher = CmdKeyNewWindow + 3, CmdKeyCloseAll = CmdKeyNewWindow + 4,
                          CmdKeyMinimizeAll = CmdKeyNewWindow + 5, CmdKeyOpen = CmdKeyNewWindow + 6, CmdLauncherRemove = CmdKeyNewWindow + 7;
        private const int MaxChooseWindows = 40;

        // ───────────────────────── Keys ─────────────────────────

        /// <summary>The plugin a key names, if it's here now (another computer's: while its agent is connected).</summary>
        private PluginManifest ManifestForKey(string key)
        {
            if (_plugins == null || string.IsNullOrEmpty(key)) return null;
            string computer = PluginKeys.ComputerOf(key), id = PluginKeys.PluginIdOf(key);
            foreach (var m in _plugins.Manifests)
            {
                if (computer == null)
                {
                    if (m.Remote == null && PluginKeys.Same(m.Id, id)) return m;
                }
                else if (m.Remote is RemoteOrigin o && o.Online && PluginKeys.Same(o.Computer, computer) && PluginKeys.Same(o.PluginId, id)) return m;
            }
            return null;
        }

        private PluginManifest LauncherManifest(LauncherRecord l) => ManifestForKey(l?.Key);

        /// <summary>A key's name: its plugin's (without "(on COMPUTER)"), else as last seen on a launcher, else from its id.</summary>
        private string NameForKey(string key)
        {
            if (ManifestForKey(key) is PluginManifest m) return PlainPluginName(m);
            var seen = _source?.Launchers.Select(i => i.Payload as LauncherRecord).FirstOrDefault(l => l != null && PluginKeys.Same(l.Key, key));
            if (!string.IsNullOrEmpty(seen?.Name)) return seen.Name;
            string id = PluginKeys.PluginIdOf(key);
            string last = id.Contains('.') ? id.Substring(id.LastIndexOf('.') + 1) : id;
            return last.Length > 0 ? char.ToUpperInvariant(last[0]) + last.Substring(1) : key;
        }

        /// <summary>A key's windows on the desktop shown here (pinned to the screen too), oldest first.</summary>
        private List<HostedInstance> WindowsOfKey(string key) =>
            _plugins?.Instances.Where(i => i.Window == null && i.Manifest != null && PluginKeys.Same(i.Manifest.Key, key) && (i.Scene == _scene && i.Item != null || _pinnedPlugins.Contains(i))).ToList()
            ?? new List<HostedInstance>();

        // ───────────────────────── Launching ─────────────────────────

        /// <summary>
        /// Opens a plugin, as the taskbar and launcher icons do: no window here yet (or <paramref name="forceNew"/>, or files
        /// to give it): a new one, next to <paramref name="near"/> (a launcher icon) or in the middle of the view. One window:
        /// it's shown (from the taskbar, the one with the keyboard is minimized instead). Several: a menu to choose.
        /// </summary>
        private void Launch(string key, CanvasItem near, POINT menuAt, bool forceNew, bool fromTaskbar, List<string> files = null)
        {
            var m = ManifestForKey(key);
            var windows = WindowsOfKey(key);
            if (m == null && (forceNew || windows.Count == 0 || files != null))
            {
                string computer = PluginKeys.ComputerOf(key);
                Notices.Post(computer != null ? $"{NameForKey(key)} runs on {computer}, which isn't connected now." : $"{NameForKey(key)} isn't installed on this computer.");
                return;
            }
            if (forceNew || windows.Count == 0 || files != null) { OpenNewWindow(m, near, windows.Count, files); return; }
            if (windows.Count == 1)
            {
                var w = windows[0];
                if (fromTaskbar && w.Focused && w.Live && !w.Minimized) MinimizeWindow(w); // like a taskbar: the active one goes down
                else ShowWindowHere(w);
                return;
            }
            // Several: which one?
            var items = windows.Take(MaxChooseWindows).Select((w, i) => (CmdChooseWindow + i, MenuEntry.Escape(w.Caption) + (w.Minimized ? "    (minimized)" : ""), w.Focused)).ToList();
            items.Add((CmdKeyNewWindow, "New window", false));
            int id = WithClaimsSuspended(() => TrackCustomOnlyMenu(_controlWindow.Handle, menuAt, items)); // a click on the canvas closes it
            if (id == CmdKeyNewWindow) OpenNewWindow(m, near, windows.Count, null);
            else if (id >= CmdChooseWindow && id < CmdChooseWindow + Math.Min(MaxChooseWindows, windows.Count)) ShowWindowHere(windows[id - CmdChooseWindow]);
        }

        /// <summary>A new window: beside the launcher icon, or in the middle of the view (a little down and right of the last one).</summary>
        private void OpenNewWindow(PluginManifest m, CanvasItem near, int existing, List<string> files)
        {
            if (m == null || _source == null) return;
            double x, y;
            if (near != null) { x = near.Bounds.Right + 16; y = near.Y; }
            else
            {
                var view = _camera.ViewRect;
                x = view.X + (view.Width - m.DefaultWidth) / 2;
                y = view.Y + (view.Height - m.DefaultHeight) / 2;
            }
            double step = 28 * Math.Min(existing, 8);
            x += step; y += step;
            // Inside the view where it fits (a launcher icon near the bottom or right edge).
            var v = _camera.ViewRect;
            double w = m.DefaultWidth, h = m.DefaultHeight + PluginChrome.TitleHeight;
            if (x + w > v.Right - 16) x = Math.Max(v.X + 16, v.Right - 16 - w);
            if (y + h > v.Bottom - 16) y = Math.Max(v.Y + 16, v.Bottom - 16 - h);
            var inst = CreatePluginInstance(m, x, y, files);
            if (inst != null) { BringWindowForward(inst); Invalidate(); }
        }

        // ───────────────────────── Menus ─────────────────────────

        /// <summary>
        /// A plugin's menu (taskbar button, launcher icon): open or a new window, pins, a launcher icon, its windows here.
        /// <paramref name="launcher"/>: the launcher icon it was opened on (Open, Remove).
        /// </summary>
        private void PluginKeyMenu(string key, POINT pt, CanvasItem launcher)
        {
            var windows = WindowsOfKey(key);
            bool available = ManifestForKey(key) != null;
            bool everywhere = _settings.TaskbarPins?.Any(k => PluginKeys.Same(k, key)) == true;
            bool here = _source?.TaskbarPins.Any(k => PluginKeys.Same(k, key)) == true;
            var entries = new List<MenuEntry>();
            if (launcher != null) entries.Add(MenuEntry.Item(CmdKeyOpen, windows.Count == 0 ? "Open" : windows.Count == 1 ? "Go to its window" : "Choose a window…", disabled: !available && windows.Count == 0));
            entries.Add(MenuEntry.Item(CmdKeyNewWindow, "New window", disabled: !available));
            entries.Add(MenuEntry.Separator);
            entries.Add(MenuEntry.Item(CmdKeyPinEverywhere, "Pin to taskbar (every desktop)", everywhere));
            entries.Add(MenuEntry.Item(CmdKeyPinHere, "Pin to taskbar (this desktop)", here, disabled: _source == null));
            if (launcher == null) entries.Add(MenuEntry.Item(CmdKeyMakeLauncher, "Launcher icon on the canvas", disabled: _source == null));
            if (windows.Count > 0)
            {
                entries.Add(MenuEntry.Separator);
                entries.Add(MenuEntry.Item(CmdKeyMinimizeAll, windows.Count == 1 ? (windows[0].Minimized ? "Restore window" : "Minimize window") : "Minimize all windows"));
                entries.Add(MenuEntry.Item(CmdKeyCloseAll, windows.Count == 1 ? "Close window" : $"Close all {windows.Count} windows"));
            }
            if (launcher != null) { entries.Add(MenuEntry.Separator); entries.Add(MenuEntry.Item(CmdLauncherRemove, "Remove launcher icon")); }
            int id = TrackCustomOnlyMenu(_controlWindow.Handle, pt, entries);
            switch (id)
            {
                case CmdKeyOpen: Launch(key, launcher, pt, forceNew: false, fromTaskbar: false); break;
                case CmdKeyNewWindow: Launch(key, launcher, pt, forceNew: true, fromTaskbar: false); break;
                case CmdKeyPinEverywhere: SetPinEverywhere(key, !everywhere); break;
                case CmdKeyPinHere: _source?.SetTaskbarPin(key, !here); StripContentChanged(); break;
                case CmdKeyMakeLauncher: AddLauncherIcon(key, null, null); break;
                case CmdKeyMinimizeAll:
                    if (windows.Count == 1 && windows[0].Minimized) RestoreWindow(windows[0], focus: true);
                    else foreach (var w in windows.Where(w => !w.Minimized)) MinimizeWindow(w);
                    break;
                case CmdKeyCloseAll: foreach (var w in windows) ClosePluginInstance(w); break;
                case CmdLauncherRemove: RemoveLaunchers(new[] { launcher }); break;
            }
        }

        private void SetPinEverywhere(string key, bool pinned)
        {
            var pins = _settings.TaskbarPins = _settings.TaskbarPins ?? new List<string>();
            pins.RemoveAll(k => PluginKeys.Same(k, key));
            if (pinned) pins.Add(key);
            _settings.Save();
            StripContentChanged();
        }

        /// <summary>For the canvas menu's Add group: "Launcher icon ▸", by computer when other computers' plugins are offered.</summary>
        private IEnumerable<MenuEntry> LauncherMenuEntries()
        {
            if (_plugins == null || _source == null) yield break;
            var shown = Enumerable.Range(0, Math.Min(MaxAddPlugin, _plugins.Manifests.Count))
                .Where(i => !(_plugins.Manifests[i].Remote is RemoteOrigin r && !r.Online)).ToList();
            if (shown.Count == 0) yield break;
            var groups = shown.GroupBy(i => (_plugins.Manifests[i].Remote as RemoteOrigin)?.Computer ?? "", StringComparer.OrdinalIgnoreCase).ToList();
            MenuEntry Item(int i) => MenuEntry.Item(CmdAddLauncher + i, MenuEntry.Escape(PlainPluginName(_plugins.Manifests[i])));
            if (groups.Count == 1 && groups[0].Key == "") { yield return MenuEntry.Sub("Launcher icon", shown.Select(Item).ToArray()); yield break; }
            var subs = groups.OrderBy(g => g.Key == "" ? 0 : 1).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                             .Select(g => MenuEntry.Sub(g.Key == "" ? "This computer" : MenuEntry.Escape(g.Key), g.Select(Item).ToArray())).ToArray();
            yield return MenuEntry.Sub("Launcher icon", subs);
        }

        /// <summary>Runs Add ▸ Launcher icon ▸ … at (cx, cy). True if it was one.</summary>
        private bool RunLauncherCommand(int id, double cx, double cy)
        {
            if (_plugins == null || id < CmdAddLauncher || id >= CmdAddLauncher + MaxAddPlugin) return false;
            int i = id - CmdAddLauncher;
            if (i < _plugins.Manifests.Count) AddLauncherIcon(_plugins.Manifests[i].Key, cx, cy);
            return true;
        }

        /// <summary>A launcher icon for a plugin, at a canvas point (null: the middle of the view).</summary>
        private void AddLauncherIcon(string key, double? cx, double? cy)
        {
            if (_source == null || string.IsNullOrEmpty(key)) return;
            var view = _camera.ViewRect;
            var l = LauncherRecord.New(cx ?? view.X + view.Width / 2, cy ?? view.Y + view.Height / 2, key, NameForKey(key));
            var item = _source.AddLauncher(l);
            if (item != null) { _interaction.SelectOnly(item); Log.Info($"Launcher icon for {key} added on {_currentFolder}"); }
            Invalidate();
            NotifySurfaceContent();
        }

        private void RemoveLaunchers(IEnumerable<CanvasItem> launchers)
        {
            int n = 0;
            RecordRemovedLaunchers(launchers.Where(i => _source?.Launchers.Contains(i) == true).Select(i => i.Payload).OfType<LauncherRecord>().ToList()); // #72
            foreach (var item in launchers.ToList())
            {
                var owner = _source?.Launchers.Contains(item) == true ? _source
                          : _v.Portals.Select(p => p.Source).FirstOrDefault(s => s?.Launchers.Contains(item) == true);
                if (owner == null) continue;
                owner.RemoveLauncher(item);
                n++;
            }
            if (n == 0) return;
            Log.Info($"{n} launcher icon(s) removed on {_currentFolder}");
            Invalidate();
            NotifySurfaceContent();
        }

        // ───────────────────────── Launcher icons on the canvas ─────────────────────────

        /// <summary>Double-click, Enter: as a taskbar button would (but never minimizes).</summary>
        private void OpenLauncher(CanvasItem item)
        {
            if (!(item?.Payload is LauncherRecord l)) return;
            NativeMethods.GetCursorPos(out POINT pt);
            Launch(l.Key, item, pt, forceNew: false, fromTaskbar: false);
        }

        private void ShowLauncherMenu(CanvasItem item, POINT pt)
        {
            if (!(item?.Payload is LauncherRecord l)) return;
            PluginKeyMenu(l.Key, pt, item);
            StripContentChanged();
        }

        /// <summary>Icons dropped on a launcher: a new window of it, given their files.</summary>
        private void DropOntoLauncher(CanvasItem launcher, IReadOnlyList<CanvasItem> items)
        {
            if (!(launcher?.Payload is LauncherRecord l)) return;
            var paths = items.Where(i => i.Kind == CanvasItemKind.File && i.Path != null).Select(i => i.Path).ToList();
            if (paths.Count == 0) return;
            NativeMethods.GetCursorPos(out POINT pt);
            Log.Info($"Drop of {paths.Count} item(s) onto the launcher for {l.Key}");
            Launch(l.Key, launcher, pt, forceNew: true, fromTaskbar: false, files: paths);
        }
    }
}
