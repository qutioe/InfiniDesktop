using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;

namespace InfiniDesktop.PluginSdk
{
    /// <summary>
    /// Phase 16 (docs/phase16-machine-areas-decisions.md): copying files between InfiniDesktop and an agent, over an "IDFT"
    /// connection (<see cref="AgentProtocol.FileMagic"/>, then the token block). Either side can be the sender:
    ///   sender → receiver: <see cref="TransferHeader"/> (how many entries, how many bytes);
    ///   receiver → sender: <see cref="TransferReply"/> (ready, or why not: switched off, no room, no such folder);
    ///   sender → receiver: each <see cref="TransferEntry"/>, a file's bytes right after it; then an entry with End set;
    ///   receiver → sender: the final <see cref="TransferReply"/> (the names saved, or what went wrong).
    /// Files are always copied. A name already taken in the target folder becomes "name (2)". Cutting the connection
    /// cancels: the file being written is deleted, the ones finished before it stay.
    /// </summary>
    public static class FileTransfer
    {
        public const int MaxEntries = 200000, MaxNameChars = 1024, MaxBlockBytes = 64 * 1024;

        /// <summary>Progress: bytes done, bytes in all.</summary>
        public delegate void Progress(long done, long total);

        // ───────────────────────── Sending ─────────────────────────

        /// <summary>The entries for <paramref name="paths"/> (files, and folders with everything in them), in sending order.</summary>
        public static List<(TransferEntry entry, string source)> Collect(IEnumerable<string> paths)
        {
            var list = new List<(TransferEntry, string)>();
            void Add(TransferEntry e, string source)
            {
                if (list.Count >= MaxEntries) throw new InvalidDataException($"more than {MaxEntries} files and folders");
                list.Add((e, source));
            }
            void AddFolder(string folder, string name)
            {
                Add(new TransferEntry { Name = name, Dir = true }, folder);
                foreach (var f in Directory.GetFiles(folder).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    Add(new TransferEntry { Name = name + "/" + Path.GetFileName(f), Size = new FileInfo(f).Length }, f);
                foreach (var d in Directory.GetDirectories(folder).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    if ((new DirectoryInfo(d).Attributes & FileAttributes.ReparsePoint) != 0) continue; // a junction could loop
                    AddFolder(d, name + "/" + Path.GetFileName(d));
                }
            }
            foreach (var p in paths)
            {
                string full = Path.GetFullPath(p).TrimEnd('\\');
                string name = Path.GetFileName(full);
                if (string.IsNullOrEmpty(name)) continue; // a drive root isn't sent whole
                if (Directory.Exists(full)) AddFolder(full, name);
                else if (File.Exists(full)) Add(new TransferEntry { Name = name, Size = new FileInfo(full).Length }, full);
            }
            return list;
        }

        /// <summary>
        /// Sends <paramref name="paths"/> on <paramref name="stream"/>. Returns the receiver's final answer (Ok, or the
        /// reason it failed). Throws if the connection breaks or <paramref name="cancel"/> fires (the caller closes it).
        /// </summary>
        public static TransferReply Send(Stream stream, IEnumerable<string> paths, Progress progress, CancellationToken cancel)
        {
            var entries = Collect(paths);
            long total = entries.Sum(e => e.entry.Size), done = 0;
            WriteJson(stream, new TransferHeader { Count = entries.Count, Bytes = total });
            var ready = ReadJson<TransferReply>(stream) ?? throw new IOException("the other computer closed the connection");
            if (!ready.Ok) return ready;
            var buffer = new byte[64 * 1024];
            bool ours = false; // the trouble is on this side: there's no answer to wait for
            progress?.Invoke(0, total);
            try
            {
                foreach (var (entry, source) in entries)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (EarlyReply(stream) is TransferReply early) return early;
                    if (entry.Dir) { WriteJson(stream, entry); continue; }
                    FileStream opened;
                    try { opened = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        ours = true;
                        throw new IOException($"{entry.Name} can't be read ({ex.Message})", ex);
                    }
                    using (var file = opened)
                    {
                        entry.Size = file.Length; // it may have grown or shrunk since it was listed
                        WriteJson(stream, entry);
                        long left = entry.Size;
                        while (left > 0)
                        {
                            cancel.ThrowIfCancellationRequested();
                            int n = file.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                            if (n <= 0) { ours = true; throw new IOException($"{entry.Name} got shorter while it was sent"); }
                            stream.Write(buffer, 0, n);
                            left -= n;
                            done += n;
                            progress?.Invoke(done, Math.Max(total, done));
                            if (EarlyReply(stream) is TransferReply stop) return stop; // the receiver gave up: its reason
                        }
                    }
                }
            }
            catch (IOException) when (!ours && TryReadReply(stream) is TransferReply late) { return late; } // it answered just before it closed
            WriteJson(stream, new TransferEntry { End = true });
            stream.Flush();
            return ReadJson<TransferReply>(stream) ?? throw new IOException("the other computer didn't confirm");
        }

        /// <summary>The receiver only speaks mid-copy to give up: if it has, its reply (with why).</summary>
        private static TransferReply EarlyReply(Stream stream) =>
            stream is System.Net.Sockets.NetworkStream ns && ns.DataAvailable ? TryReadReply(stream) : null;

        private static TransferReply TryReadReply(Stream stream)
        {
            try { return ReadJson<TransferReply>(stream); } catch { return null; }
        }

        /// <summary>After giving up: reads and drops what the sender still sends (it stops once it sees the reply), up to 10 s.</summary>
        private static void Drain(Stream stream)
        {
            var until = DateTime.UtcNow.AddSeconds(10);
            var buffer = new byte[64 * 1024];
            try
            {
                if (stream.CanTimeout) stream.ReadTimeout = 2000;
                while (DateTime.UtcNow < until && stream.Read(buffer, 0, buffer.Length) > 0) { }
            }
            catch { }
        }

        // ───────────────────────── Receiving ─────────────────────────

        /// <summary>
        /// Receives into <paramref name="folder"/>, or refuses with <paramref name="refuse"/> (a reason) without reading
        /// further. Returns the top-level names saved. Always answers the sender when it can.
        /// </summary>
        public static List<string> Receive(Stream stream, string folder, string refuse, Progress progress)
        {
            var header = ReadJson<TransferHeader>(stream) ?? throw new IOException("the other computer closed the connection");
            string problem = refuse ?? CheckTarget(folder, header.Bytes);
            if (header.Count < 0 || header.Count > MaxEntries) problem = problem ?? "too many files";
            if (problem != null) { WriteJson(stream, new TransferReply { Reason = problem }); return new List<string>(); }
            WriteJson(stream, new TransferReply { Ok = true });

            string root = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
            var tops = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // top-level name sent → name saved
            var saved = new List<string>();
            var buffer = new byte[64 * 1024];
            long done = 0, total = Math.Max(0, header.Bytes);
            progress?.Invoke(0, total);
            try
            {
                for (int count = 0; ; count++)
                {
                    var e = ReadJson<TransferEntry>(stream) ?? throw new IOException("the connection ended early");
                    if (e.End) break;
                    if (count >= MaxEntries || e.Size < 0) throw new InvalidDataException("bad entry");
                    var parts = SafeParts(e.Name);
                    // A top-level file always gets a name of its own (two sent files may share one); a folder's contents
                    // follow wherever the folder itself was saved.
                    bool topFile = parts.Length == 1 && !e.Dir;
                    if (topFile || !tops.TryGetValue(parts[0], out var top))
                    {
                        top = UniqueName(root, parts[0]);
                        tops[parts[0]] = top;
                        saved.Add(top);
                    }
                    parts[0] = top;
                    string path = Path.GetFullPath(root + string.Join("\\", parts));
                    if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("a name points outside the folder");
                    if (e.Dir) { Directory.CreateDirectory(path); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    bool finished = false;
                    try
                    {
                        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            long left = e.Size;
                            while (left > 0)
                            {
                                int n = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                                if (n <= 0) throw new IOException("the connection ended in the middle of " + Path.GetFileName(path));
                                file.Write(buffer, 0, n);
                                left -= n;
                                done += n;
                                progress?.Invoke(done, Math.Max(total, done));
                            }
                        }
                        finished = true;
                    }
                    finally { if (!finished) try { File.Delete(path); } catch { } } // a half file is worse than none
                }
            }
            catch (Exception ex)
            {
                try { WriteJson(stream, new TransferReply { Reason = ex.Message, Saved = saved }); } catch { }
                Drain(stream); // so its answer is read, not lost to a reset while the sender is still sending
                throw;
            }
            WriteJson(stream, new TransferReply { Ok = true, Saved = saved });
            return saved;
        }

        /// <summary>Why <paramref name="folder"/> can't take <paramref name="bytes"/>, or null if it can.</summary>
        public static string CheckTarget(string folder, long bytes)
        {
            try
            {
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return $"the folder {folder} isn't there";
                string root = Path.GetPathRoot(Path.GetFullPath(folder));
                if (root != null && root.Length <= 3)
                {
                    var drive = new DriveInfo(root);
                    if (drive.IsReady && drive.AvailableFreeSpace < bytes)
                        return $"there isn't room on {root.TrimEnd('\\')} ({FormatBytes(drive.AvailableFreeSpace)} free, {FormatBytes(bytes)} needed)";
                }
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }

        private static readonly HashSet<string> Reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
              "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

        /// <summary>A sent name ("folder/sub/file.txt") as safe path parts: no "..", no drive or root, no characters Windows refuses.</summary>
        public static string[] SafeParts(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaxNameChars) throw new InvalidDataException("bad name");
            var invalid = Path.GetInvalidFileNameChars();
            var parts = name.Split('/', '\\').Select(p =>
            {
                var s = new string(p.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray()).Trim().TrimEnd('.');
                if (s.Length == 0 || s == "." || s == "..") throw new InvalidDataException("bad name: " + name);
                if (Reserved.Contains(Path.GetFileNameWithoutExtension(s))) s = "_" + s;
                return s;
            }).ToArray();
            if (parts.Length == 0) throw new InvalidDataException("bad name");
            return parts;
        }

        /// <summary>"name.ext", or "name (2).ext" and so on if that's taken in <paramref name="root"/>.</summary>
        public static string UniqueName(string root, string name)
        {
            bool Taken(string n) => File.Exists(Path.Combine(root, n)) || Directory.Exists(Path.Combine(root, n));
            if (!Taken(name)) return name;
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            for (int i = 2; ; i++)
            {
                string n = $"{stem} ({i}){ext}";
                if (!Taken(n)) return n;
            }
        }

        /// <summary>"“name”" for one item, "N items" for more (notices and headers).</summary>
        public static string Describe(IReadOnlyList<string> names) => names.Count == 1 ? "“" + names[0] + "”" : $"{names.Count} items";

        public static string FormatBytes(long bytes)
        {
            if (bytes >= 1L << 30) return $"{bytes / (double)(1L << 30):0.#} GB";
            if (bytes >= 1L << 20) return $"{bytes / (double)(1L << 20):0.#} MB";
            if (bytes >= 1L << 10) return $"{bytes / 1024.0:0} KB";
            return $"{bytes} bytes";
        }

        /// <summary>The user's Downloads folder (Windows' own setting, which may have been moved).</summary>
        public static string Downloads()
        {
            try
            {
                var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
                if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out IntPtr p) == 0)
                    try { return Marshal.PtrToStringUni(p); }
                    finally { Marshal.FreeCoTaskMem(p); }
            }
            catch { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }

        [DllImport("shell32.dll")]
        private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

        // ───────────────────────── Blocks ─────────────────────────

        public static void WriteJson<T>(Stream stream, T value)
        {
            using (var ms = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(T)).WriteObject(ms, value);
                AgentProtocol.WriteBlock(stream, ms.ToArray());
            }
        }

        public static T ReadJson<T>(Stream stream) where T : class
        {
            var bytes = AgentProtocol.ReadBlock(stream, MaxBlockBytes);
            if (bytes == null) return null;
            using (var ms = new MemoryStream(bytes)) return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(ms);
        }
    }

    [DataContract]
    public sealed class TransferHeader
    {
        [DataMember] public int Count;
        [DataMember] public long Bytes;
    }

    [DataContract]
    public sealed class TransferEntry
    {
        /// <summary>The path relative to the target folder, '/' between its parts.</summary>
        [DataMember(EmitDefaultValue = false)] public string Name;
        [DataMember(EmitDefaultValue = false)] public long Size;
        [DataMember(EmitDefaultValue = false)] public bool Dir;
        [DataMember(EmitDefaultValue = false)] public bool End;
    }

    [DataContract]
    public sealed class TransferReply
    {
        [DataMember(EmitDefaultValue = false)] public bool Ok;
        [DataMember(EmitDefaultValue = false)] public string Reason;
        /// <summary>The top-level names as saved (a taken name gets " (2)").</summary>
        [DataMember(EmitDefaultValue = false)] public List<string> Saved;
    }

    // ───────────────────────── Health (#50) ─────────────────────────

    /// <summary>A computer's health line for its machine area: CPU and memory in use, the system drive's free space, uptime.</summary>
    [DataContract]
    public sealed class HealthInfo
    {
        [DataMember(EmitDefaultValue = false)] public int Cpu;       // percent
        [DataMember(EmitDefaultValue = false)] public int Memory;    // percent
        [DataMember(EmitDefaultValue = false)] public string Disk;   // "C:"
        [DataMember(EmitDefaultValue = false)] public long DiskFree; // bytes
        [DataMember(EmitDefaultValue = false)] public long Uptime;   // seconds

        /// <summary>"CPU 12% · RAM 61% · C: 210 GB free · up 3 d"</summary>
        public string Line()
        {
            var parts = new List<string> { $"CPU {Clamp(Cpu)}%", $"RAM {Clamp(Memory)}%" };
            if (!string.IsNullOrEmpty(Disk)) parts.Add($"{Clean(Disk)} {FileTransfer.FormatBytes(Math.Max(0, DiskFree))} free");
            if (Uptime > 0)
                parts.Add(Uptime < 3600 ? $"up {Uptime / 60} min" : Uptime < 86400 ? $"up {Uptime / 3600} h" : $"up {Uptime / 86400} d");
            return string.Join(" · ", parts);
        }

        private static int Clamp(int v) => Math.Max(0, Math.Min(100, v));
        private static string Clean(string s) => s.Length > 4 ? s.Substring(0, 4) : s;
    }

    /// <summary>Samples this computer's <see cref="HealthInfo"/>. CPU is the average since the previous sample.</summary>
    public sealed class HealthSampler
    {
        private long _idle, _kernel, _user;

        public HealthSampler() { Times(out _idle, out _kernel, out _user); }

        public HealthInfo Sample()
        {
            var h = new HealthInfo();
            if (Times(out long idle, out long kernel, out long user))
            {
                long busy = kernel - _kernel + (user - _user), idleD = idle - _idle; // kernel time includes idle time
                h.Cpu = busy > 0 ? (int)Math.Round(100.0 * (busy - idleD) / busy) : 0;
                (_idle, _kernel, _user) = (idle, kernel, user);
            }
            var mem = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref mem)) h.Memory = (int)mem.MemoryLoad;
            try
            {
                string root = Path.GetPathRoot(Environment.SystemDirectory);
                var d = new DriveInfo(root);
                if (d.IsReady) { h.Disk = root.TrimEnd('\\'); h.DiskFree = d.AvailableFreeSpace; }
            }
            catch { }
            h.Uptime = (long)(GetTickCount64() / 1000);
            return h;
        }

        private static bool Times(out long idle, out long kernel, out long user)
        {
            bool ok = GetSystemTimes(out var i, out var k, out var u);
            idle = i; kernel = k; user = u;
            return ok;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint Length, MemoryLoad;
            public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);
        [DllImport("kernel32.dll")] private static extern ulong GetTickCount64();
    }
}
