using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using InfiniDesktop.Canvas;

namespace InfiniDesktop.Navigation
{
    /// <summary>
    /// #28 (Phase 21, docs/phase21-bookmarks-surface-decisions.md): a view link, a small ".infiniview" file whose icon
    /// goes to a saved view (a canvas rectangle) of this desktop or another one. A real file, so it syncs with its folder
    /// and shows in Explorer, where double-clicking it opens InfiniDesktop there ("InfiniDesktop.exe --view file").
    ///
    /// The desktop is stored so that the link keeps working on another computer (Resilio, #47): empty when it's the
    /// folder the link is in, and with %USERPROFILE% for anything under the user's profile.
    /// </summary>
    internal static class ViewLink
    {
        public const string Extension = ".infiniview";

        [DataContract]
        private sealed class Record
        {
            [DataMember(Order = 0)] public string Name;
            [DataMember(Order = 1)] public string Desktop;
            [DataMember(Order = 2)] public double X;
            [DataMember(Order = 3)] public double Y;
            [DataMember(Order = 4)] public double Width;
            [DataMember(Order = 5)] public double Height;
        }

        public static bool Is(string path) => path != null && path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

        /// <summary>A free path for a link named <paramref name="name"/> in <paramref name="folder"/> ("View 1.infiniview",
        /// "View 1 (2).infiniview"…).</summary>
        public static string FreePath(string folder, string name)
        {
            string baseName = SafeName(name);
            string path = Path.Combine(folder, baseName + Extension);
            for (int n = 2; File.Exists(path) || Directory.Exists(path); n++) path = Path.Combine(folder, $"{baseName} ({n}){Extension}");
            return path;
        }

        /// <summary>Writes a link to <paramref name="rect"/> of <paramref name="desktop"/> at <paramref name="path"/>.</summary>
        public static void Write(string path, string name, string desktop, CanvasRect rect)
        {
            string folder = Path.GetDirectoryName(Path.GetFullPath(path));
            var r = new Record { Name = name, Desktop = Portable(desktop, folder), X = Math.Round(rect.X), Y = Math.Round(rect.Y), Width = Math.Round(rect.Width), Height = Math.Round(rect.Height) };
            using (var ms = new MemoryStream())
            {
                using (var writer = JsonReaderWriterFactory.CreateJsonWriter(ms, Encoding.UTF8, ownsStream: false, indent: true))
                    new DataContractJsonSerializer(typeof(Record)).WriteObject(writer, r);
                File.WriteAllBytes(path, ms.ToArray());
            }
        }

        /// <summary>The link's view: its name, the desktop (resolved for this computer) and the rectangle; null if unreadable.</summary>
        public static (string name, string desktop, CanvasRect rect)? Read(string path)
        {
            try
            {
                Record r;
                using (var stream = JsonFiles.OpenRead(path))
                    r = (Record)new DataContractJsonSerializer(typeof(Record)).ReadObject(stream);
                if (r == null || !(r.Width > 0 && r.Height > 0) || double.IsNaN(r.X + r.Y) || double.IsInfinity(r.X + r.Y + r.Width + r.Height)) return null;
                string desktop = Resolve(r.Desktop, Path.GetDirectoryName(Path.GetFullPath(path)));
                string name = string.IsNullOrWhiteSpace(r.Name) ? Path.GetFileNameWithoutExtension(path) : r.Name;
                return (name, desktop, new CanvasRect(r.X, r.Y, r.Width, r.Height));
            }
            catch (Exception ex)
            {
                Log.Info($"View link {path} unreadable: {ex.Message}");
                return null;
            }
        }

        private const string Profile = "%USERPROFILE%";

        /// <summary>How a desktop is written into a link in <paramref name="linkFolder"/>.</summary>
        internal static string Portable(string desktop, string linkFolder)
        {
            if (string.IsNullOrEmpty(desktop) || NavigationModel.Same(desktop, linkFolder)) return "";
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
            if (profile.Length > 0 && (NavigationModel.Same(desktop, profile) || desktop.StartsWith(profile + "\\", StringComparison.OrdinalIgnoreCase)))
                return Profile + desktop.Substring(profile.Length);
            return desktop;
        }

        /// <summary>The desktop a link in <paramref name="linkFolder"/> means on this computer.</summary>
        internal static string Resolve(string stored, string linkFolder)
        {
            if (string.IsNullOrEmpty(stored)) return linkFolder;
            if (stored.StartsWith(Profile, StringComparison.OrdinalIgnoreCase))
                return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\') + stored.Substring(Profile.Length);
            return stored;
        }

        private static string SafeName(string name)
        {
            var sb = new StringBuilder();
            foreach (char c in (name ?? "").Trim()) sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 ? '_' : c);
            string s = sb.ToString().Trim().TrimEnd('.');
            if (s.Length > 80) s = s.Substring(0, 80).Trim();
            return s.Length == 0 ? "View" : s;
        }
    }
}
