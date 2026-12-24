using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace InfiniDesktop.Folder
{
    /// <summary>
    /// #73 (Phase 40): layout history. On the first save of each day, the layout as it was before it (so: as it was at the
    /// start of that day) is copied to this computer's store, <c>%LOCALAPPDATA%\InfiniDesktop\history\&lt;desktop&gt;\yyyy-MM-dd.json</c>.
    /// The newest <c>LayoutHistoryDays</c> are kept (settings.json; 7). A restore first keeps what it replaces
    /// (<c>yyyy-MM-dd-HHmmss-restore.json</c>, the newest 3), so a restore can be undone the same way.
    /// Kept on this computer, not in the desktop folder: a synced folder would carry every computer's copies.
    /// </summary>
    internal static class LayoutHistory
    {
        public const string RestoreTag = "-restore";
        public const int KeptRestores = 3;

        /// <summary>Overridable for tests.</summary>
        public static string Root =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "history");

        /// <summary>One copy: its file, when it shows the layout as it was, and whether a restore kept it.</summary>
        internal sealed class Entry
        {
            public string Path;
            public DateTime When;
            public bool BeforeRestore;

            /// <summary>How the menu names it.</summary>
            public string Label(DateTime today) => BeforeRestore
                ? $"Just before you restored, {Day(When, today)} {When:HH:mm}"
                : $"Start of {Day(When, today)}";

            private static string Day(DateTime d, DateTime today) =>
                d.Date == today.Date ? "today" : d.Date == today.Date.AddDays(-1) ? "yesterday" : d.ToString("ddd d MMM", CultureInfo.CurrentCulture);
        }

        /// <summary>A desktop's folder in the store: its name and a hash of its id (folders, virtual desktops).</summary>
        public static string FolderFor(string desktopId)
        {
            string id = (desktopId ?? "").Trim().TrimEnd('\\').ToLowerInvariant();
            string hash;
            using (var sha = System.Security.Cryptography.SHA1.Create())
                hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(id))).Replace("-", "").Substring(0, 12);
            string leaf = id.Split('\\', '/').LastOrDefault(p => p.Length > 0) ?? "desktop";
            foreach (char c in System.IO.Path.GetInvalidFileNameChars()) leaf = leaf.Replace(c, '_');
            if (leaf.Length > 40) leaf = leaf.Substring(0, 40);
            return System.IO.Path.Combine(Root, $"{leaf}-{hash}");
        }

        /// <summary>
        /// Before a save: if today has no copy yet, the layout as it is before this save (read only then) becomes today's.
        /// Returns the copy made, or null.
        /// </summary>
        public static string KeepDaily(string desktopId, Func<byte[]> current, int days, DateTime now)
        {
            if (days <= 0) return null;
            string dir = FolderFor(desktopId), path = System.IO.Path.Combine(dir, now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".json");
            try
            {
                if (File.Exists(path)) return null;
                byte[] bytes = current();
                if (bytes == null || bytes.Length == 0) return null; // nothing saved yet: nothing to go back to
                Directory.CreateDirectory(dir);
                JsonFiles.WriteAtomically(path, bytes);
                Prune(dir, days);
                return path;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Info($"Layout history: couldn't keep a copy for {desktopId} ({ex.Message})");
                return null;
            }
        }

        /// <summary>Before a restore: what's there now, so the restore can be undone.</summary>
        public static string KeepBeforeRestore(string desktopId, byte[] current, DateTime now)
        {
            if (current == null || current.Length == 0) return null;
            string dir = FolderFor(desktopId);
            try
            {
                Directory.CreateDirectory(dir);
                string path = System.IO.Path.Combine(dir, now.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture) + RestoreTag + ".json");
                JsonFiles.WriteAtomically(path, current);
                foreach (var old in Entries(desktopId).Where(e => e.BeforeRestore).Skip(KeptRestores)) TryDelete(old.Path);
                return path;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Info($"Layout history: couldn't keep the layout before a restore ({ex.Message})");
                return null;
            }
        }

        /// <summary>The copies of a desktop, newest first.</summary>
        public static List<Entry> Entries(string desktopId)
        {
            var list = new List<Entry>();
            string dir = FolderFor(desktopId);
            if (!Directory.Exists(dir)) return list;
            foreach (var f in Directory.GetFiles(dir, "*.json"))
                if (Parse(System.IO.Path.GetFileNameWithoutExtension(f)) is Entry e) { e.Path = f; list.Add(e); }
            return list.OrderByDescending(e => e.When).ToList();
        }

        /// <summary>A copy's file name: "yyyy-MM-dd" (start of that day) or "yyyy-MM-dd-HHmmss-restore".</summary>
        internal static Entry Parse(string name)
        {
            if (name.EndsWith(RestoreTag, StringComparison.Ordinal) &&
                DateTime.TryParseExact(name.Substring(0, name.Length - RestoreTag.Length), "yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var r))
                return new Entry { When = r, BeforeRestore = true };
            if (DateTime.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                return new Entry { When = d };
            return null;
        }

        private static void Prune(string dir, int days)
        {
            var daily = Directory.GetFiles(dir, "*.json")
                .Select(f => (f, e: Parse(System.IO.Path.GetFileNameWithoutExtension(f))))
                .Where(x => x.e != null && !x.e.BeforeRestore)
                .OrderByDescending(x => x.e.When).Skip(days);
            foreach (var (f, _) in daily) TryDelete(f);
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }
    }
}
