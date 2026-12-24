using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

namespace InfiniDesktop.Updater
{
    /// <summary>Unpacking a package and putting its files in place, all of them or none (0.5).</summary>
    internal static class Package
    {
        internal static Action<string> Log = _ => { };

        /// <summary>The package's files, unpacked into <paramref name="to"/>. Returns their paths within it.</summary>
        internal static List<string> Unpack(string zip, string root, string to)
        {
            var files = new List<string>();
            Directory.CreateDirectory(to);
            string inside = Path.GetFullPath(to).TrimEnd('\\') + "\\";
            using (var archive = ZipFile.OpenRead(zip))
                foreach (var entry in archive.Entries)
                {
                    string name = entry.FullName.Replace('\\', '/');
                    if (!name.StartsWith(root, StringComparison.OrdinalIgnoreCase) || name.EndsWith("/") || entry.Name.Length == 0) continue;
                    string rel = name.Substring(root.Length).Replace('/', '\\');
                    string target = Path.GetFullPath(Path.Combine(to, rel));
                    if (!target.StartsWith(inside, StringComparison.OrdinalIgnoreCase)) continue; // never outside the folder
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    entry.ExtractToFile(target, overwrite: true);
                    files.Add(target.Substring(inside.Length));
                }
            return files;
        }

        /// <summary>
        /// Puts the unpacked files in place, the ones they replace going to <paramref name="before"/>. If one can't be
        /// replaced, everything goes back as it was: never half of one version and half of another.
        /// </summary>
        internal static void Exchange(List<string> files, string fresh, string folder, string before, int attempts = 20)
        {
            RemoveFolder(before); // left by an update whose files couldn't be put back; the new ones are all here now
            var done = new List<(string rel, bool replaced)>();
            try
            {
                foreach (var rel in files)
                {
                    string target = Path.Combine(folder, rel), old = Path.Combine(before, rel);
                    bool exists = File.Exists(target);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    if (exists)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(old));
                        Retry(() => File.Move(target, old), attempts);
                    }
                    done.Add((rel, exists));
                    Retry(() => File.Move(Path.Combine(fresh, rel), target), attempts);
                }
                RemoveFolder(before);
            }
            catch (Exception ex)
            {
                Log("Putting the old files back: " + ex.Message);
                foreach (var (rel, replaced) in Enumerable.Reverse(done))
                {
                    string target = Path.Combine(folder, rel);
                    Retry(() => { if (File.Exists(target)) File.Delete(target); if (replaced) File.Move(Path.Combine(before, rel), target); }, attempts);
                }
                RemoveFolder(before); // (kept if one couldn't be put back: that throws)
                throw;
            }
        }

        /// <summary>Tries again while a file is briefly locked (antivirus, a program still closing).</summary>
        private static void Retry(Action action, int attempts)
        {
            for (int attempt = 1; ; attempt++)
            {
                try { action(); return; }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < attempts) { Thread.Sleep(250); }
            }
        }

        /// <summary>One of the updater's own working folders (.update-new, .update-old).</summary>
        internal static void RemoveFolder(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Log($"Couldn't remove {path}: {ex.Message}"); }
        }
    }
}
