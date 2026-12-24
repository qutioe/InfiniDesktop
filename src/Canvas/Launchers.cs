using System;
using System.Runtime.Serialization;

namespace InfiniDesktop.Canvas
{
    /// <summary>
    /// Phase 37 (docs/phase37-decisions.md): a launcher icon on a desktop. It stands for a plugin (this computer's, or
    /// another computer's through its agent): double-click opens a window of it, or goes to the one already open. Saved in
    /// the desktop's layout, so it syncs with the desktop like notes do.
    /// </summary>
    [DataContract]
    internal sealed class LauncherRecord
    {
        [DataMember(Order = 0)] public string Id;
        [DataMember(Order = 1)] public double X;
        [DataMember(Order = 2)] public double Y;
        /// <summary>The plugin it opens: see <see cref="PluginKeys"/>.</summary>
        [DataMember(Order = 3)] public string Key;
        /// <summary>The plugin's name when it was made: shown when the plugin isn't there (another computer not connected).</summary>
        [DataMember(Order = 4)] public string Name;

        public static LauncherRecord New(double x, double y, string key, string name) => new LauncherRecord
        {
            Id = Guid.NewGuid().ToString("N").Substring(0, 12),
            X = x, Y = y, Key = key, Name = name,
        };

        public LauncherRecord Sanitized()
        {
            if (string.IsNullOrEmpty(Id)) Id = Guid.NewGuid().ToString("N").Substring(0, 12);
            if (double.IsNaN(X) || double.IsInfinity(X)) X = 0;
            if (double.IsNaN(Y) || double.IsInfinity(Y)) Y = 0;
            Key = Key ?? "";
            Name = string.IsNullOrWhiteSpace(Name) ? PluginKeys.PluginIdOf(Key) : Name;
            return this;
        }
    }

    /// <summary>
    /// Phase 37: how launchers and taskbar pins name a plugin. This computer's plugin: its id ("infinidesktop.imageviewer").
    /// Another computer's: "COMPUTER/id" (the computer's name, not its address, so it survives a new address).
    /// </summary>
    internal static class PluginKeys
    {
        public static string Key(string computer, string pluginId) => string.IsNullOrEmpty(computer) ? pluginId : computer + "/" + pluginId;

        public static string ComputerOf(string key)
        {
            int slash = key?.IndexOf('/') ?? -1;
            return slash > 0 ? key.Substring(0, slash) : null;
        }

        public static string PluginIdOf(string key)
        {
            int slash = key?.IndexOf('/') ?? -1;
            return slash >= 0 ? key.Substring(slash + 1) : key ?? "";
        }

        public static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
