using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace InfiniDesktop.Navigation
{
    /// <summary>
    /// Where desktops sit relative to each other (design doc §5.1, Phase 3 draft spec D6/D7):
    ///   • the top-level stack: the user's Desktop folder (home, always first), then the drive roots;
    ///   • below each top-level entry, desktops mirror the real folder hierarchy;
    ///   • siblings are the parent's visible subfolders in name order (top-level entries' siblings are the stack); both wrap.
    /// Pure path logic plus directory listing; no UI.
    /// </summary>
    internal sealed class NavigationModel
    {
        private readonly Func<IReadOnlyList<string>> _topLevel;
        private readonly Func<string, IEnumerable<string>> _listSubfolders;

        public string Home { get; }

        // Virtual desktops (Phase 7 decision A1): top-level ones join the stack after the drives; ones living in a folder
        // count among its children. Identified by "vd:" paths (Virtual.VirtualPaths). Set by the app.
        public Func<IEnumerable<string>> VirtualTopLevel = () => Enumerable.Empty<string>();
        /// <summary>Phase 17: real folders pinned to the stack. Each is a root of its own, like a drive.</summary>
        public Func<IEnumerable<string>> PinnedTopLevel = () => Enumerable.Empty<string>();
        public Func<string, IEnumerable<string>> VirtualChildren = _ => Enumerable.Empty<string>();
        /// <summary>The folder a virtual desktop lives in, or null at the top level.</summary>
        public Func<string, string> VirtualParent = _ => null;
        public Func<string, string> VirtualName = _ => "Virtual desktop";

        public NavigationModel(string home, Func<IReadOnlyList<string>> topLevel = null, Func<string, IEnumerable<string>> listSubfolders = null)
        {
            Home = Normalize(home);
            _topLevel = topLevel ?? DefaultTopLevel;
            _listSubfolders = listSubfolders ?? VisibleSubfolders;
        }

        /// <summary>Home first, then the drive roots (fixed, removable, network) that are ready.</summary>
        private IReadOnlyList<string> DefaultTopLevel()
        {
            var list = new List<string> { Home };
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    // A network drive that's away takes many seconds to say so: asked in the background, the last answer used.
                    if (d.DriveType == DriveType.Network ? Folder.NetworkPaths.DirectoryExists(d.Name) : d.IsReady && (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable))
                        list.Add(Normalize(d.RootDirectory.FullName));
                }
                catch { /* a drive that vanishes mid-enumeration */ }
            }
            return list;
        }

        /// <summary>
        /// The user's order for the stack after Home (Phase 6 decision D4: reordered in the overview). Entries that aren't
        /// listed keep their default order after the listed ones; listed entries that are gone are skipped.
        /// </summary>
        public IReadOnlyList<string> PreferredOrder { get; set; }

        public IReadOnlyList<string> TopLevel
        {
            get
            {
                var list = _topLevel().Concat(VirtualTopLevel()).ToList();
                // Pinned folders come last (Phase 17), each once, and never again as Home or a drive that's already there.
                foreach (var p in PinnedTopLevel()) if (!string.IsNullOrEmpty(p) && !list.Any(e => Same(e, p))) list.Add(Normalize(p));
                return ApplyOrder(list, PreferredOrder);
            }
        }

        /// <summary>A folder's children as desktops: its visible subfolders, then the virtual desktops living in it.</summary>
        public IReadOnlyList<string> Children(string folder)
        {
            if (Virtual.VirtualPaths.IsVirtual(folder)) return new List<string>(); // its folders lead to the real ones (A7)
            return _listSubfolders(folder).Select(Normalize).Concat(VirtualChildren(folder)).ToList();
        }

        /// <summary>Home (the first entry) stays first; the rest follow <paramref name="order"/>, then the unlisted ones as they were.</summary>
        public static IReadOnlyList<string> ApplyOrder(IReadOnlyList<string> entries, IReadOnlyList<string> order)
        {
            if (order == null || order.Count == 0 || entries.Count < 3) return entries;
            var rest = entries.Skip(1).ToList();
            var result = new List<string> { entries[0] };
            foreach (var p in order)
            {
                int i = rest.FindIndex(e => Same(e, p));
                if (i < 0) continue;
                result.Add(rest[i]);
                rest.RemoveAt(i);
            }
            result.AddRange(rest);
            return result;
        }

        public bool IsTopLevel(string path) => TopLevel.Any(t => Same(t, path));

        /// <summary>The top-level entry a folder lives under: Home if it's inside the Desktop folder, else its drive root.</summary>
        public string RootOf(string path)
        {
            path = Normalize(path);
            if (Virtual.VirtualPaths.IsVirtual(path)) return VirtualParent(path) is string p ? RootOf(p) : path;
            if (IsUnder(path, Home)) return Home;
            return Normalize(Path.GetPathRoot(path));
        }

        /// <summary>The parent desktop, or null at a top-level entry (nothing above Home or a drive root).</summary>
        public string Parent(string path)
        {
            path = Normalize(path);
            if (Virtual.VirtualPaths.IsVirtual(path)) return VirtualParent(path) is string vp ? Normalize(vp) : null;
            if (IsTopLevel(path) || Same(path, RootOf(path))) return null;
            var parent = Directory.GetParent(path)?.FullName;
            return parent == null ? null : Normalize(parent);
        }

        /// <summary>The next (+1) or previous (−1) sibling, wrapping. Returns the same path if it has no siblings.</summary>
        public string Sibling(string path, int direction)
        {
            path = Normalize(path);
            var parent = Parent(path);
            var siblings = parent == null ? TopLevel.ToList() : Children(parent).ToList();
            if (siblings.Count == 0) return path;
            int i = siblings.FindIndex(s => Same(s, path));
            if (i < 0) return siblings[direction > 0 ? 0 : siblings.Count - 1];
            int n = siblings.Count;
            return siblings[((i + Math.Sign(direction)) % n + n) % n];
        }

        /// <summary>Breadcrumb segments from the top-level entry down to <paramref name="path"/> (label, full path).</summary>
        public IReadOnlyList<(string label, string path)> Breadcrumb(string path)
        {
            path = Normalize(path);
            var segments = new List<(string, string)>();
            for (var p = path; p != null; p = Parent(p))
                segments.Add((Label(p), p));
            segments.Reverse();
            return segments;
        }

        public string Label(string path)
        {
            path = Normalize(path);
            if (Virtual.VirtualPaths.IsVirtual(path)) return VirtualName(path);
            if (Same(path, Home)) return "Desktop";
            var name = Path.GetFileName(path.TrimEnd('\\'));
            return string.IsNullOrEmpty(name) ? path.TrimEnd('\\') : name; // "C:" for a drive root
        }

        /// <summary>Subfolders shown as sibling desktops: hidden/system ones are skipped, like Explorer's default view.</summary>
        public static IEnumerable<string> VisibleSubfolders(string folder)
        {
            try
            {
                return new DirectoryInfo(folder).EnumerateDirectories()
                    .Where(d => (d.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                    .Where(d => Folder.FolderCanvasSource.ShowDotFiles || !d.Name.StartsWith(".", StringComparison.Ordinal)) // #84: e.g. .infinidesktop.views when a sync tool dropped its hidden flag
                    .Select(d => d.FullName)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception ex)
            {
                Log.Info($"Listing subfolders of {folder} failed: {ex.Message}");
                return Enumerable.Empty<string>();
            }
        }

        public static string Normalize(string path)
        {
            if (Virtual.VirtualPaths.IsVirtual(path)) return path;
            var full = Path.GetFullPath(path);
            // Keep "C:\" for roots; drop trailing separators elsewhere so comparisons are stable.
            return full.Length > 3 ? full.TrimEnd('\\') : full;
        }

        public static bool Same(string a, string b) =>
            a == null || b == null ? a == b : string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

        private static bool IsUnder(string path, string root) =>
            !Virtual.VirtualPaths.IsVirtual(path) && Same(path, root) || path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }
}
