using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace InfiniDesktop.Plugins
{
    /// <summary>
    /// A plugin's <c>plugin.json</c> (decision C1; docs/plugin-protocol.md). Paths in it are relative to its folder.
    /// </summary>
    [DataContract]
    internal sealed class PluginManifest
    {
        public const string FileName = "plugin.json";

        [DataMember(Name = "id")] public string Id;
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "version")] public string Version;
        [DataMember(Name = "executable")] public string Executable;
        [DataMember(Name = "icon")] public string Icon;
        [DataMember(Name = "defaultWidth")] public double DefaultWidth;
        [DataMember(Name = "defaultHeight")] public double DefaultHeight;
        [DataMember(Name = "fileTypes")] public List<string> FileTypes;
        [DataMember(Name = "processPerInstance")] public bool ProcessPerInstance;
        [DataMember(Name = "keepAlive")] public bool KeepAlive;
        /// <summary>Phase 36 (#85): its windows have a permanent title bar (app-like plugins); false: the frame shows on hover
        /// only (widgets: a clock, a meter). The user can switch any window.</summary>
        [DataMember(Name = "titleBar")] public bool TitleBar;
        /// <summary>Phase 38: right-clicks inside its content go to the plugin (pointer Code 2), e.g. a VM's own context menu.
        /// The window menu stays on its frame/title bar and on Shift+right-click.</summary>
        [DataMember(Name = "rightClick")] public bool RightClick;
        /// <summary>Phase 39: while focused, it gets every key, Esc included (Esc otherwise gives the keyboard back to the
        /// canvas). Click elsewhere to leave it. Alt+F4 stays Windows'.</summary>
        [DataMember(Name = "allKeys")] public bool AllKeys;

        /// <summary>Phase 12: set for a plugin that runs on another computer (through its agent); null for a local one.</summary>
#if !AGENT
        public RemoteOrigin Remote;
        /// <summary>Phase 37: how launchers and taskbar pins name it (Canvas.PluginKeys): its id, or "COMPUTER/id" for another computer's.</summary>
        public string Key => Canvas.PluginKeys.Key(Remote?.Computer, Remote?.PluginId ?? Id);
#endif

        /// <summary>The folder the manifest was loaded from.</summary>
        public string Folder;
        public string ExecutablePath => Path.Combine(Folder, Executable);
        public string IconPath => string.IsNullOrEmpty(Icon) ? null : Path.Combine(Folder, Icon);

        /// <summary>Phase 41: a Python plugin (its executable is a .py or .pyw script, run with Python).</summary>
        public bool IsPythonScript => IsPython(Executable);
        internal static bool IsPython(string file) =>
            file != null && (file.EndsWith(".py", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".pyw", StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// How the plugin is started, with <paramref name="arguments"/> ("--pipe NAME"): its executable, or (Phase 41) a
        /// Python script through Python 3. Throws FileNotFoundException if a script's Python isn't installed.
        /// </summary>
        public System.Diagnostics.ProcessStartInfo StartInfo(string arguments)
        {
            string file = ExecutablePath, args = arguments;
            if (IsPythonScript)
            {
                var python = PythonLocator.Find() ?? throw new FileNotFoundException("it's a Python script, and Python 3 isn't installed (python.org)");
                file = python.path;
                args = $"{python.prefix}\"{ExecutablePath}\" {arguments}";
            }
            return new System.Diagnostics.ProcessStartInfo(file, args) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Folder };
        }

        public bool Opens(string path)
        {
            if (FileTypes == null || string.IsNullOrEmpty(path) || Directory.Exists(path)) return false;
            string ext = Path.GetExtension(path);
            return FileTypes.Any(t => string.Equals(t, ext, StringComparison.OrdinalIgnoreCase) || t == "*");
        }

        /// <summary>Reads and checks one manifest; null (with a log line) if it's unusable.</summary>
        public static PluginManifest Load(string folder)
        {
            string file = Path.Combine(folder, FileName);
            try
            {
                PluginManifest m;
                using (var stream = JsonFiles.OpenRead(file))
                    m = (PluginManifest)new DataContractJsonSerializer(typeof(PluginManifest)).ReadObject(stream);
                m.Folder = Path.GetFullPath(folder);
                string problem =
                    string.IsNullOrWhiteSpace(m.Id) ? "no id" :
                    string.IsNullOrWhiteSpace(m.Executable) ? "no executable" :
                    Path.IsPathRooted(m.Executable) || m.Executable.Contains("..") ? "executable must be inside the plugin folder" :
                    !File.Exists(m.ExecutablePath) ? $"missing {m.Executable}" : null;
                if (problem != null) { Log.Info($"Plugin manifest {file} ignored: {problem}"); return null; }
                if (string.IsNullOrWhiteSpace(m.Name)) m.Name = m.Id;
                m.DefaultWidth = Clamp(m.DefaultWidth <= 0 ? 320 : m.DefaultWidth, PluginLimits.MinSize, PluginLimits.MaxSize);
                m.DefaultHeight = Clamp(m.DefaultHeight <= 0 ? 220 : m.DefaultHeight, PluginLimits.MinSize, PluginLimits.MaxSize);
                return m;
            }
            catch (Exception ex)
            {
                Log.Info($"Plugin manifest {file} unreadable: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Every plugin in the given folders (each subfolder with a plugin.json). Later folders win on duplicate ids, so the
        /// per-user folder (passed last) can override a bundled plugin.
        /// </summary>
        public static List<PluginManifest> Discover(IEnumerable<string> roots)
        {
            var byId = new Dictionary<string, PluginManifest>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in roots.Where(Directory.Exists))
            {
                IEnumerable<string> dirs;
                try { dirs = Directory.EnumerateDirectories(root).ToList(); }
                catch (Exception ex) { Log.Info($"Can't list plugins in {root}: {ex.Message}"); continue; }
                foreach (var dir in dirs.Where(d => File.Exists(Path.Combine(d, FileName))))
                    if (Load(dir) is PluginManifest m) byId[m.Id] = m;
            }
            return byId.Values.OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        /// <summary>Bundled (next to the exe) first, then per-user.</summary>
        public static IEnumerable<string> DefaultRoots() => new[]
        {
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "plugins"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "plugins"),
        };

        private static double Clamp(double v, double lo, double hi) => v < lo ? lo : v > hi ? hi : v;
    }

    /// <summary>
    /// Phase 41: finds Python 3 for script plugins: the Python launcher (pyw.exe, from python.org's installer) first, as it
    /// picks the newest Python 3; otherwise pythonw.exe or python.exe on PATH (the Microsoft Store's app aliases last: when
    /// Python isn't installed they open the Store instead).
    /// </summary>
    internal static class PythonLocator
    {
        private static readonly object Gate = new object();
        private static (string path, string prefix)? _found;
        private static DateTime _lookedAt = DateTime.MinValue;

        /// <summary>The interpreter and what goes before the script's path ("-3 " for the launcher); null if there's none.</summary>
        public static (string path, string prefix)? Find()
        {
            lock (Gate)
            {
                if (_found != null && File.Exists(_found.Value.path)) return _found;
                if (DateTime.UtcNow - _lookedAt < TimeSpan.FromSeconds(30)) return null; // just looked: nothing
                _lookedAt = DateTime.UtcNow;
                _found = null;
                foreach (var c in Candidates(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                             Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                                             Environment.GetEnvironmentVariable("PATH")))
                    if (File.Exists(c.path)) { _found = c; break; }
                return _found;
            }
        }

        /// <summary>Where to look, in order.</summary>
        public static IEnumerable<(string path, string prefix)> Candidates(string localAppData, string windows, string pathVariable)
        {
            var dirs = (pathVariable ?? "").Split(';').Select(d => d.Trim().Trim('"')).Where(d => d.Length > 0).ToList();
            bool store(string d) => d.IndexOf(@"\Microsoft\WindowsApps", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!string.IsNullOrEmpty(localAppData)) yield return (Path.Combine(localAppData, "Programs", "Python", "Launcher", "pyw.exe"), "-3 ");
            if (!string.IsNullOrEmpty(windows)) yield return (Path.Combine(windows, "pyw.exe"), "-3 ");
            foreach (var d in dirs.Where(d => !store(d))) yield return (Path.Combine(d, "pyw.exe"), "-3 ");
            foreach (var name in new[] { "pythonw.exe", "python.exe" })
                foreach (var d in dirs.Where(d => !store(d))) yield return (Path.Combine(d, name), "");
            foreach (var name in new[] { "pythonw.exe", "python.exe" })
                foreach (var d in dirs.Where(store)) yield return (Path.Combine(d, name), "");
        }
    }

    internal static class PluginLimits
    {
        public const double MinSize = 80, MaxSize = 4000;
    }
}
