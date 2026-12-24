using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using InfiniDesktop.Folder;
using Microsoft.Win32;

namespace InfiniDesktop
{
    /// <summary>
    /// 0.5: what InfiniDesktop leaves on a computer outside its own folder, and taking it away again:
    ///   • in Windows: starting at sign-in (Run), the .infiniview file type, its shortcuts in Send to;
    ///   • its settings and data (%LOCALAPPDATA%\InfiniDesktop);
    ///   • the hidden layout and view files in the folders that were arranged.
    /// Files go to the Recycle Bin. Everything is found by its exact name, so nothing else can be taken along.
    /// </summary>
    internal sealed class Traces
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunValue = "InfiniDesktop";
        private const string ClassesKey = @"Software\Classes\", ProgId = "InfiniDesktop.ViewLink", Extension = ".infiniview";

        // Where to look. Tests put these elsewhere.
        public RegistryKey User = Registry.CurrentUser;
        public string DataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop");
        public string SendToFolder = Environment.GetFolderPath(Environment.SpecialFolder.SendTo);
        /// <summary>Puts files and folders in the Recycle Bin; false if that didn't (all) happen.</summary>
        public Func<IReadOnlyList<string>, bool> Recycle = Shell.ShellFileOperations.Recycle;

        // ───────────────────────── In Windows ─────────────────────────

        /// <summary>What there is, in words ("" for nothing).</summary>
        public string InWindows()
        {
            var found = new List<string>();
            if (Has(RunKey, RunValue)) found.Add("starting when you sign in");
            if (OwnsExtension() || HasKey(ClassesKey + ProgId)) found.Add("opening .infiniview links");
            int sendTo = SendToShortcuts().Count;
            if (sendTo > 0) found.Add($"{sendTo} shortcut{(sendTo == 1 ? "" : "s")} in Send to");
            return string.Join(", ", found);
        }

        public bool RemoveFromWindows()
        {
            try
            {
                using (var run = User.OpenSubKey(RunKey, writable: true)) run?.DeleteValue(RunValue, throwOnMissingValue: false);
                if (OwnsExtension()) User.DeleteSubKeyTree(ClassesKey + Extension, throwOnMissingSubKey: false);
                User.DeleteSubKeyTree(ClassesKey + ProgId, throwOnMissingSubKey: false);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException || ex is System.Security.SecurityException) { Log.Info("Removing registry entries: " + ex.Message); return false; }
            return Recycle(SendToShortcuts());
        }

        private bool Has(string key, string value) { using (var k = User.OpenSubKey(key)) return k?.GetValue(value) != null; }
        private bool HasKey(string key) { using (var k = User.OpenSubKey(key)) return k != null; }

        /// <summary>The file type may have been given to another program since.</summary>
        private bool OwnsExtension() { using (var k = User.OpenSubKey(ClassesKey + Extension)) return k?.GetValue("") as string == ProgId; }

        /// <summary>The Send to shortcuts InfiniDesktop made, by its own list of them.</summary>
        private IReadOnlyList<string> SendToShortcuts() =>
            Settings().SendToMade.Where(n => n == Path.GetFileName(n) && n.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                      .Select(n => Path.Combine(SendToFolder, n)).Where(File.Exists).ToList();

        private AppSettings _settings;

        /// <summary>The settings, only read (loading them the usual way may write them back).</summary>
        private AppSettings Settings()
        {
            if (_settings != null) return _settings;
            try { return _settings = AppSettings.Read(Path.Combine(DataFolder, "settings.json")) ?? new AppSettings(); }
            catch (Exception ex) { Log.Info("Settings unreadable: " + ex.Message); return _settings = new AppSettings(); }
        }

        // ───────────────────────── Settings and data ─────────────────────────

        public bool HasData => Directory.Exists(DataFolder);

        public bool RemoveData() => !HasData || Recycle(new[] { DataFolder }) && !HasData;

        // ───────────────────────── In your folders ─────────────────────────

        /// <summary>Is it one of the files or folders InfiniDesktop keeps in the folders it shows (or a copy it set aside)?</summary>
        internal static bool IsOurs(string name) =>
            name.Equals(FolderViewStore.DirectoryName, StringComparison.OrdinalIgnoreCase) || name.Equals(FolderLayoutStore.FileName, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(FolderLayoutStore.FileName + ".", StringComparison.OrdinalIgnoreCase);

        /// <summary>Where desktops are likely to have been: all of the user's own folder (not the programs' data in it), the
        /// pinned folders, and any other folder InfiniDesktop still has something noted about.</summary>
        public IReadOnlyList<(string folder, bool deep)> PlacesToSearch()
        {
            var deep = new List<string>
            {
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            };
            deep.AddRange(Settings().PinnedFolders);
            var single = Settings().GlobalBookmarks.Select(b => b.Desktop).Concat(Settings().MonitorViews.Select(m => m.Desktop)).ToList();
            try { single.AddRange(DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable).Select(d => d.Name)); } catch (IOException) { }
            return deep.Select(f => (f, true)).Concat(single.Select(f => (f, false)))
                       .Where(p => !string.IsNullOrEmpty(p.f) && !Virtual.VirtualPaths.IsVirtual(p.f)).ToList();
        }

        /// <summary>The files in those places. Any thread; links to other places aren't followed. <paramref name="progress"/>: folders looked at.</summary>
        public static List<string> Search(IEnumerable<(string folder, bool deep)> places, CancellationToken stop, Action<int> progress = null)
        {
            string skip = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\') + @"\AppData";
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var todo = new Stack<(string folder, bool deep)>(places.OrderBy(p => p.deep)); // whole trees first
            while (todo.Count > 0 && !stop.IsCancellationRequested)
            {
                var (folder, deep) = todo.Pop();
                if (!seen.Add(folder.TrimEnd('\\'))) continue;
                if (seen.Count % 200 == 0) progress?.Invoke(seen.Count);
                try
                {
                    foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                    {
                        if (IsOurs(entry.Name)) { found.Add(entry.FullName); continue; }
                        if (deep && entry is DirectoryInfo && (entry.Attributes & FileAttributes.ReparsePoint) == 0 && !entry.FullName.Equals(skip, StringComparison.OrdinalIgnoreCase))
                            todo.Push((entry.FullName, true));
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is ArgumentException || ex is NotSupportedException) { }
            }
            progress?.Invoke(seen.Count);
            return found.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public bool RemoveFiles(IEnumerable<string> files) => Recycle(files.Where(f => IsOurs(Path.GetFileName(f)) && (File.Exists(f) || Directory.Exists(f))).ToList());
    }
}
