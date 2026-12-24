using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace InfiniDesktop.Virtual
{
    /// <summary>One file a rule picked (newest first), and whether it counts as new (C5: the dot).</summary>
    internal sealed class RuleMatch
    {
        public string Path;
        public DateTime CreatedUtc, ModifiedUtc;
        public bool IsNew;
        /// <summary>Acknowledging it ends its newness (not for a "for N days" bin, which goes by time only).</summary>
        public bool Dismissable;
    }

    /// <summary>A directory entry as the matcher sees it (injectable for tests).</summary>
    internal struct Entry
    {
        public string Path;
        public bool IsDirectory, Hidden;
        public DateTime CreatedUtc, ModifiedUtc;
    }

    /// <summary>
    /// Evaluates a <see cref="RuleRecord"/> (Phase 7 decisions B1, B4, C1, C2). Pure apart from the listing function;
    /// never throws for an unreadable folder (it's skipped).
    /// </summary>
    internal static class RuleMatcher
    {
        /// <summary>Entries scanned per rule at most (a huge tree just stops early).</summary>
        public const int MaxScanned = 20000;

        public static List<RuleMatch> Evaluate(RuleRecord rule, IEnumerable<string> folders, DateTime nowUtc,
                                               Func<string, DateTime, bool> acknowledged, Func<string, IEnumerable<Entry>> list = null)
        {
            list = list ?? ListFolder;
            var patterns = Patterns(rule.Patterns);
            var excluded = new HashSet<string>(rule.Excluded ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var found = new List<RuleMatch>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int scanned = 0;
            DateTime since = nowUtc.AddDays(-rule.Days);
            DateTime ruleMade = new DateTime(Math.Max(0, Math.Min(DateTime.MaxValue.Ticks, rule.CreatedTicks)), DateTimeKind.Utc);

            foreach (var root in folders.Where(f => !string.IsNullOrWhiteSpace(f)))
            {
                var queue = new Queue<(string dir, int depth)>();
                queue.Enqueue((root, 0));
                while (queue.Count > 0 && scanned < MaxScanned)
                {
                    var (dir, depth) = queue.Dequeue();
                    IEnumerable<Entry> entries;
                    try { entries = list(dir).ToList(); }
                    catch { continue; } // unreadable or gone
                    foreach (var e in entries)
                    {
                        if (++scanned > MaxScanned) break;
                        if (e.Hidden) continue;
                        if (e.IsDirectory)
                        {
                            if (rule.Subfolders && depth < RuleRecord.Depth) queue.Enqueue((e.Path, depth + 1));
                            continue;
                        }
                        string name = System.IO.Path.GetFileName(e.Path);
                        if (name.StartsWith(Folder.FolderLayoutStore.FileName, StringComparison.OrdinalIgnoreCase)) continue;
                        if (excluded.Contains(e.Path) || !seen.Add(e.Path)) continue;
                        if (patterns.Count > 0 && !patterns.Any(p => p.IsMatch(name))) continue;

                        bool isNew = false;
                        if (rule.NewFiles)
                        {
                            bool recent = e.CreatedUtc >= since;
                            bool unacknowledged = !acknowledged(e.Path, e.CreatedUtc);
                            switch (rule.Expiry)
                            {
                                case "Days": isNew = recent; break;
                                case "Acknowledged": isNew = unacknowledged && e.CreatedUtc >= ruleMade; break;
                                default: isNew = recent && unacknowledged; break;
                            }
                            if (!isNew) continue; // a bin holds only what's new
                        }
                        else if (rule.ModifiedWithinDays > 0 && e.ModifiedUtc < nowUtc.AddDays(-rule.ModifiedWithinDays)) continue;

                        found.Add(new RuleMatch { Path = e.Path, CreatedUtc = e.CreatedUtc, ModifiedUtc = e.ModifiedUtc, IsNew = isNew, Dismissable = isNew && rule.Expiry != "Days" });
                    }
                }
            }
            return found.OrderByDescending(m => rule.NewFiles ? m.CreatedUtc : m.ModifiedUtc)
                        .Take(Math.Max(1, Math.Min(RuleRecord.Limit, rule.MaxCount))).ToList();
        }

        /// <summary>"*.pdf; report*, txt" → matchers. A bare word with no wildcard or dot is an extension ("pdf" → *.pdf).</summary>
        public static List<Regex> Patterns(string text)
        {
            var list = new List<Regex>();
            foreach (var raw in (text ?? "").Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string p = raw.Trim();
                if (p.Length == 0) continue;
                if (p.IndexOfAny(new[] { '*', '?' }) < 0) p = p.StartsWith(".") ? "*" + p : (p.Contains(".") ? p : "*." + p);
                list.Add(new Regex("^" + Regex.Escape(p).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
            }
            return list;
        }

        private static IEnumerable<Entry> ListFolder(string dir) =>
            new DirectoryInfo(dir).EnumerateFileSystemInfos().Select(i => new Entry
            {
                Path = i.FullName,
                IsDirectory = (i.Attributes & FileAttributes.Directory) != 0,
                Hidden = (i.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0,
                CreatedUtc = i.CreationTimeUtc,
                ModifiedUtc = i.LastWriteTimeUtc,
            });
    }

    /// <summary>
    /// Files the user has acknowledged (opened or dismissed; C1), so they stop being new. Keyed by path and creation
    /// time, so a later download with the same name is new again. In <c>%LOCALAPPDATA%\InfiniDesktop\acknowledged.json</c>.
    /// </summary>
    internal sealed class AcknowledgedFiles
    {
        [DataContract]
        private sealed class Entry { [DataMember] public string Path; [DataMember] public long Created; [DataMember] public long At; }

        public const int MaxEntries = 5000;
        public static string FilePath = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "acknowledged.json");

        private readonly List<Entry> _entries;
        private readonly HashSet<string> _keys;

        public event Action Changed;

        public AcknowledgedFiles()
        {
            try
            {
                if (File.Exists(FilePath))
                    using (var s = JsonFiles.OpenRead(FilePath)) _entries = (List<Entry>)new DataContractJsonSerializer(typeof(List<Entry>)).ReadObject(s);
            }
            catch (Exception ex) { Log.Info("Acknowledged-files list unreadable, starting empty: " + ex.Message); }
            _entries = (_entries ?? new List<Entry>()).Where(e => e?.Path != null).ToList();
            _keys = new HashSet<string>(_entries.Select(e => Key(e.Path, e.Created)), StringComparer.OrdinalIgnoreCase);
        }

        private static string Key(string path, long createdTicks) => path + "|" + (createdTicks / TimeSpan.TicksPerSecond);

        public bool Contains(string path, DateTime createdUtc) { lock (_keys) return _keys.Contains(Key(path, createdUtc.Ticks)); }

        public void Acknowledge(string path, DateTime createdUtc)
        {
            if (path == null) return;
            lock (_keys) if (!_keys.Add(Key(path, createdUtc.Ticks))) return;
            _entries.Add(new Entry { Path = path, Created = createdUtc.Ticks, At = DateTime.UtcNow.Ticks });
            if (_entries.Count > MaxEntries) // forget the oldest acknowledgments
            {
                foreach (var old in _entries.OrderBy(e => e.At).Take(_entries.Count - MaxEntries).ToList())
                {
                    _entries.Remove(old);
                    lock (_keys) _keys.Remove(Key(old.Path, old.Created));
                }
            }
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath));
                using (var ms = new MemoryStream())
                {
                    new DataContractJsonSerializer(typeof(List<Entry>)).WriteObject(ms, _entries);
                    JsonFiles.WriteAtomically(FilePath, ms.ToArray());
                }
            }
            catch (Exception ex) { Log.Info("Saving the acknowledged-files list failed: " + ex.Message); }
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// A file's NTFS identity (volume serial + file index), and finding the file again by it after it was moved or
    /// renamed on the same volume (Phase 7 decision A6). Null wherever the file system can't say (FAT, some shares).
    /// </summary>
    internal static class FileIdentity
    {
        public static string Of(string path)
        {
            try
            {
                using (var h = Open(path))
                {
                    if (h.IsInvalid || !GetFileInformationByHandle(h, out var info)) return null;
                    ulong index = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
                    return $"{info.dwVolumeSerialNumber:X8}:{index:X16}";
                }
            }
            catch { return null; }
        }

        /// <summary>
        /// Where the file with <paramref name="fileId"/> is now, looking on the drive <paramref name="oldPath"/> was on, and
        /// only if it's the same volume. Null if it's gone (deleted, or moved to another drive).
        /// </summary>
        public static string Find(string oldPath, string fileId)
        {
            try
            {
                if (string.IsNullOrEmpty(fileId)) return null;
                var parts = fileId.Split(':');
                if (parts.Length != 2) return null;
                uint serial = Convert.ToUInt32(parts[0], 16);
                ulong index = Convert.ToUInt64(parts[1], 16);
                string root = System.IO.Path.GetPathRoot(oldPath);
                if (string.IsNullOrEmpty(root)) return null;
                using (var hint = Open(root))
                {
                    if (hint.IsInvalid || !GetFileInformationByHandle(hint, out var rootInfo) || rootInfo.dwVolumeSerialNumber != serial) return null;
                    var desc = new FILE_ID_DESCRIPTOR { dwSize = (uint)Marshal.SizeOf<FILE_ID_DESCRIPTOR>(), Type = 0, FileId = (long)index };
                    using (var h = OpenFileById(hint, ref desc, 0, 7, IntPtr.Zero, FILE_FLAG_BACKUP_SEMANTICS))
                    {
                        if (h.IsInvalid) return null;
                        var sb = new System.Text.StringBuilder(1024);
                        uint n = GetFinalPathNameByHandle(h, sb, (uint)sb.Capacity, 0);
                        if (n == 0 || n >= sb.Capacity) return null;
                        string p = sb.ToString();
                        if (p.StartsWith(@"\\?\UNC\")) p = @"\\" + p.Substring(8);
                        else if (p.StartsWith(@"\\?\")) p = p.Substring(4);
                        // Deleting to the Recycle Bin is a rename on the same volume: that's "gone", not "moved".
                        return InHiddenPlace(p) ? null : p;
                    }
                }
            }
            catch { return null; }
        }

        /// <summary>True for paths in the Recycle Bin or under any hidden or system folder.</summary>
        private static bool InHiddenPlace(string path)
        {
            if (path.IndexOf(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            try
            {
                for (var d = new System.IO.DirectoryInfo(System.IO.Path.GetDirectoryName(path)); d != null && d.Parent != null; d = d.Parent)
                    if ((d.Attributes & (System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System)) != 0) return true;
            }
            catch { }
            return false;
        }

        private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

        private static SafeFileHandle Open(string path) =>
            CreateFile(path, 0 /* attributes only */, 7 /* share all */, IntPtr.Zero, 3 /* OPEN_EXISTING */, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);

        [StructLayout(LayoutKind.Sequential)]
        private struct BY_HANDLE_FILE_INFORMATION
        {
            public uint dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime, ftLastAccessTime, ftLastWriteTime;
            public uint dwVolumeSerialNumber, nFileSizeHigh, nFileSizeLow, nNumberOfLinks, nFileIndexHigh, nFileIndexLow;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct FILE_ID_DESCRIPTOR
        {
            [FieldOffset(0)] public uint dwSize;
            [FieldOffset(4)] public int Type;
            [FieldOffset(8)] public long FileId;
        }

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32", SetLastError = true)] private static extern bool GetFileInformationByHandle(SafeFileHandle h, out BY_HANDLE_FILE_INFORMATION info);
        [DllImport("kernel32", SetLastError = true)]
        private static extern SafeFileHandle OpenFileById(SafeFileHandle volumeHint, ref FILE_ID_DESCRIPTOR id, uint access, uint share, IntPtr security, uint flags);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle h, System.Text.StringBuilder path, uint size, uint flags);
    }
}
