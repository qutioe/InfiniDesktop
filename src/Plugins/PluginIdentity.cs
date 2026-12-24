using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace InfiniDesktop.Plugins
{
    /// <summary>
    /// #48 (Phase 15, docs/phase15-computers-decisions.md): which plugin a saved instance runs. A plugin from another
    /// computer is saved with that computer's name and the address it was reached at ("remote:ADDRESS:id"):
    ///   • on that computer itself (its name, or one of its own addresses), it runs locally;
    ///   • elsewhere, through the agent of the computer with that name, wherever it is now (its address may have changed);
    ///   • a local plugin runs on whichever computer shows the desktop (file viewers open the synced file there).
    /// </summary>
    internal static class PluginIdentity
    {
        /// <summary>This computer's name. Overridable for tests.</summary>
        public static string ThisComputer = Environment.MachineName;

        /// <summary>This computer's own addresses (IPv4, all adapters, a VPN's too). Overridable for tests.</summary>
        public static Func<ICollection<string>> LocalAddresses = CachedLocalAddresses;

        /// <summary>
        /// Phase 22: bundled plugins replaced by another (old id → new id). Saved instances of the old one open in the new
        /// one and are saved under its id; the old plugin, if its folder is still there, isn't offered any more. Only local
        /// ids: another computer's agent may still have the old plugin.
        /// </summary>
        public static readonly IReadOnlyDictionary<string, string> Replaced = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["infinidesktop.textviewer"] = "infinidesktop.documentviewer", // the Text viewer became the Document viewer
        };

        /// <summary>The id a saved local plugin id stands for now (<see cref="Replaced"/>).</summary>
        public static string Current(string id) => id != null && Replaced.TryGetValue(id, out var now) ? now : id;

        /// <summary>The plugin's own id ("remote:ADDRESS:id" → "id").</summary>
        public static string BareId(string savedId)
        {
            if (RemoteHub.AddressOf(savedId) == null) return savedId;
            int end = savedId.IndexOf(':', 7);
            return savedId.Substring(end + 1);
        }

        public static bool IsThisComputer(string computer, string address) =>
            (!string.IsNullOrEmpty(computer) && string.Equals(computer, ThisComputer, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(address) && LocalAddresses().Contains(address));

        /// <summary>
        /// The manifest id to run for a saved instance: <paramref name="savedId"/> as saved (a local plugin, or a remote one
        /// at its last address), its bare id on its own computer, or the same plugin at the address where an agent with
        /// that computer's name is connected now (<paramref name="agents"/>).
        /// </summary>
        public static string Resolve(string savedId, string computer, IEnumerable<(string address, string computer)> agents)
        {
            string address = RemoteHub.AddressOf(savedId);
            if (address == null) return savedId;
            if (IsThisComputer(computer, address)) return BareId(savedId);
            if (!string.IsNullOrEmpty(computer) && agents != null)
                foreach (var a in agents)
                    if (string.Equals(a.computer, computer, StringComparison.OrdinalIgnoreCase) && a.address != address)
                        return RemoteHub.ManifestId(a.address, BareId(savedId));
            return savedId;
        }

        private static HashSet<string> s_local;
        private static DateTime s_localAt;

        private static ICollection<string> CachedLocalAddresses()
        {
            // Adapters come and go (a VPN connecting); a minute-old list is fine.
            if (s_local != null && DateTime.UtcNow - s_localAt < TimeSpan.FromMinutes(1)) return s_local;
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "127.0.0.1" };
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                    foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork) set.Add(ua.Address.ToString());
            }
            catch (Exception ex) { Log.Info("Listing this computer's addresses failed: " + ex.Message); }
            s_local = set;
            s_localAt = DateTime.UtcNow;
            return set;
        }
    }
}
