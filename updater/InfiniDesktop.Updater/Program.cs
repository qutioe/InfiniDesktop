using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace InfiniDesktop.Updater
{
    /// <summary>
    /// Phase 24 (docs/phase24-monitors-decisions.md): updates the InfiniDesktop folder it sits in from a package zip.
    ///   InfiniDesktop.Updater.exe [package.zip]   (or dropped onto it, or the tray's "Update from a package…")
    /// No zip: it offers the newest InfiniDesktop-*.zip in Downloads (or the Desktop) and asks. Then:
    ///   1. it runs on from a copy of itself in %TEMP%, so it can replace its own file;
    ///   2. it unpacks the package next to the program (if that fails, nothing has changed);
    ///   3. it stops InfiniDesktop (--stop, a clean exit) and the Agent, if they run from this folder, and waits for
    ///      everything running from the folder (plugins too) to end;
    ///   4. it exchanges the files (ones the package doesn't have are left alone; settings live in AppData, untouched),
    ///      putting the old ones back if one can't be replaced, and starts again what was running.
    /// A log goes to %LOCALAPPDATA%\InfiniDesktop\updater.log.
    /// </summary>
    internal static class Program
    {
        private const string Title = "InfiniDesktop update";
        private static readonly string LogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "updater.log");

        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Package.Log = Log;
            try
            {
                if (args.Length >= 3 && args[0] == "--from-temp") return Update(args[1], args[2]);
                return Start(args);
            }
            catch (Exception ex)
            {
                Log("Failed: " + ex);
                MessageBox.Show("The update didn't finish:\n\n" + ex.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        /// <summary>Picks the package, confirms, and hands over to a temporary copy of this program.</summary>
        private static int Start(string[] args)
        {
            string folder = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            if (!File.Exists(Path.Combine(folder, "InfiniDesktop.exe")))
            {
                MessageBox.Show($"This updater belongs next to InfiniDesktop.exe, which isn't in\n{folder}", Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 2;
            }
            string zip = args.FirstOrDefault(a => a.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && File.Exists(a)) ?? Pick();
            if (zip == null) return 0;
            if (FindRoot(zip) == null)
            {
                MessageBox.Show($"{Path.GetFileName(zip)} isn't an InfiniDesktop package (no InfiniDesktop.exe in it).", Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 2;
            }
            var when = File.GetLastWriteTime(zip);
            if (MessageBox.Show($"Update InfiniDesktop in\n{folder}\n\nfrom {Path.GetFileName(zip)} ({when:g})?\n\nInfiniDesktop (and the Agent, if it runs from there) will close and start again.",
                                Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 0;

            // Run on from %TEMP%: this file is about to be replaced. Old copies from earlier updates go first.
            string temp = Path.GetTempPath();
            foreach (var old in Directory.GetFiles(temp, "InfiniDesktop.Updater.*.exe"))
                try { if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddHours(-1)) File.Delete(old); } catch { }
            string copy = Path.Combine(temp, $"InfiniDesktop.Updater.{Guid.NewGuid():N}.exe");
            File.Copy(Process.GetCurrentProcess().MainModule.FileName, copy);
            Process.Start(new ProcessStartInfo(copy, $"--from-temp \"{folder}\" \"{zip}\"") { UseShellExecute = false })?.Dispose();
            return 0;
        }

        /// <summary>No zip given: the newest InfiniDesktop-*.zip in Downloads or on the Desktop, confirmed in a file picker.</summary>
        private static string Pick()
        {
            var places = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            }.Where(Directory.Exists).ToList();
            var newest = places.SelectMany(p => Directory.GetFiles(p, "InfiniDesktop*.zip")).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            using (var dlg = new OpenFileDialog
            {
                Title = "Choose the InfiniDesktop package to update to",
                Filter = "InfiniDesktop packages|InfiniDesktop*.zip|Zip files|*.zip",
                InitialDirectory = newest != null ? Path.GetDirectoryName(newest) : places.FirstOrDefault() ?? "",
                FileName = newest != null ? Path.GetFileName(newest) : "",
            })
                return dlg.ShowDialog() == DialogResult.OK ? dlg.FileName : null;
        }

        /// <summary>The folder inside the zip holding InfiniDesktop.exe ("InfiniDesktop/net48/"), or null.</summary>
        private static string FindRoot(string zip)
        {
            using (var archive = ZipFile.OpenRead(zip))
            {
                var exe = archive.Entries.Where(e => string.Equals(e.Name, "InfiniDesktop.exe", StringComparison.OrdinalIgnoreCase))
                                         .OrderBy(e => e.FullName.Length).FirstOrDefault();
                return exe == null ? null : exe.FullName.Substring(0, exe.FullName.Length - exe.Name.Length).Replace('\\', '/');
            }
        }

        // ───────────────────────── The update itself (from the temporary copy) ─────────────────────────

        private static int Update(string folder, string zip)
        {
            Log($"Updating {folder} from {zip}");
            string root = FindRoot(zip) ?? throw new InvalidOperationException("No InfiniDesktop.exe in the package.");
            string app = Path.Combine(folder, "InfiniDesktop.exe"), agent = Path.Combine(folder, "agent", "InfiniDesktop.Agent.exe");
            bool appRan = Running(folder).Any(p => SamePath(p.path, app));
            Log(appRan ? "InfiniDesktop is running from the folder" : "InfiniDesktop isn't running from the folder");
            bool agentRan = Running(folder).Any(p => SamePath(p.path, agent));

            // Unpacked next to the program first: a damaged package, a full disk or a folder that can't be written shows up
            // here, while InfiniDesktop still runs and nothing has changed.
            string fresh = Path.Combine(folder, ".update-new"), before = Path.Combine(folder, ".update-old");
            Package.RemoveFolder(fresh);
            bool stopped = false;
            try
            {
                List<string> files;
                try { files = Package.Unpack(zip, root, fresh); }
                catch (UnauthorizedAccessException) { throw new InvalidOperationException($"This folder can't be written:\n{folder}\n\nNothing was changed."); }
                stopped = true;
                if (appRan) RunAndWait(app, "--stop");
                if (agentRan) RunAndWait(agent, "--stop");
                WaitForFolder(folder);
                Package.Exchange(files, fresh, folder, before);
                Log($"Replaced {files.Count} file(s)");
            }
            finally
            {
                Package.RemoveFolder(fresh);
                if (stopped) StartAgain(folder, app, agent, agentRan); // updated, or as it was if that failed
            }
            Log("Done");
            return 0;
        }

        private static void StartAgain(string folder, string app, string agent, bool agentRan)
        {
            if (agentRan && !Running(folder).Any(p => SamePath(p.path, agent))) Process.Start(new ProcessStartInfo(agent, "--background") { WorkingDirectory = Path.GetDirectoryName(agent) })?.Dispose();
            if (!Running(folder).Any(p => SamePath(p.path, app))) // the updated InfiniDesktop, whether or not it was running
                Process.Start(new ProcessStartInfo(app) { WorkingDirectory = folder })?.Dispose();
        }

        /// <summary>Every process whose program lives in <paramref name="folder"/> (InfiniDesktop, the Agent, plugins).</summary>
        private static List<(Process process, string path)> Running(string folder)
        {
            var list = new List<(Process, string)>();
            string prefix = folder.TrimEnd('\\') + "\\";
            int self = Process.GetCurrentProcess().Id;
            foreach (var p in Process.GetProcesses())
            {
                if (p.Id == self) continue;
                string path;
                try { path = p.MainModule?.FileName; } catch { continue; } // another user's, or a system process
                if (path != null && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) list.Add((p, path));
            }
            return list;
        }

        private static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

        private static void RunAndWait(string exe, string args)
        {
            if (!File.Exists(exe)) return;
            Log($"{Path.GetFileName(exe)} {args}");
            using (var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) })) p?.WaitForExit(10000);
        }

        /// <summary>Waits for everything running from the folder to end (InfiniDesktop takes a moment to save and exit;
        /// its plugins follow it). Asks before ending anything that won't.</summary>
        private static void WaitForFolder(string folder)
        {
            var until = DateTime.UtcNow.AddSeconds(25);
            while (true)
            {
                var left = Running(folder);
                if (left.Count == 0) return;
                if (DateTime.UtcNow > until)
                {
                    string names = string.Join("\n", left.Select(l => Path.GetFileName(l.path)).Distinct());
                    var answer = MessageBox.Show($"These are still running from the InfiniDesktop folder:\n\n{names}\n\nEnd them and carry on with the update?",
                                                 Title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (answer != DialogResult.Yes) throw new OperationCanceledException("The update was stopped: programs from the folder are still running.");
                    foreach (var (p, path) in left) { try { Log("Ending " + path); p.Kill(); p.WaitForExit(5000); } catch { } }
                    until = DateTime.UtcNow.AddSeconds(10);
                }
                Thread.Sleep(300);
            }
        }

        internal static void Log(string line)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
            }
            catch { }
        }
    }
}
