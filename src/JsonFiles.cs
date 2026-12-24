using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace InfiniDesktop
{
    /// <summary>
    /// Reading and writing our JSON files the way they're actually met: saved by hand with a byte-order mark, locked for a
    /// moment by a sync tool or antivirus, or cut short by a crash (Phase 32, docs/phase32-data-safety-decisions.md).
    /// </summary>
    internal static class JsonFiles
    {
        /// <summary>How many times a locked file is tried, and the pause between tries (about a quarter second in all).</summary>
        public static int Attempts = 6;
        public static int PauseMs = 50;

        /// <summary>
        /// The file's bytes as a stream, without a UTF-8 byte-order mark. Notepad and PowerShell save UTF-8 with one, and
        /// DataContractJsonSerializer rejects it, so a hand-edited layout, settings file or plugin.json would otherwise be
        /// treated as unreadable. Throws IOException or UnauthorizedAccessException if the file can't be opened.
        /// </summary>
        public static Stream OpenRead(string path)
        {
            var bytes = ReadAllBytes(path);
            int skip = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            return new MemoryStream(bytes, skip, bytes.Length - skip, writable: false);
        }

        /// <summary>
        /// The file's bytes, trying again while something else has it locked (a sync tool writing it, antivirus scanning
        /// it). A file that isn't there fails at once.
        /// </summary>
        public static byte[] ReadAllBytes(string path)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    // Others may be reading or writing it: ask for no exclusivity ourselves.
                    using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var ms = new MemoryStream())
                    {
                        f.CopyTo(ms);
                        return ms.ToArray();
                    }
                }
                catch (IOException ex) when (!(ex is FileNotFoundException) && !(ex is DirectoryNotFoundException) && attempt < Attempts)
                {
                    Thread.Sleep(PauseMs);
                }
            }
        }

        /// <summary>
        /// Writes through a temp file, then replaces: a crash mid-save can't leave a cut-off file, and a reader never sees
        /// half of one. Tries again while the target is locked; the temp file never stays behind. Throws if it can't.
        /// </summary>
        /// <param name="hidden">The file is hidden (a layout inside the user's folder).</param>
        public static void WriteAtomically(string path, byte[] bytes, bool hidden = false)
        {
            string temp = path + ".tmp";
            try
            {
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(temp)) { File.SetAttributes(temp, FileAttributes.Normal); File.Delete(temp); }
                        File.WriteAllBytes(temp, bytes);
                        if (hidden) File.SetAttributes(temp, FileAttributes.Hidden); // never an icon, even for a moment
                        if (File.Exists(path))
                        {
                            File.SetAttributes(path, FileAttributes.Normal); // Replace() refuses hidden/system targets on some systems
                            File.SetAttributes(temp, FileAttributes.Normal);
                            try { File.Replace(temp, path, null); }
                            finally { if (hidden && File.Exists(path)) File.SetAttributes(path, FileAttributes.Hidden | FileAttributes.System); }
                        }
                        else
                        {
                            File.SetAttributes(temp, FileAttributes.Normal);
                            File.Move(temp, path);
                            if (hidden) File.SetAttributes(path, FileAttributes.Hidden | FileAttributes.System);
                        }
                        return;
                    }
                    catch (IOException ex) when (!(ex is DirectoryNotFoundException) && attempt < Attempts)
                    {
                        Thread.Sleep(PauseMs);
                    }
                }
            }
            finally
            {
                try { if (File.Exists(temp)) { File.SetAttributes(temp, FileAttributes.Normal); File.Delete(temp); } }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            }
        }

        /// <summary>
        /// Throws FormatException unless the text ends with a closing brace. The .NET JSON reader accepts a file cut short
        /// in the middle (it just stops), which would quietly drop everything after the cut; this catches that. Leaves the
        /// stream at its start.
        /// </summary>
        public static void RequireComplete(Stream stream)
        {
            long end = stream.Length;
            int last = -1;
            while (end > 0)
            {
                stream.Position = --end;
                last = stream.ReadByte();
                if (last != 0x20 && last != 0x09 && last != 0x0D && last != 0x0A) break;
                last = -1;
            }
            stream.Position = 0;
            if (last != 0x7D) throw new FormatException("the file is cut short (it doesn't end with a closing brace)");
        }

        /// <summary>How many kept-aside copies of one file stay (the newest).</summary>
        public const int KeptCopies = 3;

        /// <summary>
        /// Keeps a copy of a file aside as <c>name.&lt;tag&gt;-yyyyMMdd-HHmmss-fff</c> (a file we couldn't understand: "bad"; another
        /// computer's version we're about to write over: "conflict"), and only the newest few of them. Returns the copy's
        /// path, or null if it couldn't be made.
        /// </summary>
        public static string KeepAside(string path, string tag, bool hidden = false)
        {
            try
            {
                string copy = $"{path}.{tag}-{DateTime.Now:yyyyMMdd-HHmmss-fff}";
                for (int n = 2; File.Exists(copy); n++) copy = $"{path}.{tag}-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{n}";
                File.WriteAllBytes(copy, ReadAllBytes(path));
                if (hidden) File.SetAttributes(copy, FileAttributes.Hidden | FileAttributes.System);
                string dir = Path.GetDirectoryName(path), prefix = Path.GetFileName(path) + "." + tag + "-";
                // Newest by when they were made (names alone tie within one second).
                foreach (var old in new DirectoryInfo(dir).GetFiles(prefix + "*").OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name, StringComparer.Ordinal).Skip(KeptCopies))
                {
                    try { old.Attributes = FileAttributes.Normal; old.Delete(); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
                }
                return copy;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Info($"Couldn't keep a copy of {path} aside ({ex.Message})");
                return null;
            }
        }

        /// <summary>
        /// What tells one version of a file from another without reading it: when it was written and how long it is. Null
        /// if it isn't there.
        /// </summary>
        public static (DateTime written, long length)? Stamp(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? (info.LastWriteTimeUtc, info.Length) : ((DateTime, long)?)null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return null; }
        }
    }
}
