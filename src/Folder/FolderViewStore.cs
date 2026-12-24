using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace InfiniDesktop.Folder
{
    /// <summary>
    /// #47 (Phase 15, docs/phase15-computers-decisions.md): where one computer is looking on a desktop (its camera, and
    /// its portals' views). Kept apart from the shared layout so a desktop folder synced between computers (Resilio Sync)
    /// only changes when its layout does, and each computer keeps its own view.
    /// </summary>
    [DataContract]
    internal sealed class FolderView
    {
        [DataMember(Order = 0)] public string Computer;
        [DataMember(Order = 1, EmitDefaultValue = false)] public double? CameraX;
        [DataMember(Order = 2, EmitDefaultValue = false)] public double? CameraY;
        [DataMember(Order = 3, EmitDefaultValue = false)] public List<PortalView> Portals;
        /// <summary>#49 (Phase 26): the view's size in canvas units, so other computers can draw where this one looks.</summary>
        [DataMember(Order = 4, EmitDefaultValue = false)] public double? ViewWidth;
        [DataMember(Order = 5, EmitDefaultValue = false)] public double? ViewHeight;

        public PortalView PortalFor(string target) =>
            Portals?.FirstOrDefault(p => p != null && string.Equals(p.Target, target, StringComparison.OrdinalIgnoreCase));
    }

    [DataContract]
    internal sealed class PortalView
    {
        [DataMember(Order = 0)] public string Target;
        [DataMember(Order = 1)] public double CameraX;
        [DataMember(Order = 2)] public double CameraY;
    }

    /// <summary>
    /// Reads and writes <see cref="FolderView"/>s: in the desktop folder, in <c>.infinidesktop.views\COMPUTER.json</c>
    /// (hidden, so it never shows as an icon; each computer writes only its own file, so a sync never conflicts), or,
    /// for desktops that can't hold their own files (C:\, virtual desktops), in this computer's own store.
    /// </summary>
    internal static class FolderViewStore
    {
        public const string DirectoryName = ".infinidesktop.views";

        /// <summary>This computer's name as it's written into file names. Overridable for tests.</summary>
        public static string Computer = Environment.MachineName;

        /// <summary>Where this computer's views of desktops without their own folder go. Overridable for tests.</summary>
        public static string LocalDirectory =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "views");

        public static string InFolderPath(string folder) => Path.Combine(folder, DirectoryName, SafeName(Computer) + ".json");

        /// <summary>#49: the other computers' view files in a desktop folder (not this computer's own); none if it has none.</summary>
        public static List<string> OtherComputersFiles(string folder)
        {
            var list = new List<string>();
            try
            {
                string dir = Path.Combine(folder, DirectoryName);
                if (!Directory.Exists(dir)) return list;
                string own = SafeName(Computer) + ".json";
                foreach (string f in Directory.GetFiles(dir, "*.json"))
                    if (!string.Equals(Path.GetFileName(f), own, StringComparison.OrdinalIgnoreCase)) list.Add(f);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException) { }
            return list;
        }

        /// <summary>This computer's own store, keyed by the desktop (a folder path, or a virtual desktop's "vd:" path).</summary>
        public static string LocalPath(string desktopId)
        {
            string normalized = (desktopId ?? "").TrimEnd(Path.DirectorySeparatorChar).ToLowerInvariant();
            string hash;
            using (var sha = System.Security.Cryptography.SHA1.Create())
                hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(normalized))).Replace("-", "").Substring(0, 16);
            return Path.Combine(LocalDirectory, hash + ".json");
        }

        public static FolderView Load(string path)
        {
            if (path == null || !File.Exists(path)) return null;
            try
            {
                using (var stream = JsonFiles.OpenRead(path))
                {
                    var view = (FolderView)Serializer().ReadObject(stream);
                    if (view.CameraX is double x && (double.IsNaN(x) || double.IsInfinity(x))) view.CameraX = null;
                    if (view.CameraY is double y && (double.IsNaN(y) || double.IsInfinity(y))) view.CameraY = null;
                    if (!(view.ViewWidth is double w && w > 0 && w < 1e6)) view.ViewWidth = null;
                    if (!(view.ViewHeight is double h && h > 0 && h < 1e6)) view.ViewHeight = null;
                    view.Portals?.RemoveAll(p => p == null || string.IsNullOrEmpty(p.Target) || double.IsNaN(p.CameraX) || double.IsNaN(p.CameraY));
                    return view;
                }
            }
            catch (Exception ex)
            {
                Log.Info($"View file {path} unreadable ({ex.Message}); starting from the desktop's own view");
                return null;
            }
        }

        /// <summary>Writes the view (temp file, then replace). False if it couldn't (e.g. the folder is read-only).</summary>
        public static bool Save(string path, FolderView view, bool hiddenDirectory)
        {
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir))
                {
                    var info = Directory.CreateDirectory(dir);
                    if (hiddenDirectory) info.Attributes |= FileAttributes.Hidden | FileAttributes.System;
                }
                byte[] json;
                using (var ms = new MemoryStream())
                {
                    using (var writer = JsonReaderWriterFactory.CreateJsonWriter(ms, Encoding.UTF8, ownsStream: false, indent: true))
                        Serializer().WriteObject(writer, view);
                    json = ms.ToArray();
                }
                if (File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(json)) return true; // unchanged: don't touch it (nothing to sync)
                JsonFiles.WriteAtomically(path, json); // temp file, then replace; no temp file left behind to be synced
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Info($"Can't write the view file {path} ({ex.Message})");
                return false;
            }
        }

        private static string SafeName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return string.IsNullOrWhiteSpace(name) ? "computer" : name;
        }

        private static DataContractJsonSerializer Serializer() =>
            new DataContractJsonSerializer(typeof(FolderView), new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });
    }
}
