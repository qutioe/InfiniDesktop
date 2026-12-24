using System;
using System.Linq;
using System.Text;

namespace InfiniDesktop.PluginHarness
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            var folders = args.Where(a => !a.StartsWith("--")).ToList();
            if (folders.Count == 0 || args.Contains("--help"))
            {
                Console.WriteLine(
                    "PluginHarness: tries an InfiniDesktop plugin without InfiniDesktop.\n\n" +
                    "  PluginHarness <plugin folder> [more folders] [--trace] [--watch SECONDS]\n\n" +
                    "It starts the plugin as InfiniDesktop does (from its plugin.json), opens two windows of it, sends it\n" +
                    "input, closes them and asks it to exit, and checks every message it sends (docs/plugin-protocol.md).\n" +
                    "  --trace          print every message both ways\n" +
                    "  --watch SECONDS  keep the first window open that long (to see a timer redraw it)\n" +
                    "Exit code 0: passed (warnings allowed); 1: errors.");
                return folders.Count == 0 ? 2 : 0;
            }
            double watch = 0;
            int at = Array.IndexOf(args, "--watch");
            if (at >= 0 && at + 1 < args.Length)
            {
                double.TryParse(args[at + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out watch);
                folders.Remove(args[at + 1]);
            }
            bool all = true;
            foreach (var folder in folders)
            {
                var result = Harness.Run(folder, new HarnessOptions { Trace = args.Contains("--trace"), WatchSeconds = watch, Out = Console.Out });
                all &= result.Passed;
                Console.WriteLine();
            }
            return all ? 0 : 1;
        }
    }
}
