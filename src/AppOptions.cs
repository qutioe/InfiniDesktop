using System;
using System.IO;

namespace InfiniDesktop
{
    /// <summary>
    /// Command line:
    ///   --windowed        run as an ordinary top-level window instead of hooking into the desktop layer (debugging)
    ///   --folder &lt;path&gt;   show this folder (default: the user's Desktop folder)
    ///   --placeholders    show the Phase 1 demo scene instead of a real folder
    ///   --edit-zones      start in zone-edit mode (also toggled from the tray menu)
    ///   --stop            ask the running instance to exit cleanly (handled in Program before anything starts)
    ///   --view &lt;file&gt;     #28: open at the view a .infiniview link points to (handed to the running copy if there is one)
    /// </summary>
    internal sealed class AppOptions
    {
        public bool Windowed;
        public bool Placeholders;
        public bool EditZones;
        /// <summary>Phase 40 (#76): the arguments as given, for the watcher to start it again with.</summary>
        public string[] Args = new string[0];
        /// <summary>#28 (Phase 21): a view link to follow once started.</summary>
        public string ViewLink;
        public string Folder = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        public static AppOptions Parse(string[] args)
        {
            var o = new AppOptions { Args = (string[])args.Clone() };
            // Test-only: a scratch desktop for runs started without --folder (the updater restarts InfiniDesktop plainly).
            if (Environment.GetEnvironmentVariable("INFINI_TEST_FOLDER") is string test && test.Length > 0) o.Folder = test;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "--windowed": o.Windowed = true; break;
                    case "--placeholders": o.Placeholders = true; break;
                    case "--edit-zones": o.EditZones = true; break;
                    case "--stop": break; // handled in Program
                    case "--folder" when i + 1 < args.Length: o.Folder = args[++i]; break;
                    case "--view" when i + 1 < args.Length: o.ViewLink = args[++i]; break;
                    default: Log.Info($"Ignoring unknown argument '{args[i]}'"); break;
                }
            }
            if (!o.Placeholders && !Directory.Exists(o.Folder))
            {
                Log.Info($"Folder '{o.Folder}' doesn't exist; showing placeholders instead");
                o.Placeholders = true;
            }
            return o;
        }

        public override string ToString() =>
            $"windowed={Windowed}, " + (Placeholders ? "placeholders" : $"folder={Folder}");
    }
}
