using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;

namespace InfiniDesktop.Agent
{
    /// <summary>
    /// Phase 16: Explorer's "Send to ▸ InfiniDesktop (NAME)", one shortcut per InfiniDesktop computer in the settings, made
    /// only while the window's checkbox is on. Each runs the agent with <c>--send-to HOST</c> and the chosen files. Only
    /// the shortcuts the agent made itself (listed in its settings) are ever removed.
    /// </summary>
    internal static class SendToShortcuts
    {
        public static string Folder => Shell.ShellShortcut.SendToFolder;

        /// <summary>Makes the wanted shortcuts and removes the agent's other ones. Returns true if the list of made ones changed.</summary>
        public static bool Update(AgentConfig config, IReadOnlyList<(string host, string name)> hosts)
        {
            var wanted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // file name → host
            if (config.SendToShortcuts)
                foreach (var (host, name) in hosts)
                    wanted[$"InfiniDesktop ({Shell.ShellShortcut.SafeName(name, "computer")}).lnk"] = host;
            // Nothing to change (the usual case when other settings change): leave the files alone.
            if (wanted.Count == config.SendToMade.Count && config.SendToMade.All(f => wanted.ContainsKey(f) && File.Exists(Path.Combine(Folder, f)))) return false;
            var made = new List<string>();
            foreach (var old in config.SendToMade.Where(f => !wanted.ContainsKey(f)))
                try { File.Delete(Path.Combine(Folder, old)); Log.Info("Agent: removed Send to shortcut " + old); }
                catch (Exception ex) { Log.Info($"Agent: couldn't remove {old}: {ex.Message}"); made.Add(old); }
            foreach (var w in wanted)
                try
                {
                    Shell.ShellShortcut.Create(Path.Combine(Folder, w.Key), Application.ExecutablePath, $"--send-to \"{w.Value}\"", "Copy to InfiniDesktop (its Downloads folder)");
                    made.Add(w.Key);
                }
                catch (Exception ex) { Log.Info($"Agent: couldn't make the Send to shortcut {w.Key}: {ex.Message}"); }
            bool changed = !made.OrderBy(m => m).SequenceEqual(config.SendToMade.OrderBy(m => m), StringComparer.OrdinalIgnoreCase);
            config.SendToMade = made;
            return changed;
        }

        /// <summary>Command line: "--send-to HOST file…" → the host and files, or null.</summary>
        public static (string host, List<string> files)? Parse(string[] args)
        {
            int i = Array.FindIndex(args, a => string.Equals(a, "--send-to", StringComparison.OrdinalIgnoreCase));
            if (i < 0 || i + 1 >= args.Length) return null;
            var files = args.Skip(i + 2).Where(a => File.Exists(a) || Directory.Exists(a)).ToList();
            return (args[i + 1], files);
        }
    }
}
