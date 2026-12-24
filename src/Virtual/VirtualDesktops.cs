using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using InfiniDesktop.Folder;

namespace InfiniDesktop.Virtual
{
    /// <summary>
    /// How a virtual desktop is named wherever a folder path would be (navigation, history, portals, the preview):
    /// "vd:" followed by its id. Real paths never look like that ("vd:" isn't a drive).
    /// </summary>
    internal static class VirtualPaths
    {
        public const string Prefix = "vd:";

        public static bool IsVirtual(string path) => path != null && path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

        public static string For(string id) => Prefix + id;

        public static string IdOf(string path) => IsVirtual(path) ? path.Substring(Prefix.Length) : null;
    }

    /// <summary>A hand-picked member (Phase 7 decision A3): the file, and its NTFS identity so a move can be followed (A6).</summary>
    [DataContract]
    internal sealed class MemberRecord
    {
        [DataMember(Order = 0)] public string Path;
        /// <summary>"volumeSerial:fileIndex" in hex, or null if it couldn't be read (a network share, FAT…).</summary>
        [DataMember(Order = 1, EmitDefaultValue = false)] public string FileId;
    }

    /// <summary>
    /// A membership rule (Phase 7 decisions B1–B4, C1–C2): the files in these folders whose names match, modified (or,
    /// for a new-files bin, created) recently enough, newest first, at most <see cref="MaxCount"/>. On a folder desktop
    /// a zone's rule looks at that folder only (D2), and <see cref="Folders"/> is ignored.
    /// </summary>
    [DataContract]
    internal sealed class RuleRecord
    {
        public const int Limit = 500, Depth = 3;

        [DataMember(Order = 0)] public string Id = Guid.NewGuid().ToString("N").Substring(0, 8);
        [DataMember(Order = 1)] public string Name;
        [DataMember(Order = 2)] public List<string> Folders = new List<string>();
        [DataMember(Order = 3)] public bool Subfolders;
        /// <summary>Name patterns separated by ';' or ',' (e.g. "*.pdf; report*"; a bare "pdf" means "*.pdf"). Empty = every file.</summary>
        [DataMember(Order = 4)] public string Patterns = "";
        /// <summary>Only files modified within this many days; 0 = any age. (Not used by new-files bins, which go by creation time.)</summary>
        [DataMember(Order = 5)] public double ModifiedWithinDays;
        [DataMember(Order = 6)] public int MaxCount = 200;
        /// <summary>A new-files bin (§7.1): files count while they're new, with the expiry below (C1).</summary>
        [DataMember(Order = 7)] public bool NewFiles;
        /// <summary>"Acknowledged", "Days" or "Either" (C1; default Either).</summary>
        [DataMember(Order = 8)] public string Expiry = "Either";
        [DataMember(Order = 9)] public double Days = 7;
        /// <summary>Virtual desktops: lay matches out in this zone (B3), or null for an area of their own.</summary>
        [DataMember(Order = 10, EmitDefaultValue = false)] public string ZoneId;
        /// <summary>Files taken out by hand (dragged out of a rule zone, D1; or removed from a virtual desktop).</summary>
        [DataMember(Order = 11)] public List<string> Excluded = new List<string>();
        /// <summary>When the rule was made (UTC ticks): an "only when acknowledged" bin counts files created after it.</summary>
        [DataMember(Order = 12)] public long CreatedTicks = DateTime.UtcNow.Ticks;

        /// <summary>A copy for evaluating on another thread (its lists are copied too).</summary>
        public RuleRecord Snapshot()
        {
            var c = (RuleRecord)MemberwiseClone();
            c.Folders = new List<string>(Folders ?? new List<string>());
            c.Excluded = new List<string>(Excluded ?? new List<string>());
            return c;
        }

        public RuleRecord Sanitized()
        {
            Folders = (Folders ?? new List<string>()).Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
            Excluded = Excluded ?? new List<string>();
            Patterns = Patterns ?? "";
            if (Expiry != "Acknowledged" && Expiry != "Days") Expiry = "Either";
            if (double.IsNaN(Days) || Days <= 0) Days = 7;
            if (double.IsNaN(ModifiedWithinDays) || ModifiedWithinDays < 0) ModifiedWithinDays = 0;
            MaxCount = Math.Max(1, Math.Min(Limit, MaxCount <= 0 ? 200 : MaxCount));
            if (string.IsNullOrEmpty(Id)) Id = Guid.NewGuid().ToString("N").Substring(0, 8);
            if (CreatedTicks <= 0) CreatedTicks = DateTime.UtcNow.Ticks;
            return this;
        }

        [OnDeserializing]
        private void OnDeserializing(StreamingContext _)
        {
            Folders = new List<string>(); Patterns = ""; MaxCount = 200; Expiry = "Either"; Days = 7; Excluded = new List<string>();
        }
    }

    /// <summary>One virtual desktop's file: its name, where it sits, its members and rules, and the usual layout.</summary>
    [DataContract]
    internal sealed class VirtualDesktopRecord
    {
        [DataMember(Order = 0)] public int Version = 1;
        [DataMember(Order = 1)] public string Id;
        [DataMember(Order = 2)] public string Name;
        /// <summary>The folder it lives in (A1), or null for the top-level stack.</summary>
        [DataMember(Order = 3)] public string Parent;
        [DataMember(Order = 4)] public List<MemberRecord> Members = new List<MemberRecord>();
        [DataMember(Order = 5)] public List<RuleRecord> Rules = new List<RuleRecord>();
        /// <summary>Camera, icon positions (keyed by full path), zones, portals, plugins, bookmarks, toolbar: as for folders.</summary>
        [DataMember(Order = 6)] public FolderLayout Layout = new FolderLayout();
        /// <summary>Phase 17: shown in Explorer's Send to, which adds references here.</summary>
        [DataMember(Order = 7, EmitDefaultValue = false)] public bool SendTo;

        public VirtualDesktopRecord Sanitized()
        {
            Members = (Members ?? new List<MemberRecord>()).Where(m => m != null && !string.IsNullOrWhiteSpace(m.Path)).ToList();
            Rules = (Rules ?? new List<RuleRecord>()).Where(r => r != null).Select(r => r.Sanitized()).ToList();
            Layout = Layout ?? new FolderLayout();
            Layout.Items = Layout.Items ?? new List<ItemRecord>();
            if (string.IsNullOrWhiteSpace(Name)) Name = "Virtual desktop";
            return this;
        }
    }

    /// <summary>
    /// All virtual desktops (Phase 7 decision A2): one JSON file each in <c>%LOCALAPPDATA%\InfiniDesktop\virtual\</c>.
    /// Loaded once and kept in memory; UI thread only.
    /// </summary>
    internal sealed class VirtualDesktopStore
    {
        public static string DefaultDirectory =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "virtual");

        private readonly string _dir;
        private readonly Dictionary<string, VirtualDesktopRecord> _all = new Dictionary<string, VirtualDesktopRecord>(StringComparer.OrdinalIgnoreCase);

        /// <summary>A desktop was created, renamed, moved, or deleted (not raised for layout or member saves).</summary>
        public event Action Changed;

        public VirtualDesktopStore(string directory = null)
        {
            _dir = directory ?? DefaultDirectory;
            try
            {
                if (Directory.Exists(_dir))
                    foreach (var file in Directory.EnumerateFiles(_dir, "*.json"))
                    {
                        try
                        {
                            VirtualDesktopRecord rec;
                            using (var s = JsonFiles.OpenRead(file)) { JsonFiles.RequireComplete(s); rec = (VirtualDesktopRecord)Serializer().ReadObject(s); }
                            rec.Id = Path.GetFileNameWithoutExtension(file); // the file name is the identity
                            _all[rec.Id] = rec.Sanitized();
                        }
                        catch (Exception ex)
                        {
                            Log.Info($"Virtual desktop {Path.GetFileName(file)} unreadable ({ex.Message}); kept aside as .bad");
                            try { File.Copy(file, file + ".bad", true); } catch { }
                        }
                    }
            }
            catch (Exception ex) { Log.Info("Listing virtual desktops failed: " + ex.Message); }
            Log.Info($"Virtual desktops: {_all.Count}");
        }

        public IReadOnlyList<VirtualDesktopRecord> All => _all.Values.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

        public VirtualDesktopRecord Get(string pathOrId)
        {
            string id = VirtualPaths.IdOf(pathOrId) ?? pathOrId;
            return id != null && _all.TryGetValue(id, out var r) ? r : null;
        }

        public bool Exists(string path) => Get(path) != null;

        /// <summary>Top-level ones, plus any whose folder is gone (renamed, moved, deleted): they'd be unreachable otherwise.</summary>
        public IEnumerable<VirtualDesktopRecord> TopLevel => All.Where(r => r.Parent == null || !NetworkPaths.DirectoryExists(r.Parent));

        /// <summary>The folder a desktop lives in, or null at the top level (also when that folder is gone).</summary>
        public string ParentOf(string pathOrId) => Get(pathOrId)?.Parent is string p && NetworkPaths.DirectoryExists(p) ? p : null;

        /// <summary>The virtual desktops that live in <paramref name="folder"/> (A1).</summary>
        public IEnumerable<VirtualDesktopRecord> ChildrenOf(string folder) =>
            All.Where(r => r.Parent != null && string.Equals(Norm(r.Parent), Norm(folder), StringComparison.OrdinalIgnoreCase));

        private static string Norm(string p)
        {
            try { var full = Path.GetFullPath(p); return full.Length > 3 ? full.TrimEnd('\\') : full; } catch { return p; }
        }

        public VirtualDesktopRecord Create(string name, string parent, Action<VirtualDesktopRecord> setup = null)
        {
            var rec = new VirtualDesktopRecord { Id = Guid.NewGuid().ToString("N").Substring(0, 12), Name = string.IsNullOrWhiteSpace(name) ? "Virtual desktop" : name.Trim(), Parent = parent };
            setup?.Invoke(rec);
            _all[rec.Id] = rec.Sanitized();
            Save(rec);
            Log.Info($"Virtual desktop created: {rec.Name} ({rec.Id}){(parent != null ? " in " + parent : "")}");
            Changed?.Invoke();
            return rec;
        }

        public void Rename(string pathOrId, string name)
        {
            var rec = Get(pathOrId);
            if (rec == null || string.IsNullOrWhiteSpace(name)) return;
            rec.Name = name.Trim();
            Save(rec);
            Changed?.Invoke();
        }

        public void Delete(string pathOrId)
        {
            var rec = Get(pathOrId);
            if (rec == null) return;
            _all.Remove(rec.Id);
            try { File.Delete(PathFor(rec.Id)); } catch (Exception ex) { Log.Info("Deleting a virtual desktop's file failed: " + ex.Message); }
            Log.Info($"Virtual desktop deleted: {rec.Name} ({rec.Id})");
            Changed?.Invoke();
        }

        /// <summary>Writes one desktop's file (temp file, then replace, like folder layouts).</summary>
        public void Save(VirtualDesktopRecord rec)
        {
            try
            {
                Directory.CreateDirectory(_dir);
                byte[] json;
                using (var ms = new MemoryStream())
                {
                    using (var w = JsonReaderWriterFactory.CreateJsonWriter(ms, Encoding.UTF8, ownsStream: false, indent: true))
                        Serializer().WriteObject(w, rec);
                    json = ms.ToArray();
                }
                JsonFiles.WriteAtomically(PathFor(rec.Id), json);
            }
            catch (Exception ex) { Log.Info($"Saving virtual desktop {rec.Name} failed: {ex.Message}"); }
        }

        private string PathFor(string id) => Path.Combine(_dir, id + ".json");

        private static DataContractJsonSerializer Serializer() =>
            new DataContractJsonSerializer(typeof(VirtualDesktopRecord), new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });
    }
}
