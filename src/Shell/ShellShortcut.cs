using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

namespace InfiniDesktop.Shell
{
    /// <summary>
    /// Windows shortcuts (.lnk) through Windows Script Host's shell object, late-bound (no interop assembly). Shared with
    /// the agent: Explorer's Send to entries for InfiniDesktop computers (Phase 16) and for virtual desktops (Phase 17).
    /// </summary>
    internal static class ShellShortcut
    {
        /// <summary>The user's Send to folder (Explorer's right-click ▸ Send to).</summary>
        public static string SendToFolder => Environment.GetFolderPath(Environment.SpecialFolder.SendTo);

        public static void Create(string path, string target, string arguments, string description, string icon = null)
        {
            var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("Windows Script Host isn't available");
            object shell = Activator.CreateInstance(type);
            try
            {
                object link = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
                var lt = link.GetType();
                void Set(string name, object value) => lt.InvokeMember(name, BindingFlags.SetProperty, null, link, new[] { value });
                Set("TargetPath", target);
                Set("Arguments", arguments ?? "");
                Set("Description", description ?? "");
                Set("IconLocation", icon ?? target + ",0");
                lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
                Marshal.FinalReleaseComObject(link);
            }
            finally { Marshal.FinalReleaseComObject(shell); }
        }

        /// <summary>A name made safe for a file name (invalid characters dropped); <paramref name="fallback"/> if nothing is left.</summary>
        public static string SafeName(string name, string fallback)
        {
            var bad = Path.GetInvalidFileNameChars();
            var s = new string((name ?? "").Where(c => Array.IndexOf(bad, c) < 0).ToArray()).Trim().TrimEnd('.');
            return s.Length == 0 ? fallback : s.Length > 80 ? s.Substring(0, 80) : s;
        }
    }
}
