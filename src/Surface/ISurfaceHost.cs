using System;
using System.Collections.Generic;
using InfiniDesktop.Canvas;

namespace InfiniDesktop.Surface
{
    /// <summary>A button on the per-desktop toolbar (Phase 6 decision C1).</summary>
    internal sealed class ShortcutInfo
    {
        public const string App = "App", Plugin = "Plugin", Portal = "Portal";
        public string Kind;     // App | Plugin | Portal (#30: shows or hides one portal)
        public string Target;   // a path, or a plugin id
        public string Name;     // what the button says
        public bool Missing;    // the file or plugin isn't there any more
        public bool Active;     // #30: a Portal button whose portal is open
    }

    /// <summary>Everything the control surface shows apart from the map: one immutable snapshot per change.</summary>
    internal sealed class SurfaceState
    {
        public bool HasNavigation;   // false in placeholder mode (no folders)
        public string CurrentFolder;
        public IReadOnlyList<(string label, string path)> Breadcrumb = Array.Empty<(string, string)>();
        public bool CanBack, CanForward, CanUp, AtHome;
        public DisplayMode Mode;
        public bool Preview, EdgeDotsNearest, EditZones;
        /// <summary>Phase 18: this desktop snaps icons to its grid (a canvas-menu toggle until now).</summary>
        public bool SnapToGrid;
        public IReadOnlyList<Bookmark> Bookmarks = Array.Empty<Bookmark>();
        /// <summary>#29 (Phase 21): the bookmarks listed on every desktop.</summary>
        public IReadOnlyList<Bookmark> GlobalBookmarks = Array.Empty<Bookmark>();
        public IReadOnlyList<ShortcutInfo> Shortcuts = Array.Empty<ShortcutInfo>();
        /// <summary>Phase 11: this desktop's pan mode.</summary>
        public PanAxis PanAxis;
        public double PageFraction;
        /// <summary>#14: the monitor whose view this is ("Display 2"), or null with a single monitor.</summary>
        public string MonitorLabel;
        /// <summary>Phase 42: every monitor's view ("Display 1 (main)", "Display 2"…) and which one this is, for the display menu.</summary>
        public IReadOnlyList<string> Displays = Array.Empty<string>();
        public int DisplayIndex;
        /// <summary>#14: the main monitor's view (other monitors can have a background of their own).</summary>
        public bool MainMonitor = true;
    }

    /// <summary>Phase 36 (#85): one plugin window in the window lists.</summary>
    internal sealed class WindowInfo
    {
        public string Key;            // "desktop|id" (closed ones: "closed:n")
        public string Name, Title;    // the plugin's name, and what it shows now
        public string Desktop, DesktopLabel;
        public string Monitor;        // the display it's on, with several (null with one, or when not shown)
        public bool Shown;            // on a desktop shown now (else: as it was last saved)
        public bool Minimized, Maximized, Pinned, Focused, Running, Stopped, Remote;
        public bool Frameless; // Phase 39
        public double? Cpu;           // its program's share of the CPU (percent), while running here
        public int SharedBy = 1;      // windows its program serves (the cost is the program's)
        public string IconPath;
        public bool Closed;           // closed this run: can be opened again as it was
        public int ClosedIndex;
        public DateTime ClosedAt;
    }

    /// <summary>
    /// What the control surface (design doc §8, Phase 6) needs from the app: state to show and commands to run. Implemented
    /// by AppController; everything is UI-thread only.
    /// </summary>
    internal interface ISurfaceHost
    {
        SurfaceState State { get; }
        /// <summary>The camera's view of the current desktop, canvas units.</summary>
        CanvasRect View { get; }
        MapSnapshot TakeMapSnapshot();
        /// <summary>Phase 42: the surface follows another monitor's view (index into <see cref="SurfaceState.Displays"/>).</summary>
        void ShowDisplay(int index);

        // Phase 40: moving things with the map (middle button, or a held finger). See AppController.MapDrag.
        bool MapPickUp(double cx, double cy, double slop);
        void MapCarryTo(double cx, double cy);
        void MapDrop(double cx, double cy);
        void MapCancel();
        bool MapCarrying { get; }
        List<(CanvasItem item, CanvasRect from, CanvasRect to)> MapCarried();
        /// <summary>A carried window's last frame (null for anything else), and an icon's dot colour.</summary>
        System.Windows.Media.Drawing MapPicture(CanvasItem item);
        uint MapDotColor(CanvasItem item);
        event Action MapDragChanged;
        /// <summary>The current desktop's bookmarks, and the global ones pointing at it (cheap: the map reads it every frame,
        /// unlike <see cref="State"/>).</summary>
        IReadOnlyList<Bookmark> Bookmarks { get; }

        /// <summary>Navigation, display mode, edit mode, bookmarks or toolbar buttons changed.</summary>
        event Action StateChanged;
        /// <summary>The camera moved (at most once per frame).</summary>
        event Action ViewChanged;
        /// <summary>The desktop's content changed (icons, zones, plugins): the map needs a new snapshot.</summary>
        event Action ContentChanged;

        void GoHome();
        void GoHistory(int direction);
        void GoUp();
        void Navigate(string path);
        IReadOnlyList<string> TopLevel { get; }
        IReadOnlyList<string> Subfolders(string folder);
        string Label(string path);
        /// <summary>Moves a top-level entry (not Home) to a new position in the stack (D4).</summary>
        void MoveTopLevel(string path, int newIndex);

        void SetDisplayMode(DisplayMode mode);
        void SetPreview(bool on);
        void SetEdgeDotsNearest(bool on);
        void SetEditZones(bool on);
        /// <summary>Phase 18: this desktop's snap to grid (turning it on lines the icons up, as the menu does).</summary>
        void SetSnapToGrid(bool on);

        /// <summary>Moves the camera's top-left to (x, y): instantly (live map dragging) or with the fast eased glide.</summary>
        void PanTo(double x, double y, bool animate);
        /// <summary>A live map drag ended: a paged desktop settles on the nearest page (Phase 11).</summary>
        void PanEnded();

        /// <summary>Saves a bookmark: the given canvas rectangle (drawn on the map), or the current view.</summary>
        void AddBookmark(CanvasRect? rect);
        void RenameBookmark(Bookmark bookmark, string name);
        void DeleteBookmark(Bookmark bookmark);
        /// <summary>Glides there; a global bookmark of another desktop opens that desktop at its view.</summary>
        void GoToBookmark(Bookmark bookmark);
        /// <summary>#29: listed on every desktop, or (only from its own desktop) back to being this desktop's.</summary>
        void SetBookmarkGlobal(Bookmark bookmark, bool global);
        /// <summary>#29: a global bookmark can go back to being its desktop's own only while that desktop is shown.</summary>
        bool CanMakeLocal(Bookmark bookmark);

        void AddShortcut(string path);
        void AddPluginShortcut(string pluginId);
        void RemoveShortcut(int index);
        void MoveShortcut(int index, int newIndex);
        void RunShortcut(int index);
        IReadOnlyList<(string id, string name)> AvailablePlugins { get; }

        AppSettings Settings { get; }
        /// <summary>The settings page changed a value in <see cref="Settings"/> (parallax, fisheye focus…): apply and save.</summary>
        void SettingsEdited();
        bool? ExplorerIconsVisible { get; }
        void SetExplorerIconsVisible(bool visible);
        /// <summary>0.5: the card of the first start.</summary>
        void ShowWelcome();
        /// <summary>0.5: opens the window that removes what InfiniDesktop left on this computer.</summary>
        void RemoveTraces();
        /// <summary>Changes the show/hide hotkey (F1). False, with a reason, if it can't be registered (the old one is kept).</summary>
        bool SetSurfaceHotkey(string text, out string error);
        /// <summary>False: another program has it.</summary>
        bool SurfaceHotkeyWorks { get; }
        /// <summary>Plugins the user allowed to run (settings page), and taking an approval back.</summary>
        IReadOnlyList<(string id, string name)> ApprovedPlugins { get; }
        void RevokePlugin(string id);
        /// <summary>The surface was shown, hidden or moved: the canvas breadcrumb may need to appear or hide (A4).</summary>
        void SurfacePlacementChanged();

        /// <summary>Phase 8: the background editor, for this desktop or for the default of all desktops.</summary>
        void EditBackground(bool global);
        /// <summary>#14: the background editor for this monitor's own background (not the main monitor).</summary>
        void EditMonitorBackground();
        /// <summary>#14: other monitors' views of the same desktop (drawn on the map too).</summary>
        IReadOnlyList<(CanvasRect view, string label)> OtherViews { get; }
        /// <summary>#49: where other computers look on this (synced) desktop, from their view files; drawn on the map too.</summary>
        IReadOnlyList<(CanvasRect view, string label)> OtherComputers { get; }
        bool ShowOtherComputersViews { get; }
        void SetShowOtherComputersViews(bool on);

        /// <summary>Phase 11: this desktop's pan mode (page fraction 0 = not paged).</summary>
        void SetPanMode(PanAxis axis, double pageFraction);
        /// <summary>Picks one of <see cref="PanPolicy.ModeNames"/>, keeping the page size if the desktop is already paged.</summary>
        void SetPanModeIndex(int index);

        // ── #5 (Phase 14): where the canvas lives ──
        Shell.CanvasWindowMode WindowMode { get; }
        /// <summary>False when the app runs as the --windowed debug popup.</summary>
        bool WindowModesAvailable { get; }
        void SetWindowMode(Shell.CanvasWindowMode mode);
        /// <summary>Phase 24, 44: the monitors, whether each has a canvas and whether that can change, and leaving one to Windows' own desktop.</summary>
        IReadOnlyList<(string name, string label, bool canvas, bool canChange)> CanvasMonitors { get; }
        bool HasCanvas(MonitorInfo monitor);
        void SetMonitorIgnored(string name, bool ignored);
        /// <summary>Phase 44: our taskbar's edge on each monitor with a canvas (by <see cref="ShowDisplay"/>'s index).</summary>
        IReadOnlyList<(string label, Rendering.TaskbarSide side)> TaskbarEdges { get; }
        void SetTaskbarEdge(int index, Rendering.TaskbarSide side);

        // ── Phase 12: plugins from other computers ──
        bool AcceptingRemotePlugins { get; }
        bool RemoteListening { get; }
        string RemoteError { get; }
        IReadOnlyList<(string address, string name, bool online)> AllowedComputers { get; }
        void SetAcceptRemotePlugins(bool on);
        bool SetRemotePort(int port, out string error);
        void RemoveAllowedComputer(string address);

        // ── Phase 7: virtual desktops (E1) ──
        bool IsVirtual(string path);
        /// <summary>Asks for a name and makes a top-level virtual desktop.</summary>
        void NewVirtualDesktop();
        void AddToVirtual(string vpath, IReadOnlyList<string> paths);
        void OpenRules(string vpath);
        void RenameVirtual(string vpath);
        void DeleteVirtual(string vpath);

        // ── Phase 17: pinned folders, adding to virtual desktops ──
        bool IsPinned(string path);
        /// <summary>Windows' folder picker, then the folder is pinned to the stack.</summary>
        void PinPickedFolder();
        void UnpinFolder(string path);
        void AddFilesToVirtual(string vpath);
        void AddFolderToVirtual(string vpath);
        bool IsInSendTo(string vpath);
        void ToggleSendTo(string vpath);

        // ── Phase 36 (#85): the Windows tab ──
        /// <summary>Every plugin window: on the desktops shown now, on the others (as last saved), and recently closed ones.</summary>
        IReadOnlyList<WindowInfo> Windows { get; }
        /// <summary>A window was opened, closed, minimized, retitled, or moved to another desktop.</summary>
        event Action WindowsChanged;
        /// <summary>Flies to it (opening its desktop if needed), opens it if minimized, gives it the keyboard.</summary>
        void ShowWindow(string key);
        /// <summary>Minimizes it, or shows it if it's minimized.</summary>
        void MinimizeWindow(string key);
        void CloseWindow(string key);
        /// <summary>Phase 39: frameless on or off.</summary>
        void ToggleFrameless(string key);
        void ReopenWindow(int closedIndex);
    }
}
