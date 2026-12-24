using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace InfiniDesktop
{
    /// <summary>
    /// Phase 35 (docs/phase35-decisions.md): a newer package is offered without moving files. InfiniDesktop looks for
    /// InfiniDesktop*.zip in Downloads, on the Desktop, and in settings.json's "UpdateFolder" (a synced folder carries a
    /// package to every computer). One written after this copy was built, and holding a different build, is offered: a
    /// notice, and "Install update: …" at the top of the tray menu, which runs the updater on it (it still asks first).
    /// </summary>
    internal sealed partial class AppController
    {
        private System.Windows.Threading.DispatcherTimer _updateTimer;
        private string _offeredPackage; // the package on offer (path), so it's only announced once

        private void StartUpdateWatch()
        {
            if (!File.Exists(UpdaterPath)) return; // a build without the updater: nothing to offer
            _updateTimer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromMinutes(1), System.Windows.Threading.DispatcherPriority.Background,
                (s, e) => CheckForPackage(), _dispatcher);
            _updateTimer.Start();
            _dispatcher.BeginInvoke(new Action(CheckForPackage), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }

        private static string UpdaterPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "InfiniDesktop.Updater.exe");

        /// <summary>Where packages are looked for.</summary>
        private IEnumerable<string> PackageFolders()
        {
            if (!string.IsNullOrEmpty(_settings.UpdateFolder)) yield return Environment.ExpandEnvironmentVariables(_settings.UpdateFolder);
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            yield return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        }

        private bool _lookingForPackage;
        // What each package held, by file, time and size: a downloaded zip stays in Downloads, and is opened once.
        private readonly Dictionary<(string, DateTime, long), string> _packageVersions = new Dictionary<(string, DateTime, long), string>();

        /// <summary>Looks on another thread (the folders may be on a share, and a package has to be opened).</summary>
        private void CheckForPackage()
        {
            if (_disposed || _lookingForPackage) return;
            _lookingForPackage = true;
            var folders = PackageFolders().ToList();
            System.Threading.Tasks.Task.Run(() => FindPackage(folders)).ContinueWith(t => _dispatcher.BeginInvoke(new Action(() =>
            {
                _lookingForPackage = false;
                if (_disposed) return;
                if (t.Status != System.Threading.Tasks.TaskStatus.RanToCompletion) { Log.Info("Looking for a new package failed: " + t.Exception?.GetBaseException().Message); return; }
                var (zip, version) = t.Result;
                if (zip == null || !string.Equals(zip, _offeredPackage, StringComparison.OrdinalIgnoreCase)) OfferPackage(zip, version);
            })));
        }

        private (string zip, string version) FindPackage(List<string> folders)
        {
            DateTime built = File.GetLastWriteTimeUtc(Process.GetCurrentProcess().MainModule.FileName);
            var files = folders.Where(Directory.Exists)
                .SelectMany(d => { try { return Directory.GetFiles(d, "InfiniDesktop*.zip"); } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return new string[0]; } })
                .Select(f => new FileInfo(f))
                .Where(f => f.Exists && f.LastWriteTimeUtc > built.AddMinutes(1))
                .OrderByDescending(f => f.LastWriteTimeUtc);
            foreach (var f in files)
            {
                var key = (f.FullName, f.LastWriteTimeUtc, f.Length);
                if (!_packageVersions.TryGetValue(key, out string version))
                {
                    version = PackageVersion(f.FullName);
                    if (version != null || DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromMinutes(5)) _packageVersions[key] = version; // (null: not a package, or still being written)
                }
                if (version != null && IsUpdate(version, AppVersion.Name, AppVersion.Commit)) return (f.FullName, version);
            }
            return (null, null);
        }

        /// <summary>
        /// Is a package newer than this build? Not the same build, nor a lower version (an old release downloaded again, or
        /// one from before the versions were numbers). The same version from another commit counts, its file being newer.
        /// </summary>
        internal static bool IsUpdate(string package, string name, string commit)
        {
            if (package == name + (commit != null ? "+" + commit : "")) return false;
            if (!Version.TryParse(name, out var ours)) return true;
            return Version.TryParse(package.Split('+')[0], out var theirs) && theirs >= ours;
        }

        /// <summary>The version of the InfiniDesktop.exe inside a package ("Phase 36+abc1234"), or null.</summary>
        internal static string PackageVersion(string zip)
        {
            string temp = Path.Combine(Path.GetTempPath(), "InfiniDesktop.version." + Guid.NewGuid().ToString("N") + ".exe");
            try
            {
                using (var archive = ZipFile.OpenRead(zip))
                {
                    var exe = archive.Entries.FirstOrDefault(e => string.Equals(e.Name, "InfiniDesktop.exe", StringComparison.OrdinalIgnoreCase));
                    if (exe == null) return null;
                    exe.ExtractToFile(temp);
                }
                string v = FileVersionInfo.GetVersionInfo(temp).ProductVersion;
                if (string.IsNullOrEmpty(v)) return null;
                int plus = v.IndexOf('+');
                return plus < 0 ? v : v.Substring(0, plus) + "+" + v.Substring(plus + 1, Math.Min(7, v.Length - plus - 1));
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException) { return null; }
            finally { try { File.Delete(temp); } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { } }
        }

        private void OfferPackage(string zip, string version)
        {
            if (zip == null)
            {
                if (_offeredPackage == null) return;
                _offeredPackage = null;
                _tray?.SetUpdateReady(null, null);
                return;
            }
            _offeredPackage = zip;
            string shown = version.Split('+')[0];
            Log.Info($"New package found: {zip} ({version})");
            _tray?.SetUpdateReady($"Install update: {shown}…", () =>
            {
                try { Process.Start(new ProcessStartInfo(UpdaterPath, "\"" + zip + "\"") { UseShellExecute = false })?.Dispose(); }
                catch (Exception ex) { Log.Info("Updater didn't start: " + ex.Message); }
            });
            Notices.Post($"InfiniDesktop {shown} is in {Path.GetDirectoryName(zip)} ({Path.GetFileName(zip)}). If you put it there, install it from the tray icon's menu.");
        }
    }
}
