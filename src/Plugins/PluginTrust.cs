using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;

namespace InfiniDesktop.Plugins
{
    /// <summary>
    /// Decision C2: plugins aren't sandboxed (they run as the user, like any installed program), so the first time a
    /// plugin is about to run, the user confirms it. The approval is tied to the executable's exact content (SHA-256): a
    /// replaced or updated executable (or any DLL in the plugin's folder) asks again. Stored in %LOCALAPPDATA%\InfiniDesktop\approved-plugins.json.
    /// </summary>
    internal sealed class PluginTrust
    {
        [DataContract]
        private sealed class Entry
        {
            [DataMember] public string Id;
            [DataMember] public string Executable;
            [DataMember] public string Sha256;
        }

        public static string FilePath =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "approved-plugins.json");

        private readonly List<Entry> _entries;
        private readonly HashSet<string> _declinedThisRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Asks the user; overridable for tests. Arguments: manifest. Returns true to allow.</summary>
        public Func<PluginManifest, bool> Ask;

        public PluginTrust()
        {
            try
            {
                if (File.Exists(FilePath))
                    using (var s = JsonFiles.OpenRead(FilePath))
                        _entries = (List<Entry>)new DataContractJsonSerializer(typeof(List<Entry>)).ReadObject(s);
            }
            catch (Exception ex) { Log.Info("Approved-plugins list unreadable, starting empty: " + ex.Message); }
            _entries = _entries ?? new List<Entry>();
        }

        /// <summary>
        /// True if the user approved this plugin with exactly these binaries before. Never prompts. <paramref name="fresh"/>:
        /// re-hash the files now (always done right before a plugin starts); otherwise a fingerprint cached until a file's
        /// size or timestamp changes may be used (cheap enough for drawing a stand-in).
        /// </summary>
        public bool IsApproved(PluginManifest m, bool fresh = false)
        {
            string hash = Fingerprint(m, fresh);
            return hash != null && _entries.Any(e => string.Equals(e.Id, m.Id, StringComparison.OrdinalIgnoreCase) && e.Sha256 == hash);
        }

        /// <summary>The user said no this run; don't ask again unless they ask for it (click on the instance).</summary>
        public bool WasDeclined(PluginManifest m) => _declinedThisRun.Contains(m.Id);

        /// <summary>Asks the user (modal: call only from a safe point, not mid-navigation) and remembers a yes.</summary>
        public bool Confirm(PluginManifest m)
        {
            string hash = Fingerprint(m, fresh: true);
            if (hash == null) return false;
            _declinedThisRun.Remove(m.Id);
            bool yes = Ask?.Invoke(m) ?? false;
            Log.Info($"Plugin {m.Id} ({m.ExecutablePath}): user {(yes ? "allowed" : "declined")} it");
            if (!yes) { _declinedThisRun.Add(m.Id); return false; }
            _entries.RemoveAll(e => string.Equals(e.Id, m.Id, StringComparison.OrdinalIgnoreCase));
            _entries.Add(new Entry { Id = m.Id, Executable = m.ExecutablePath, Sha256 = hash });
            Save();
            return true;
        }

        /// <summary>Plugins the user has allowed (id, executable), for the settings page.</summary>
        public IReadOnlyList<(string id, string executable)> Approved => _entries.Select(e => (e.Id, e.Executable)).ToList();

        /// <summary>Forgets an approval (settings page): the plugin asks again the next time it starts.</summary>
        public void Revoke(string id)
        {
            if (_entries.RemoveAll(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)) == 0) return;
            Log.Info($"Plugin {id}: approval revoked");
            Save();
        }

        private void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                using (var s = File.Create(FilePath))
                    new DataContractJsonSerializer(typeof(List<Entry>)).WriteObject(s, _entries);
            }
            catch (Exception ex) { Log.Info("Saving the approved-plugins list failed: " + ex.Message); }
        }

        public const int MaxFingerprintFiles = 500;
        public const long MaxFingerprintBytes = 512L * 1024 * 1024;

        private static readonly Dictionary<string, (string listing, string hash)> FingerprintCache =
            new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The files whose change asks again: programs and libraries, the plugin's executable whatever its kind, and
        /// (Phase 41) Python code, so editing a Python plugin's script or a module next to it asks again.
        /// </summary>
        internal static bool Fingerprinted(PluginManifest m, string path)
        {
            string ext = Path.GetExtension(path);
            return ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) || ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                || PluginManifest.IsPython(path) || ext.Equals(".pyd", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFullPath(path), Path.GetFullPath(m.ExecutablePath), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// SHA-256 over every executable and library in the plugin's folder (relative path + content, in name order), so
        /// replacing the exe or any DLL it loads asks again. Null if the folder can't be read or is unreasonably large.
        /// </summary>
        internal static string Fingerprint(PluginManifest m, bool fresh)
        {
            try
            {
                var files = Directory.EnumerateFiles(m.Folder, "*", SearchOption.AllDirectories)
                    .Where(p => Fingerprinted(m, p))
                    .Take(MaxFingerprintFiles + 1)
                    .Select(p => new FileInfo(p))
                    .OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (files.Count > MaxFingerprintFiles || files.Sum(f => f.Length) > MaxFingerprintBytes || !File.Exists(m.ExecutablePath))
                {
                    Log.Info($"Plugin {m.Id}: folder too large to verify, or its executable is missing");
                    return null;
                }
                string listing = string.Join("|", files.Select(f => $"{f.FullName}:{f.Length}:{f.LastWriteTimeUtc.Ticks}"));
                lock (FingerprintCache)
                    if (!fresh && FingerprintCache.TryGetValue(m.Folder, out var c) && c.listing == listing) return c.hash;

                using (var sha = SHA256.Create())
                {
                    foreach (var f in files)
                    {
                        var name = System.Text.Encoding.UTF8.GetBytes(f.FullName.Substring(m.Folder.Length).ToLowerInvariant() + "\0");
                        sha.TransformBlock(name, 0, name.Length, null, 0);
                        var bytes = File.ReadAllBytes(f.FullName);
                        sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    string hash = BitConverter.ToString(sha.Hash).Replace("-", "");
                    lock (FingerprintCache) FingerprintCache[m.Folder] = (listing, hash);
                    return hash;
                }
            }
            catch (Exception ex) { Log.Info($"Plugin {m.Id}: can't read its files: {ex.Message}"); return null; }
        }
    }
}