using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace InfiniDesktop.Folder
{
    /// <summary>Per-folder canvas layout (design doc §3). JSON; <see cref="Version"/> allows later migration.</summary>
    [DataContract]
    internal sealed class FolderLayout
    {
        /// <summary>2: the canvas has its own size (#8, Phase 14); version 1 layouts are on the 20,000 square.</summary>
        public const int CurrentVersion = 2;

        [DataMember(Order = 0)] public int Version = CurrentVersion;
        [DataMember(Order = 1)] public double? CameraX;
        [DataMember(Order = 2)] public double? CameraY;
        [DataMember(Order = 3)] public List<ItemRecord> Items = new List<ItemRecord>();
        [DataMember(Order = 4, EmitDefaultValue = false)] public List<ZoneRecord> Zones;
        [DataMember(Order = 5, EmitDefaultValue = false)] public List<PortalRecord> Portals;
        [DataMember(Order = 6, EmitDefaultValue = false)] public List<PluginRecord> Plugins;
        [DataMember(Order = 7, EmitDefaultValue = false)] public List<BookmarkRecord> Bookmarks;
        [DataMember(Order = 8, EmitDefaultValue = false)] public List<ShortcutRecord> Shortcuts;
        /// <summary>This desktop's own background (Phase 8; design doc §10), or null to use the global default.</summary>
        [DataMember(Order = 9, EmitDefaultValue = false)] public Backgrounds.BackgroundRecord Background;
        /// <summary>Backlog #4: icons dropped on the open canvas snap to a grid.</summary>
        [DataMember(Order = 10, EmitDefaultValue = false)] public bool SnapToGrid;
        /// <summary>Phase 11 (design doc §2): pan mode, "Horizontal" or "Vertical" (absent = free), page size as a share of
        /// the view (0 = not paged), and the camera position that is page 0.</summary>
        [DataMember(Order = 11, EmitDefaultValue = false)] public string PanAxis;
        [DataMember(Order = 12, EmitDefaultValue = false)] public double PageFraction;
        [DataMember(Order = 13, EmitDefaultValue = false)] public double PageOriginX;
        [DataMember(Order = 14, EmitDefaultValue = false)] public double PageOriginY;
        /// <summary>Phase 13: desktop wells, by group.</summary>
        [DataMember(Order = 15, EmitDefaultValue = false)] public List<WellGroupRecord> Wells;
        /// <summary>#8 (Phase 14): this desktop's canvas size, fixed once saved (0 = not decided yet).</summary>
        [DataMember(Order = 16, EmitDefaultValue = false)] public double CanvasWidth;
        [DataMember(Order = 17, EmitDefaultValue = false)] public double CanvasHeight;
        /// <summary>Phase 19 (#56): Windows' special icons added to this desktop ("::{CLSID}"); positions are in Items like any icon's.</summary>
        [DataMember(Order = 18, EmitDefaultValue = false)] public List<string> ShellIcons;
        /// <summary>Phase 19: on Home, the ones Windows shows that were removed here (they stay off this desktop).</summary>
        [DataMember(Order = 19, EmitDefaultValue = false)] public List<string> ShellIconsRemoved;
        /// <summary>#30 (Phase 20): named arrangements of portals on this desktop, shown or hidden together.</summary>
        [DataMember(Order = 20, EmitDefaultValue = false)] public List<PortalSetRecord> PortalSets;
        /// <summary>#89 (Phase 35): the snap grid: 0 = one slot per icon and label (as before), otherwise an even grid of this many units.</summary>
        [DataMember(Order = 21, EmitDefaultValue = false)] public double SnapStep;
        /// <summary>#70 (Phase 35): notes and labels on this desktop.</summary>
        [DataMember(Order = 22, EmitDefaultValue = false)] public List<Canvas.NoteRecord> Notes;
        /// <summary>Phase 37: launcher icons on this desktop.</summary>
        [DataMember(Order = 23, EmitDefaultValue = false)] public List<Canvas.LauncherRecord> Launchers;
        /// <summary>Phase 37: plugins pinned to the taskbar on this desktop only (Canvas.PluginKeys), besides the ones pinned everywhere.</summary>
        [DataMember(Order = 24, EmitDefaultValue = false)] public List<string> TaskbarPins;

        /// <summary>
        /// Gives the layout a canvas size: <paramref name="size"/> if it has none. A version 1 layout (the 20,000 square) is
        /// moved so everything keeps its place relative to the centre, and whatever ends up past the new edges is pulled just
        /// inside. True if anything changed (so it should be saved, fixing the shape).
        /// </summary>
        public bool Reshape((double width, double height) size)
        {
            if (Version >= 2 && Canvas.CanvasShape.Valid(CanvasWidth) && Canvas.CanvasShape.Valid(CanvasHeight)) return false;
            double w = size.width, h = size.height;
            bool legacy = Version < 2;
            Version = CurrentVersion;
            CanvasWidth = w;
            CanvasHeight = h;
            if (!legacy) return true;

            double dx = w / 2 - Canvas.CanvasShape.LegacySide / 2, dy = h / 2 - Canvas.CanvasShape.LegacySide / 2;
            double X(double x, double width = 0) => Inside(x + dx, w, width);
            double Y(double y, double height = 0) => Inside(y + dy, h, height);

            if (CameraX is double cx) CameraX = Math.Round(cx + dx);
            if (CameraY is double cy) CameraY = Math.Round(cy + dy);
            foreach (var r in Items ?? new List<ItemRecord>()) if (r != null) { r.X = X(r.X, Canvas.CanvasScene.SmallIconSize); r.Y = Y(r.Y, Canvas.CanvasScene.SmallIconSize); }
            foreach (var z in Zones ?? new List<ZoneRecord>())
                if (z != null) { z.Width = Math.Min(z.Width, w); z.Height = Math.Min(z.Height, h); z.X = X(z.X, z.Width); z.Y = Y(z.Y, z.Height); }
            foreach (var p in Plugins ?? new List<PluginRecord>())
                if (p != null && !p.Pinned)
                {
                    p.X = X(p.X, Math.Min(p.Width, w)); p.Y = Y(p.Y, Math.Min(p.Height, h)); // pinned ones are on the screen
                    if (p.Maximized) { p.RestoreX = X(p.RestoreX, Math.Min(p.RestoreW, w)); p.RestoreY = Y(p.RestoreY, Math.Min(p.RestoreH, h)); } // Phase 36
                }
            foreach (var b in Bookmarks ?? new List<BookmarkRecord>())
                if (b != null) { b.X = X(b.X, Math.Min(b.Width, w)); b.Y = Y(b.Y, Math.Min(b.Height, h)); }
            foreach (var g in Wells ?? new List<WellGroupRecord>()) if (g != null) { g.X = X(g.X, 200); g.Y = Y(g.Y, 60); }
            // Portals sit on the screen; their saved views are of their target desktop, which moves the same way.
            foreach (var p in Portals ?? new List<PortalRecord>())
            {
                if (p == null) continue;
                if (p.CameraX is double px) p.CameraX = Math.Round(px + dx);
                if (p.CameraY is double py) p.CameraY = Math.Round(py + dy);
            }
            if (Background != null) { Background.AnchorX = X(Background.AnchorX); Background.AnchorY = Y(Background.AnchorY); }
            if (PageFraction > 0) { PageOriginX += dx; PageOriginY += dy; }
            return true;
        }

        /// <summary><paramref name="v"/> kept within [0, limit − size] (NaN → 0).</summary>
        private static double Inside(double v, double limit, double size) =>
            double.IsNaN(v) ? 0 : Math.Max(0, Math.Min(Math.Max(0, limit - size), v));
    }

    /// <summary>A group of desktop wells (Phase 13), saved with its desktop.</summary>
    [DataContract]
    internal sealed class WellGroupRecord
    {
        [DataMember(Order = 0)] public string Id;
        [DataMember(Order = 1)] public double X;
        [DataMember(Order = 2)] public double Y;
        [DataMember(Order = 3)] public List<WellRecord> Wells = new List<WellRecord>();

        public static WellGroupRecord From(Canvas.WellGroup g) => new WellGroupRecord
        {
            Id = g.Id, X = Math.Round(g.X), Y = Math.Round(g.Y),
            Wells = g.Wells.Select(w => new WellRecord { Id = w.Id, Folder = w.Folder, Label = w.Label, Picture = w.Picture, Col = w.Col, Row = w.Row, Computer = w.Computer }).ToList(),
        };

        public Canvas.WellGroup ToGroup()
        {
            var g = new Canvas.WellGroup { Id = string.IsNullOrEmpty(Id) ? Guid.NewGuid().ToString("N").Substring(0, 12) : Id, X = Finite(X), Y = Finite(Y) };
            foreach (var r in Wells ?? new List<WellRecord>())
            {
                if (r == null || string.IsNullOrWhiteSpace(r.Folder)) continue;
                // Clamped first, then one well per row (a hand-edited or corrupt file can't make wells overlap).
                int col = Math.Max(0, Math.Min(Canvas.WellSet.MaxCol, r.Col)), row = Math.Max(0, Math.Min(Canvas.WellSet.MaxRow, r.Row));
                if (g.AtRow(row) != null) continue;
                g.Wells.Add(new Canvas.Well { Id = string.IsNullOrEmpty(r.Id) ? Guid.NewGuid().ToString("N").Substring(0, 12) : r.Id, Folder = r.Folder, Label = r.Label, Picture = r.Picture, Col = col, Row = row, Computer = string.IsNullOrWhiteSpace(r.Computer) ? null : r.Computer.Trim() });
            }
            return g;
        }

        private static double Finite(double v) => double.IsNaN(v) || double.IsInfinity(v) ? 0 : v;
    }

    [DataContract]
    internal sealed class WellRecord
    {
        [DataMember(Order = 0)] public string Id;
        [DataMember(Order = 1)] public string Folder;
        [DataMember(Order = 2, EmitDefaultValue = false)] public string Label;
        [DataMember(Order = 3, EmitDefaultValue = false)] public string Picture;
        [DataMember(Order = 4)] public int Col;
        [DataMember(Order = 5)] public int Row;
        /// <summary>Phase 16: a remote well: the computer its folder is on (by name); absent for a folder here.</summary>
        [DataMember(Order = 6, EmitDefaultValue = false)] public string Computer;
    }

    /// <summary>A saved view of this desktop (Phase 6 decision C3; §8.2/§8.3), in canvas units.</summary>
    [DataContract]
    internal sealed class BookmarkRecord
    {
        [DataMember(Order = 0)] public string Name;
        [DataMember(Order = 1)] public double X;
        [DataMember(Order = 2)] public double Y;
        [DataMember(Order = 3)] public double Width;
        [DataMember(Order = 4)] public double Height;
    }

    /// <summary>
    /// A button on this desktop's toolbar (Phase 6 decision C1; §8.2): a file or program to open ("App", <see cref="Target"/>
    /// is a path) or a plugin to add here ("Plugin", <see cref="Target"/> is the plugin id).
    /// </summary>
    [DataContract]
    internal sealed class ShortcutRecord
    {
        [DataMember(Order = 0)] public string Kind;
        [DataMember(Order = 1)] public string Target;
        [DataMember(Order = 2, EmitDefaultValue = false)] public string Name;
        /// <summary>#30: a "Portal" button: where the portal's frame was when it was last open (screen DIPs).</summary>
        [DataMember(Order = 3, EmitDefaultValue = false)] public double? X;
        [DataMember(Order = 4, EmitDefaultValue = false)] public double? Y;
        [DataMember(Order = 5, EmitDefaultValue = false)] public double? Width;
        [DataMember(Order = 6, EmitDefaultValue = false)] public double? Height;
    }

    /// <summary>
    /// A plugin instance on this desktop (Phase 5 decision D3; §12.1 "placement data in the owning desktop's metadata").
    /// Canvas units, or screen DIPs when <see cref="Pinned"/>. <see cref="State"/> is the plugin's own opaque string.
    /// </summary>
    [DataContract]
    internal sealed class PluginRecord
    {
        [DataMember(Order = 0)] public string Id;
        [DataMember(Order = 1)] public string PluginId;
        [DataMember(Order = 2)] public double X;
        [DataMember(Order = 3)] public double Y;
        [DataMember(Order = 4)] public double Width;
        [DataMember(Order = 5)] public double Height;
        [DataMember(Order = 6, EmitDefaultValue = false)] public bool Pinned;
        [DataMember(Order = 7, EmitDefaultValue = false)] public string State;
        /// <summary>#48: a plugin from another computer: that computer's name (it may be reached at another address now).</summary>
        [DataMember(Order = 8, EmitDefaultValue = false)] public string Computer;
        /// <summary>Phase 15: opened by another plugin with this link (it can send this one updates).</summary>
        [DataMember(Order = 9, EmitDefaultValue = false)] public string Link;
        // Phase 36 (#85). Width/Height are the content's size (what the plugin draws into), as before; X/Y the frame's
        // top-left (its title bar's, if it has one).
        /// <summary>The user's title-bar choice: null, the plugin's default.</summary>
        [DataMember(Order = 10, EmitDefaultValue = false)] public bool? TitleBar;
        /// <summary>Folded to an icon at X, Y; Width/Height are its size to come back to.</summary>
        [DataMember(Order = 11, EmitDefaultValue = false)] public bool Minimized;
        /// <summary>Phase 39: nothing drawn around it.</summary>
        [DataMember(Order = 30, EmitDefaultValue = false)] public bool Frameless;
        /// <summary>Filling the view or its zone; Restore* is its frame before.</summary>
        [DataMember(Order = 12, EmitDefaultValue = false)] public bool Maximized;
        [DataMember(Order = 13, EmitDefaultValue = false)] public double RestoreX;
        [DataMember(Order = 14, EmitDefaultValue = false)] public double RestoreY;
        [DataMember(Order = 15, EmitDefaultValue = false)] public double RestoreW;
        [DataMember(Order = 16, EmitDefaultValue = false)] public double RestoreH;
        /// <summary>The plugin's last title (setTitle), so window lists can name it while its desktop isn't open.</summary>
        [DataMember(Order = 17, EmitDefaultValue = false)] public string Title;
    }

    /// <summary>A portal on this desktop (Phase 3 draft P2): what it shows, where (screen DIPs), and its own view.</summary>
    [DataContract]
    internal sealed class PortalRecord
    {
        [DataMember(Order = 0)] public string Target;
        [DataMember(Order = 1)] public double X;
        [DataMember(Order = 2)] public double Y;
        [DataMember(Order = 3)] public double Width;
        [DataMember(Order = 4)] public double Height;
        [DataMember(Order = 5)] public double? CameraX;
        [DataMember(Order = 6)] public double? CameraY;
        [DataMember(Order = 7)] public bool Fullscreen;
        /// <summary>#34: it pans with the canvas, its top-left at (AX, AY) in canvas units.</summary>
        [DataMember(Order = 8, EmitDefaultValue = false)] public bool Anchored;
        [DataMember(Order = 9, EmitDefaultValue = false)] public double AX;
        [DataMember(Order = 10, EmitDefaultValue = false)] public double AY;
    }

    /// <summary>#30: a saved set of portals (a name, and each portal as it was: target, place, size, view).</summary>
    [DataContract]
    internal sealed class PortalSetRecord
    {
        [DataMember(Order = 0)] public string Name;
        [DataMember(Order = 1)] public List<PortalRecord> Portals = new List<PortalRecord>();
    }

    /// <summary>A zone/bin definition (design doc §3 metadata list, §9 behavior). Enums are stored as names for readability.</summary>
    [DataContract]
    internal sealed class ZoneRecord
    {
        [DataMember(Order = 0)] public string Id;
        [DataMember(Order = 1)] public string Name;
        [DataMember(Order = 2)] public double X;
        [DataMember(Order = 3)] public double Y;
        [DataMember(Order = 4)] public double Width;
        [DataMember(Order = 5)] public double Height;
        [DataMember(Order = 6)] public string Layout;          // Free | Grid
        [DataMember(Order = 7)] public double GridWidth;
        [DataMember(Order = 8)] public double GridHeight;
        [DataMember(Order = 9)] public string OutlineMode;     // Always | Hover | Never
        [DataMember(Order = 10)] public string OutlineStyle;   // Panel | Border
        [DataMember(Order = 11)] public bool Collapsed;
        /// <summary>Reserved for rule-based bins (design doc §7.1). Only "Manual" (positional) exists today.</summary>
        [DataMember(Order = 12)] public string Membership = "Manual";
        /// <summary>Phase 7: the zone's rule ("Rule" membership), and the files it already placed (by name in this folder).</summary>
        [DataMember(Order = 13, EmitDefaultValue = false)] public Virtual.RuleRecord Rule;
        [DataMember(Order = 14, EmitDefaultValue = false)] public List<string> Placed;
        /// <summary>Phase 16 (#50): the computer this machine area stands for, by name; absent for an ordinary zone.</summary>
        [DataMember(Order = 15, EmitDefaultValue = false)] public string Computer;

        public static ZoneRecord From(Canvas.Zone z) => new ZoneRecord
        {
            Computer = z.Computer,
            Id = z.Id, Name = z.Name, X = z.X, Y = z.Y, Width = z.Width, Height = z.Height,
            Layout = z.Layout.ToString(), GridWidth = z.GridWidth, GridHeight = z.GridHeight,
            OutlineMode = z.OutlineMode.ToString(), OutlineStyle = z.OutlineStyle.ToString(), Collapsed = z.Collapsed,
            Membership = z.Rule != null ? "Rule" : "Manual", Rule = z.Rule,
            Placed = z.Rule != null && z.Placed.Count > 0 ? z.Placed.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList() : null,
        };

        public Canvas.Zone ToZone()
        {
            var z = new Canvas.Zone { Name = Name ?? "Zone", X = X, Y = Y, Width = Width, Height = Height, Collapsed = Collapsed };
            if (!string.IsNullOrEmpty(Id)) z.Id = Id;
            if (Enum.TryParse(Layout, out Canvas.ZoneLayout layout)) z.Layout = layout;
            if (GridWidth > 0) z.GridWidth = GridWidth;
            if (GridHeight > 0) z.GridHeight = GridHeight;
            if (Enum.TryParse(OutlineMode, out Canvas.ZoneOutlineMode mode)) z.OutlineMode = mode;
            if (Enum.TryParse(OutlineStyle, out Canvas.ZoneOutlineStyle style)) z.OutlineStyle = style;
            z.Rule = Rule?.Sanitized();
            z.Computer = string.IsNullOrWhiteSpace(Computer) ? null : Computer.Trim();
            if (Placed != null) foreach (var n in Placed) if (!string.IsNullOrEmpty(n)) z.Placed.Add(n);
            return z;
        }
    }

    /// <summary>One icon's placement, keyed by file name (relative to the folder) so the layout travels with the folder.</summary>
    [DataContract]
    internal sealed class ItemRecord
    {
        [DataMember(Order = 0)] public string Name;
        [DataMember(Order = 1)] public double X;
        [DataMember(Order = 2)] public double Y;
        /// <summary>Icon size override in canvas units; null = default small icon (design doc §4 "size override").</summary>
        [DataMember(Order = 3, EmitDefaultValue = false)] public double? Size;
        /// <summary>Backlog #38: a picture shown for this icon on the canvas (a file name in the icon store), or null.</summary>
        [DataMember(Order = 4, EmitDefaultValue = false)] public string Icon;
        /// <summary>The day (since 2020) its file was first missing at a save; its place is kept for a while (0.5).</summary>
        [DataMember(Order = 5, EmitDefaultValue = false)] public int? GoneSince;
    }

    /// <summary>
    /// Reads and writes <c>.infinidesktop.json</c> inside the canvas folder. The file is marked hidden+system so Explorer
    /// doesn't show it, even with "show hidden files" on. Writes go through a temp file (JsonFiles.WriteAtomically), so a
    /// crash mid-save can't leave a truncated layout.
    /// </summary>
    internal static class FolderLayoutStore
    {
        public const string FileName = ".infinidesktop.json";

        public static string PathFor(string folder) => Path.Combine(folder, FileName);

        /// <summary>
        /// Where layouts go for folders that can't hold their own file (C:\, Program Files, read-only media; Phase 3 draft
        /// D4). Overridable for tests.
        /// </summary>
        public static string FallbackDirectory =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "layouts");

        public static string FallbackPathFor(string folder)
        {
            string normalized = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar).ToLowerInvariant();
            string hash;
            using (var sha = System.Security.Cryptography.SHA1.Create())
                hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(normalized))).Replace("-", "").Substring(0, 16);
            string leaf = Path.GetFileName(normalized);
            if (string.IsNullOrEmpty(leaf)) leaf = normalized.Replace(":", "").Replace("\\", ""); // "c" for C:\
            foreach (char c in Path.GetInvalidFileNameChars()) leaf = leaf.Replace(c, '_');
            return Path.Combine(FallbackDirectory, $"{leaf}-{hash}.json");
        }

        /// <summary>True if this folder already has a saved layout (in the folder or in the fallback store).</summary>
        public static bool Exists(string folder) => File.Exists(PathFor(folder)) || File.Exists(FallbackPathFor(folder));

        /// <summary>What a load found (Phase 32).</summary>
        public enum LoadResult
        {
            /// <summary>No layout yet: a new, empty one.</summary>
            Missing,
            Loaded,
            /// <summary>The file was there but couldn't be understood: it's kept aside (".bad-…") and a new one starts.</summary>
            Corrupt,
            /// <summary>
            /// The file was there but couldn't be opened (locked by a sync tool, no permission). The empty layout returned
            /// stands in for it and must never be saved over the real one.
            /// </summary>
            Unreadable,
        }

        /// <summary>
        /// The file a load reads: the folder's own, or the fallback store's when the folder has none or the fallback is newer
        /// (a save that couldn't reach the folder went there). Null if there's neither.
        /// </summary>
        public static string CurrentPathFor(string folder)
        {
            string own = PathFor(folder), fallback = FallbackPathFor(folder);
            var a = JsonFiles.Stamp(own);
            var b = JsonFiles.Stamp(fallback);
            if (a == null) return b == null ? null : fallback;
            return b != null && b.Value.written > a.Value.written ? fallback : own;
        }

        /// <summary>#75: a desktop as named in a notice.</summary>
        private static string NameOf(string folder) => string.IsNullOrEmpty(folder) ? "this desktop" : Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar)) is string n && n.Length > 0 ? n : folder;

        public static FolderLayout Load(string folder) => Load(folder, out _);

        public static FolderLayout Load(string folder, out LoadResult result)
        {
            string path = CurrentPathFor(folder);
            if (path == null) { result = LoadResult.Missing; return new FolderLayout(); }
            Stream stream;
            try { stream = JsonFiles.OpenRead(path); } // tries again for a moment while it's locked
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Still there, and still the user's: nothing is saved over it until it can be read (the caller sees to that).
                Log.Info($"Layout {path} can't be opened right now ({ex.Message}); showing the folder without it, and not saving");
                Notices.Post($"The arrangement of '{NameOf(folder)}' couldn't be opened (another program has it). It's shown without it, nothing is saved over it, and it's reopened once it can be."); // #75
                result = LoadResult.Unreadable;
                return new FolderLayout();
            }
            try
            {
                using (stream)
                {
                    JsonFiles.RequireComplete(stream);
                    var layout = (FolderLayout)Serializer().ReadObject(stream) ?? throw new System.Runtime.Serialization.SerializationException("the file holds no layout");
                    layout.Items = layout.Items ?? new List<ItemRecord>();
                    Log.Info($"Layout loaded: {layout.Items.Count} item(s) from {path}");
                    result = LoadResult.Loaded;
                    return layout;
                }
            }
            catch (Exception ex) when (ex is System.Runtime.Serialization.SerializationException || ex is System.Xml.XmlException || ex is FormatException || ex is InvalidCastException)
            {
                // Never lose the user's file: keep the one we can't understand aside and start fresh.
                string kept = JsonFiles.KeepAside(path, "bad", hidden: path == PathFor(folder));
                Log.Info($"Layout {path} can't be understood ({ex.Message}); kept as {kept ?? "(no copy could be made)"}, starting fresh");
                Notices.Post($"The arrangement of '{NameOf(folder)}' was damaged, so it starts fresh. The damaged file is kept as {(kept == null ? "(no copy could be made)" : Path.GetFileName(kept))}."); // #75
                result = LoadResult.Corrupt;
                return new FolderLayout();
            }
        }

        /// <summary>
        /// Saves next to the folder's contents (so the layout travels with the folder, design doc §3), or, if the folder
        /// can't be written, to the fallback store (the next load reads whichever is newer).
        /// </summary>
        public static void Save(string folder, FolderLayout layout) => SaveBytes(folder, Serialize(layout));

        /// <summary>A layout as its file holds it.</summary>
        public static byte[] Serialize(FolderLayout layout)
        {
            using (var ms = new MemoryStream())
            {
                using (var writer = JsonReaderWriterFactory.CreateJsonWriter(ms, Encoding.UTF8, ownsStream: false, indent: true))
                    Serializer().WriteObject(writer, layout);
                return ms.ToArray();
            }
        }

        /// <summary>Phase 40 (#73): a layout file's contents read back (a copy from the history); throws if they can't be understood.</summary>
        public static FolderLayout Parse(byte[] json)
        {
            using (var ms = new MemoryStream(json))
            {
                JsonFiles.RequireComplete(ms);
                var layout = (FolderLayout)Serializer().ReadObject(ms) ?? throw new System.Runtime.Serialization.SerializationException("the file holds no layout");
                layout.Items = layout.Items ?? new List<ItemRecord>();
                return layout;
            }
        }

        /// <summary>The layout file as it is now (the folder's own or the fallback's), or null: none, or it can't be read.</summary>
        public static byte[] BytesOnDisk(string folder)
        {
            try { return CurrentPathFor(folder) is string path ? JsonFiles.ReadAllBytes(path) : null; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return null; }
        }

        public static void SaveBytes(string folder, byte[] json)
        {
            try
            {
                JsonFiles.WriteAtomically(PathFor(folder), json, hidden: true);
                try { if (File.Exists(FallbackPathFor(folder))) File.Delete(FallbackPathFor(folder)); } catch { } // folder is writable again
                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
            {
                Log.Info($"Can't write a layout file in {folder} ({ex.Message}); using the fallback store");
            }

            try
            {
                Directory.CreateDirectory(FallbackDirectory);
                JsonFiles.WriteAtomically(FallbackPathFor(folder), json);
            }
            catch (Exception ex)
            {
                Log.Info($"Layout save failed: {ex.Message}");
            }
        }

        private static DataContractJsonSerializer Serializer() =>
            new DataContractJsonSerializer(typeof(FolderLayout), new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });
    }
}
