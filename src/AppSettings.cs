using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace InfiniDesktop
{
    /// <summary>How the current desktop is shown (design doc §6.6/§6.7: three display modes).</summary>
    internal enum DisplayMode
    {
        /// <summary>Plain 1:1 panning.</summary>
        Normal,
        /// <summary>1:1 panning plus a dot at the screen edge for every icon outside the view (§6.6).</summary>
        EdgeDots,
        /// <summary>The whole canvas at once: 1:1 in a central focus region, compressed toward the edges (§6.7).</summary>
        Fisheye,
    }

    /// <summary>Phase 44: which of the canvas's windows get a button on Windows' own taskbar.</summary>
    internal enum TaskbarButtonMode { Off, Shown, All }

    /// <summary>
    /// App-wide display preferences (Phase 4 draft), in <c>%LOCALAPPDATA%\InfiniDesktop\settings.json</c>. Per-desktop
    /// things live in each folder's layout file instead. Unknown or unreadable values fall back to defaults.
    /// </summary>
    [DataContract]
    internal sealed class AppSettings
    {
        /// <summary>Show the next desktop as a blurred, parallax-scrolling layer behind this one (§6).</summary>
        [DataMember(Order = 0)] public bool BackgroundPreview;
        /// <summary>How fast the preview layer moves relative to the desktop (0 = fixed, 1 = in lockstep).</summary>
        [DataMember(Order = 1)] public double ParallaxFactor = 0.5;
        [DataMember(Order = 2)] public string DisplayMode = nameof(InfiniDesktop.DisplayMode.Normal);
        /// <summary>Fisheye: the share of the screen (per axis) shown at true 1:1 scale.</summary>
        [DataMember(Order = 3)] public double FisheyeFocus = 0.8;
        /// <summary>Edge dots sit at the nearest edge point (level with their icon) instead of in the icon's direction from the center.</summary>
        [DataMember(Order = 4)] public bool EdgeDotsNearest;

        // ── Phase 6: control surface (docs/phase6-control-surface-decisions.md) ──
        /// <summary>The control surface is open (F1: toggled by the hotkey or the tray).</summary>
        [DataMember(Order = 5)] public bool SurfaceVisible;
        /// <summary>Where the surface goes, remembered per monitor arrangement (A2).</summary>
        [DataMember(Order = 6)] public List<SurfacePlacement> SurfacePlacements = new List<SurfacePlacement>();
        /// <summary>Global show/hide hotkey (F1), e.g. "Win+Alt+Space". Empty = none.</summary>
        [DataMember(Order = 7)] public string SurfaceHotkey = DefaultHotkey;
        /// <summary>Minimap extent (D2): "Content" or "WholeCanvas".</summary>
        [DataMember(Order = 8)] public string MapExtent = "Content";
        /// <summary>The small map in the canvas corner (F2) is open.</summary>
        [DataMember(Order = 9)] public bool CornerMap;
        /// <summary>Order of the top-level stack after Home (D4), as paths; entries not listed follow in their default order.</summary>
        [DataMember(Order = 10)] public List<string> TopLevelOrder = new List<string>();

        public const string DefaultHotkey = "Win+Alt+Space";

        /// <summary>Phase 7 C4: the global "New files" virtual desktop was made (once; deleting it is the user's choice).</summary>
        [DataMember(Order = 11)] public bool NewFilesDesktopCreated;

        /// <summary>Phase 8 B7: the background of every desktop that has none of its own (null = the plain default colour).</summary>
        [DataMember(Order = 12, EmitDefaultValue = false)] public Backgrounds.BackgroundRecord DefaultBackground;
        /// <summary>Phase 8 B5b: the grid's visibility, 0 = off … 1 = as it always looked.</summary>
        [DataMember(Order = 13)] public double GridOpacity = 1;
        /// <summary>Backlog #41: strength of the dark glow behind icon labels (0 = the old 1-pixel shadow … 1).</summary>
        [DataMember(Order = 14)] public double LabelGlow = 0.5;
        /// <summary>Backlog #22: the wheel over empty canvas cycles the top-level stack instead of sibling folders.</summary>
        [DataMember(Order = 15)] public bool WheelCyclesStack;
        /// <summary>Backlog #7: the next-desktop preview's look: visibility (0.05..1), blur (0 sharp..1) and size (0.5..1).</summary>
        [DataMember(Order = 16)] public double PreviewOpacity = Navigation.DesktopTransition.IncomingStartOpacity;
        [DataMember(Order = 17)] public double PreviewBlur = Navigation.BackgroundPreview.DefaultBlur;
        [DataMember(Order = 18)] public double PreviewScale = Navigation.DesktopTransition.IncomingStartScaleForward;
        /// <summary>Backlog #10: after <see cref="IdleHomeMinutes"/> without any input, go back to Home.</summary>
        [DataMember(Order = 19)] public bool IdleHome;
        [DataMember(Order = 20)] public double IdleHomeMinutes = 5;
        /// <summary>Backlog #9: Delete on the canvas waits for a countdown that can be cancelled.</summary>
        [DataMember(Order = 21)] public bool DeleteCountdown = true;
        /// <summary>Fisheye: a border icon keeps its label while drawn at least this share of its true size (0 = always, 1 = never).</summary>
        [DataMember(Order = 22)] public double FisheyeLabelMinScale = 0.5;
        /// <summary>Phase 12: listen for InfiniDesktop Agents on other computers (off by default), on this port, and only
        /// accept the computers on this list (by IP address).</summary>
        [DataMember(Order = 23)] public bool AcceptRemotePlugins;
        [DataMember(Order = 24)] public int RemotePort = PluginSdk.AgentProtocol.DefaultPort;
        [DataMember(Order = 25)] public List<Plugins.AllowedComputer> AllowedComputers = new List<Plugins.AllowedComputer>();
        /// <summary>#8 (Phase 14): <see cref="DefaultBackground"/>'s anchor was moved off the old 20,000 square once.</summary>
        [DataMember(Order = 26)] public bool DefaultBackgroundReshaped;
        /// <summary>#5 (Phase 14): where the canvas lives (<see cref="Shell.CanvasWindowMode"/>), and in a window, where that
        /// window is (screen pixels, with its frame) and whether it is maximized without a frame.</summary>
        [DataMember(Order = 27)] public string WindowMode = nameof(Shell.CanvasWindowMode.Desktop);
        [DataMember(Order = 28, EmitDefaultValue = false)] public int[] WindowBounds;
        [DataMember(Order = 29)] public bool WindowBorderless;
        /// <summary>#14/15 (Phase 14): the other monitors' views. The main monitor's are the settings above.</summary>
        [DataMember(Order = 30)] public List<MonitorRecord> MonitorViews = new List<MonitorRecord>();
        /// <summary>Phase 17: real folders pinned to the top-level stack (after the drives and virtual desktops).</summary>
        [DataMember(Order = 31)] public List<string> PinnedFolders = new List<string>();
        /// <summary>Phase 17: the Explorer Send to shortcuts InfiniDesktop made for virtual desktops (only these are ever removed).</summary>
        [DataMember(Order = 32)] public List<string> SendToMade = new List<string>();
        /// <summary>#29 (Phase 21): bookmarks listed on every desktop, each pointing at a view of one desktop. This computer's.</summary>
        [DataMember(Order = 33)] public List<GlobalBookmarkRecord> GlobalBookmarks = new List<GlobalBookmarkRecord>();
        /// <summary>#2 (Phase 21): the width of the desktops list beside the control surface's map (DIPs; 0 = hidden).</summary>
        [DataMember(Order = 34)] public double MapListWidth = DefaultMapListWidth;
        /// <summary>Phase 24: monitors (Windows' device names, e.g. \\.\DISPLAY3) InfiniDesktop leaves alone: no canvas there
        /// (a virtual display holding windows shown live on the canvas). Phase 44: the main monitor can be one too; one canvas always stays.</summary>
        [DataMember(Order = 35)] public List<string> IgnoredMonitors = new List<string>();
        /// <summary>#49 (Phase 26): the maps don't show where other computers look on a synced desktop (shown by default).</summary>
        [DataMember(Order = 36, EmitDefaultValue = false)] public bool HideOtherComputersViews;
        /// <summary>Phase 28: how the boxes on the maps look (hand-edited; docs/settings-file.md).</summary>
        [DataMember(Order = 37)] public MapLook MapLook = new MapLook();
        /// <summary>#63 (Phase 29): how the canvas reaches the screen: "Auto" (a swap chain, except over Remote Desktop or before
        /// Windows 8.1), "SwapChain" or "WPF" (WPF's D3DImage, the path before Phase 29). Hand-edited; docs/settings-file.md.</summary>
        [DataMember(Order = 38)] public string Renderer = "Auto";
        /// <summary>#84 (Phase 33): show files whose names start with a dot (.chatindex.json, .gitignore). Hand-edited; docs/settings-file.md.</summary>
        [DataMember(Order = 39)] public bool ShowDotFiles;
        /// <summary>Phase 35: a folder to watch for new packages (InfiniDesktop*.zip), besides Downloads and the Desktop. Hand-edited; docs/settings-file.md.</summary>
        [DataMember(Order = 40)] public string UpdateFolder = "";
        /// <summary>Phase 36 (#85): the window strip that slides up at the bottom edge of the canvas. Hand-edited; docs/settings-file.md.</summary>
        [DataMember(Order = 41)] public bool WindowStrip = true;
        /// <summary>Phase 36: diagnostics for the one-frame flicker. CopyChangesOnly: copy only what changed to the screen
        /// (Phase 35); PauseWhenCovered: stop drawing a covered monitor (#77). Hand-edited; docs/settings-file.md.</summary>
        [DataMember(Order = 42)] public bool CopyChangesOnly = true;
        [DataMember(Order = 43)] public bool PauseWhenCovered = true;
        /// <summary>Phase 37: the taskbar's edge, "Bottom", "Left", "Right" or "Off" (null: from WindowStrip, Phase 36's switch), and
        /// whether it hides until the pointer rests at that edge. Settings tab.</summary>
        [DataMember(Order = 44, EmitDefaultValue = false)] public string TaskbarPosition;
        [DataMember(Order = 45)] public bool TaskbarAutoHide = true;
        /// <summary>Phase 37: plugins pinned to the taskbar on every desktop (Canvas.PluginKeys), in order.</summary>
        [DataMember(Order = 46)] public List<string> TaskbarPins = new List<string>();
        /// <summary>Phase 40 (#76): a small watcher (this program in --watch mode) starts it again after a crash or a freeze.
        /// FrozenSeconds: how long the canvas may stop answering before it counts as frozen (0: never). Hand-edited.</summary>
        [DataMember(Order = 47)] public bool RestartAfterCrash = true;
        [DataMember(Order = 48)] public int FrozenSeconds = 20;
        /// <summary>Phase 40 (#76): start with Windows (an entry in the user's Run key). Settings tab; off by default.</summary>
        [DataMember(Order = 49)] public bool StartAtLogin;
        /// <summary>Phase 40 (#73): layout history: dated copies of each layout, at most one a day, this many kept (0: none). Hand-edited.</summary>
        [DataMember(Order = 50)] public int LayoutHistoryDays = 7;
        /// <summary>Phase 42: how round the control surface's buttons are, in DIPs (0 square … 16). Settings tab.</summary>
        [DataMember(Order = 51)] public double SurfaceCornerRadius = DefaultSurfaceCornerRadius;
        /// <summary>Phase 42: "Closed X. To open it again…" when a plugin window is closed. Settings tab.</summary>
        [DataMember(Order = 52)] public bool NoticeWhenWindowClosed = true;
        /// <summary>Phase 42: the hints panel (what the mouse and keys do where the pointer is). Settings tab, or its ✕.</summary>
        [DataMember(Order = 53)] public bool ShowHints = true;
        /// <summary>Phase 43: an outline around the active window when it has no permanent title bar (bar on hover, or
        /// frameless). Windows with a title bar show they're active by their blue bar only. Settings ▸ Plugins.</summary>
        [DataMember(Order = 54)] public bool OutlineActiveWindow;
        /// <summary>Phase 44: the main monitor's own taskbar edge (null: none of ours there while Windows' taskbar has buttons
        /// for the canvas's windows and another monitor has a canvas; else as <see cref="TaskbarSide"/>). Settings tab.</summary>
        [DataMember(Order = 55, EmitDefaultValue = false)] public string MainTaskbarPosition;
        /// <summary>Phase 44: buttons on Windows' own taskbar for the canvas's windows: "Shown" (those on the desktops the
        /// monitors show), "All" (every desktop's) or "Off". Settings tab.</summary>
        [DataMember(Order = 56)] public string TaskbarButtons = nameof(TaskbarButtonMode.Shown);
        /// <summary>Phase 44: such a button minimizes the programs that cover the window it goes to. Settings tab.</summary>
        [DataMember(Order = 57)] public bool TaskbarButtonsUncover = true;

        /// <summary>0.5: computers on the allowed list may send files here (into Downloads). Off for a new installation; a
        /// settings file from before this setting keeps what it had (on).</summary>
        [DataMember(Order = 58)] public bool AcceptFilesFromComputers;
        /// <summary>0.5: the Desktop also shows the Public Desktop's icons, as Windows' does. Settings ▸ Desktops.</summary>
        [DataMember(Order = 59)] public bool ShowPublicDesktop = true;
        /// <summary>0.5: the welcome card is up (from the first start until it's closed).</summary>
        [DataMember(Order = 60, EmitDefaultValue = false)] public bool ShowWelcome;

        public TaskbarButtonMode TaskbarButtonMode
        {
            get => Enum.TryParse(TaskbarButtons, true, out TaskbarButtonMode m) && Enum.IsDefined(typeof(TaskbarButtonMode), m) ? m : TaskbarButtonMode.Shown;
            set => TaskbarButtons = value.ToString();
        }

        /// <summary>Phase 44: our taskbar's edge on one monitor: its own choice, or the default for it.</summary>
        /// <param name="monitor">The monitor's record; null for the main monitor.</param>
        /// <param name="otherCanvas">Another monitor has a canvas (and so can have our taskbar).</param>
        public Rendering.TaskbarSide TaskbarSideOn(MonitorRecord monitor, bool otherCanvas)
        {
            if (ParseSide(monitor != null ? monitor.TaskbarPosition : MainTaskbarPosition) is Rendering.TaskbarSide own) return own;
            return monitor == null && otherCanvas && TaskbarButtonMode != TaskbarButtonMode.Off ? Rendering.TaskbarSide.Off : TaskbarSide;
        }

        /// <summary>Chooses it. With one canvas only, the choice is also the default for monitors that come later.</summary>
        public void SetTaskbarSideOn(MonitorRecord monitor, bool otherCanvas, Rendering.TaskbarSide side)
        {
            if (monitor != null) { monitor.TaskbarPosition = side.ToString(); return; }
            if (!otherCanvas) TaskbarSide = side;
            if (otherCanvas || MainTaskbarPosition != null) MainTaskbarPosition = side.ToString();
        }

        internal static Rendering.TaskbarSide? ParseSide(string text) =>
            Enum.TryParse(text, true, out Rendering.TaskbarSide s) && Enum.IsDefined(typeof(Rendering.TaskbarSide), s) ? s : (Rendering.TaskbarSide?)null;

        public Rendering.TaskbarSide TaskbarSide
        {
            get => ParseSide(TaskbarPosition) ?? (WindowStrip ? Rendering.TaskbarSide.Bottom : Rendering.TaskbarSide.Off);
            set { TaskbarPosition = value.ToString(); WindowStrip = value != Rendering.TaskbarSide.Off; }
        }

        public const double DefaultMapListWidth = 150;
        public const double DefaultSurfaceCornerRadius = 4, MaxSurfaceCornerRadius = 16;

        public DisplayMode Mode
        {
            // TryParse alone accepts numbers ("7") and flag lists: only names of real modes count.
            get => Enum.TryParse(DisplayMode, out DisplayMode m) && Enum.IsDefined(typeof(DisplayMode), m) ? m : InfiniDesktop.DisplayMode.Normal;
            set => DisplayMode = value.ToString();
        }

        /// <summary>Settings only changed by hand in the file (docs/settings-file.md): written out at start-up if missing.</summary>
        private static readonly string[] HandEdited = { "MapLook", "Renderer", "ShowDotFiles", "UpdateFolder", "CopyChangesOnly", "PauseWhenCovered", "FrozenSeconds", "LayoutHistoryDays" };

        /// <summary>Test switch: INFINI_SETTINGS=path uses another settings file (e.g. one that isn't there: a first start).</summary>
        public static string PathOnDisk = Environment.GetEnvironmentVariable("INFINI_SETTINGS") is string other && other.Length > 0 ? other :
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "settings.json");

        /// <summary>
        /// Phase 32: the file was there but couldn't be opened (locked, no permission). These are stand-in defaults, and
        /// saving them would wipe the real settings, so <see cref="Save"/> does nothing for this run.
        /// </summary>
        [IgnoreDataMember] public bool ReadFailed { get; private set; }

        /// <summary>0.5: there was no settings file: InfiniDesktop hasn't run for this user before.</summary>
        [IgnoreDataMember] public bool FirstStart { get; private set; }

        /// <summary>
        /// 0.5: a first start changes nothing about the desktop: the canvas opens in a window on the main monitor, and the
        /// other monitors have none until they're turned on.
        /// </summary>
        public void StartInAWindow(IEnumerable<string> otherMonitors)
        {
            WindowMode = nameof(Shell.CanvasWindowMode.Window);
            ShowWelcome = true;
            IgnoredMonitors = otherMonitors.Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        }

        /// <summary>0.5: a settings file's contents, without writing anything (null: there's no such file). Throws if it can't be read.</summary>
        public static AppSettings Read(string path) => File.Exists(path) ? Parse(JsonFiles.ReadAllBytes(path)) : null;

        private static AppSettings Parse(byte[] bytes)
        {
            using (var ms = new MemoryStream(bytes))
            {
                JsonFiles.RequireComplete(ms);
                return (((AppSettings)Serializer().ReadObject(ms)) ?? throw new SerializationException("the file holds no settings")).Sanitized();
            }
        }

        public static AppSettings Load()
        {
            if (!File.Exists(PathOnDisk)) return new AppSettings { FirstStart = true };
            byte[] bytes;
            try
            {
                using (var stream = JsonFiles.OpenRead(PathOnDisk)) // tries again for a moment while it's locked
                using (var ms = new MemoryStream()) { stream.CopyTo(ms); bytes = ms.ToArray(); }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Info($"The settings file can't be opened ({ex.Message}); using defaults for this run, and not saving over it");
                Notices.Post("Your settings couldn't be opened (another program has the file). Default settings are used until InfiniDesktop restarts, and nothing is saved over yours."); // #75
                return new AppSettings { ReadFailed = true };
            }
            try
            {
                AppSettings s = Parse(bytes);
                // Phase 28: hand-edited settings show up in the file at once (written with their defaults).
                string text = Encoding.UTF8.GetString(bytes);
                if (HandEdited.Any(key => !text.Contains("\"" + key + "\""))) s.Save();
                return s;
            }
            catch (Exception ex) when (ex is SerializationException || ex is System.Xml.XmlException || ex is FormatException || ex is InvalidCastException)
            {
                // A slip while editing it by hand, or a file cut short: keep it aside (the next save would replace it).
                string kept = JsonFiles.KeepAside(PathOnDisk, "bad");
                Log.Info($"The settings file can't be understood ({ex.Message}); kept as {kept ?? "(no copy could be made)"}, using defaults");
                Notices.Post($"Your settings file was damaged, so default settings are used. The damaged file is kept as {(kept == null ? "(no copy could be made)" : System.IO.Path.GetFileName(kept))}."); // #75
                return new AppSettings();
            }
        }

        public void Save()
        {
            if (ReadFailed) return;
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathOnDisk));
                using (var ms = new MemoryStream())
                {
                    using (var writer = JsonReaderWriterFactory.CreateJsonWriter(ms, Encoding.UTF8, ownsStream: false, indent: true))
                        Serializer().WriteObject(writer, this);
                    JsonFiles.WriteAtomically(PathOnDisk, ms.ToArray()); // temp file, then replace: a crash can't cut it short
                }
            }
            catch (Exception ex) { Log.Info("Saving settings failed: " + ex.Message); }
        }

        /// <summary>Clamps hand-edited values into ranges the renderer can handle.</summary>
        internal AppSettings Sanitized()
        {
            if (double.IsNaN(ParallaxFactor)) ParallaxFactor = 0.5;
            ParallaxFactor = Math.Max(0, Math.Min(1, ParallaxFactor));
            if (double.IsNaN(FisheyeFocus)) FisheyeFocus = 0.8;
            FisheyeFocus = Math.Max(0.3, Math.Min(0.95, FisheyeFocus));
            DisplayMode = Mode.ToString();
            SurfacePlacements = SurfacePlacements ?? new List<SurfacePlacement>();
            SurfacePlacements.RemoveAll(p => p == null || string.IsNullOrEmpty(p.Arrangement));
            TopLevelOrder = TopLevelOrder ?? new List<string>();
            TopLevelOrder.RemoveAll(string.IsNullOrEmpty);
            PinnedFolders = (PinnedFolders ?? new List<string>()).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            SendToMade = (SendToMade ?? new List<string>()).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            GlobalBookmarks = (GlobalBookmarks ?? new List<GlobalBookmarkRecord>()).Where(b => b != null && b.Valid).ToList();
            MapListWidth = double.IsNaN(MapListWidth) ? DefaultMapListWidth : Math.Max(0, Math.Min(600, MapListWidth));
            TaskbarButtons = TaskbarButtonMode.ToString(); // Phase 44
            MainTaskbarPosition = ParseSide(MainTaskbarPosition)?.ToString();
            IgnoredMonitors = (IgnoredMonitors ?? new List<string>()).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (SurfaceHotkey == null) SurfaceHotkey = DefaultHotkey;
            if (MapExtent != "WholeCanvas") MapExtent = "Content";
            DefaultBackground = DefaultBackground?.Sanitized();
            GridOpacity = double.IsNaN(GridOpacity) ? 1 : Math.Max(0, Math.Min(1, GridOpacity));
            LabelGlow = double.IsNaN(LabelGlow) ? 0.5 : Math.Max(0, Math.Min(1, LabelGlow));
            PreviewOpacity = double.IsNaN(PreviewOpacity) ? Navigation.DesktopTransition.IncomingStartOpacity : Math.Max(0.05, Math.Min(1, PreviewOpacity));
            PreviewBlur = double.IsNaN(PreviewBlur) ? Navigation.BackgroundPreview.DefaultBlur : Math.Max(0, Math.Min(1, PreviewBlur));
            PreviewScale = double.IsNaN(PreviewScale) ? Navigation.DesktopTransition.IncomingStartScaleForward : Math.Max(0.5, Math.Min(1, PreviewScale));
            IdleHomeMinutes = double.IsNaN(IdleHomeMinutes) ? 5 : Math.Round(Math.Max(1, Math.Min(120, IdleHomeMinutes)));
            FisheyeLabelMinScale = double.IsNaN(FisheyeLabelMinScale) ? 0.5 : Math.Max(0, Math.Min(1, FisheyeLabelMinScale));
            if (RemotePort < 1024 || RemotePort > 65535) RemotePort = PluginSdk.AgentProtocol.DefaultPort;
            AllowedComputers = AllowedComputers ?? new List<Plugins.AllowedComputer>();
            AllowedComputers.RemoveAll(c => c == null || string.IsNullOrWhiteSpace(c.Address));
            WindowMode = Shell.CanvasWindowModes.Parse(WindowMode).ToString();
            MonitorViews = MonitorViews ?? new List<MonitorRecord>();
            MonitorViews.RemoveAll(m => m == null || string.IsNullOrEmpty(m.Monitor));
            foreach (var m in MonitorViews) m.Sanitize();
            if (WindowBounds != null && (WindowBounds.Length != 4 || WindowBounds[2] < 200 || WindowBounds[3] < 150)) WindowBounds = null;
            MapLook = (MapLook ?? new MapLook()).Sanitize();
            UpdateFolder = UpdateFolder?.Trim() ?? "";
            FrozenSeconds = FrozenSeconds <= 0 ? 0 : Math.Max(10, Math.Min(600, FrozenSeconds));
            LayoutHistoryDays = Math.Max(0, Math.Min(60, LayoutHistoryDays));
            SurfaceCornerRadius = double.IsNaN(SurfaceCornerRadius) ? DefaultSurfaceCornerRadius : Math.Max(0, Math.Min(MaxSurfaceCornerRadius, SurfaceCornerRadius)); // Phase 42
            Renderer = string.Equals(Renderer, "SwapChain", StringComparison.OrdinalIgnoreCase) ? "SwapChain" : string.Equals(Renderer, "WPF", StringComparison.OrdinalIgnoreCase) ? "WPF" : "Auto";
            return this;
        }

        private static DataContractJsonSerializer Serializer() => new DataContractJsonSerializer(typeof(AppSettings));

        [OnDeserializing]
        private void OnDeserializing(StreamingContext _)
        {
            // DataContract deserialization skips constructors and field initializers: restore the defaults for absent members.
            ParallaxFactor = 0.5;
            DisplayMode = nameof(InfiniDesktop.DisplayMode.Normal);
            FisheyeFocus = 0.8;
            SurfacePlacements = new List<SurfacePlacement>();
            SurfaceHotkey = DefaultHotkey;
            MapExtent = "Content";
            PinnedFolders = new List<string>();
            SendToMade = new List<string>();
            GlobalBookmarks = new List<GlobalBookmarkRecord>();
            MapListWidth = DefaultMapListWidth;
            ShowPublicDesktop = true; // 0.5
            WindowStrip = true; CopyChangesOnly = true; PauseWhenCovered = true; // Phase 36
            TaskbarAutoHide = true; TaskbarPins = new List<string>(); // Phase 37
            RestartAfterCrash = true; FrozenSeconds = 20; LayoutHistoryDays = 7; // Phase 40
            SurfaceCornerRadius = DefaultSurfaceCornerRadius; NoticeWhenWindowClosed = true; ShowHints = true; // Phase 42
            OutlineActiveWindow = false; // Phase 43
            TaskbarButtons = nameof(TaskbarButtonMode.Shown); TaskbarButtonsUncover = true; // Phase 44
            AcceptFilesFromComputers = true; // 0.5: as it was before the setting
            IgnoredMonitors = new List<string>();
            TopLevelOrder = new List<string>();
            GridOpacity = 1;
            LabelGlow = 0.5;
            PreviewOpacity = Navigation.DesktopTransition.IncomingStartOpacity;
            PreviewBlur = Navigation.BackgroundPreview.DefaultBlur;
            PreviewScale = Navigation.DesktopTransition.IncomingStartScaleForward;
            IdleHomeMinutes = 5;
            DeleteCountdown = true;
            FisheyeLabelMinScale = 0.5;
            WindowMode = nameof(Shell.CanvasWindowMode.Desktop);
            MonitorViews = new List<MonitorRecord>();
            RemotePort = PluginSdk.AgentProtocol.DefaultPort;
            AllowedComputers = new List<Plugins.AllowedComputer>();
        }
    }

    /// <summary>#29 (Phase 21): a bookmark listed on every desktop: a view (canvas rectangle) of <see cref="Desktop"/>.</summary>
    [DataContract]
    internal sealed class GlobalBookmarkRecord
    {
        [DataMember(Order = 0)] public string Name;
        [DataMember(Order = 1)] public string Desktop;
        [DataMember(Order = 2)] public double X;
        [DataMember(Order = 3)] public double Y;
        [DataMember(Order = 4)] public double Width;
        [DataMember(Order = 5)] public double Height;

        internal bool Valid => !string.IsNullOrWhiteSpace(Desktop) && Width > 0 && Height > 0 && !double.IsNaN(X + Y + Width + Height) && !double.IsInfinity(X + Y + Width + Height);
    }

    /// <summary>How the control surface is placed (Phase 6 decision A2).</summary>
    internal enum SurfaceMode
    {
        /// <summary>An ordinary movable, resizable window.</summary>
        Floating,
        /// <summary>A strip on one monitor edge that reserves screen space, like the taskbar (an AppBar).</summary>
        Docked,
        /// <summary>Covers a whole monitor.</summary>
        FullMonitor,
    }

    /// <summary>
    /// The surface's placement for one monitor arrangement (<see cref="Arrangement"/> = the monitors' bounds, see
    /// Surface.Monitors.Arrangement). Rectangles are in physical pixels; the docked thickness is in DIPs.
    /// </summary>
    [DataContract]
    internal sealed class SurfacePlacement
    {
        [DataMember(Order = 0)] public string Arrangement;
        [DataMember(Order = 1)] public string Mode = nameof(SurfaceMode.Floating);
        /// <summary>The monitor (its bounds as "x,y,w,h") for Docked and FullMonitor.</summary>
        [DataMember(Order = 2)] public string Monitor;
        /// <summary>Docked: "Left", "Top", "Right" or "Bottom".</summary>
        [DataMember(Order = 3)] public string Edge = "Right";
        /// <summary>Docked: the strip's thickness in DIPs.</summary>
        [DataMember(Order = 4)] public double Thickness = 380;
        /// <summary>Floating: the window rectangle in physical pixels.</summary>
        [DataMember(Order = 5)] public double X, Y, Width, Height;

        public SurfaceMode ModeValue
        {
            get => Enum.TryParse(Mode, out SurfaceMode m) && Enum.IsDefined(typeof(SurfaceMode), m) ? m : SurfaceMode.Floating;
            set => Mode = value.ToString();
        }

        [OnDeserializing]
        private void OnDeserializing(StreamingContext _)
        {
            Mode = nameof(SurfaceMode.Floating);
            Edge = "Right";
            Thickness = 380;
        }
    }

    /// <summary>
    /// #14/15 (Phase 14): what another monitor (not the main one) shows and how: its desktop and view, and its own display
    /// mode, background and window mode (null / absent = as on the main monitor, or the desktop's own background).
    /// </summary>
    [DataContract]
    internal sealed class MonitorRecord
    {
        /// <summary>Windows' name for the monitor (\\.\DISPLAY2).</summary>
        [DataMember(Order = 0)] public string Monitor;
        [DataMember(Order = 1, EmitDefaultValue = false)] public string Desktop;
        [DataMember(Order = 2, EmitDefaultValue = false)] public double? CameraX;
        [DataMember(Order = 3, EmitDefaultValue = false)] public double? CameraY;
        [DataMember(Order = 4, EmitDefaultValue = false)] public string DisplayMode;
        [DataMember(Order = 5, EmitDefaultValue = false)] public Backgrounds.BackgroundRecord Background;
        [DataMember(Order = 6, EmitDefaultValue = false)] public string WindowMode;
        [DataMember(Order = 7, EmitDefaultValue = false)] public int[] WindowBounds;
        [DataMember(Order = 8, EmitDefaultValue = false)] public bool WindowBorderless;
        /// <summary>Phase 44: our taskbar's edge on this monitor (null: the app-wide one).</summary>
        [DataMember(Order = 9, EmitDefaultValue = false)] public string TaskbarPosition;

        public void Sanitize()
        {
            TaskbarPosition = AppSettings.ParseSide(TaskbarPosition)?.ToString();
            if (CameraX is double x && (double.IsNaN(x) || double.IsInfinity(x))) CameraX = null;
            if (CameraY is double y && (double.IsNaN(y) || double.IsInfinity(y))) CameraY = null;
            if (DisplayMode != null && !Enum.TryParse(DisplayMode, out InfiniDesktop.DisplayMode _)) DisplayMode = null;
            if (WindowMode != null) WindowMode = Shell.CanvasWindowModes.Parse(WindowMode).ToString();
            if (WindowBounds != null && (WindowBounds.Length != 4 || WindowBounds[2] < 200 || WindowBounds[3] < 150)) WindowBounds = null;
            Background = Background?.Sanitized();
        }
    }
}