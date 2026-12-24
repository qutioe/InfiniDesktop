using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using InfiniDesktop.Plugins;
using InfiniDesktop.Shell;

namespace InfiniDesktop
{
    /// <summary>
    /// Remote plugins (Phase 12, docs/phase12-remote-plugins-decisions.md): the listener for InfiniDesktop Agents on other
    /// computers, its allowed list, and the Settings tab's controls for it.
    /// </summary>
    internal sealed partial class AppController
    {
        private RemoteHub _remote;
        private volatile AllowedComputer[] _allowedSnapshot = Array.Empty<AllowedComputer>();

        /// <summary>The settings list changed (UI thread): give the connection threads a fresh copy.</summary>
        private void SnapshotAllowed() =>
            _allowedSnapshot = _settings.AllowedComputers.Select(c => new AllowedComputer { Address = c.Address, Name = c.Name }).ToArray();

        /// <summary>Testing on one machine: listen on this computer only, so Windows Firewall isn't involved.</summary>
        private static readonly bool RemoteLoopbackOnly = Environment.GetEnvironmentVariable("INFINI_REMOTE_LOOPBACK") == "1";

        private void InitRemote()
        {
            if (_plugins == null) return;
            SnapshotAllowed();
            _remote = new RemoteHub(_dispatcher)
            {
                Allowed = () => _allowedSnapshot, // read on connection threads: an immutable copy, refreshed on changes
                AskAllow = AskAllowComputer,
                RememberAllowed = RememberComputer,
            };
            _remote.Changed += () =>
            {
                _plugins.Refresh();
                foreach (var inst in _plugins.Instances.Where(i => i.Manifest?.Remote != null || RemoteHub.AddressOf(i.PluginId) != null)) OnPluginContentChanged(inst);
                Invalidate();
                NotifySurfaceState();
            };
            _remote.AgentOnline += address =>
            {
                RetargetToAgent(address); // #48: instances saved under its name at an older address
                _plugins.RemoteOnline(address);
            };
            _plugins.Remote = _remote;
            _plugins.ComputerName = a => _settings.AllowedComputers.FirstOrDefault(c => c.Address == a)?.Name ?? a;
            if (_settings.AcceptRemotePlugins) _remote.Start(_settings.RemotePort, RemoteLoopbackOnly);
        }

        /// <summary>
        /// #48: an agent connected at <paramref name="address"/>: instances of that computer's plugins still waiting at
        /// another address (its address changed) run from this one, and are saved with it.
        /// </summary>
        private void RetargetToAgent(string address)
        {
            string computer = _remote?.Agents.FirstOrDefault(a => a.address == address).computer;
            if (string.IsNullOrEmpty(computer)) return;
            foreach (var inst in _plugins.Instances.Where(i => (i.Manifest == null || i.Manifest.Remote?.Online == false) && RemoteHub.AddressOf(i.PluginId) is string old && old != address
                                                                && string.Equals(i.SavedComputer, computer, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                inst.PluginId = RemoteHub.ManifestId(address, PluginIdentity.BareId(inst.PluginId));
                inst.SavedPluginId = inst.PluginId;
                inst.Manifest = null; // the one at the old address; found anew
                Log.Info($"{computer} is at {address} now: its plugin {PluginIdentity.BareId(inst.PluginId)} follows");
                SavePluginInstances(inst.Scene);
            }
        }

        /// <summary>The name a computer on the allowed list is known by, or null if it has none (just its address).</summary>
        private string KnownComputerName(string address)
        {
            var c = _settings.AllowedComputers.FirstOrDefault(a => a.Address == address);
            return c != null && !string.IsNullOrEmpty(c.Name) && c.Name != address ? c.Name : null;
        }

        /// <summary>
        /// A computer that isn't on the allowed list wants to show its plugins here (one question at a time; a No lasts
        /// the run). Hardened after review: it doesn't take the keyboard focus (a stray keystroke can't answer it), it has
        /// no one-letter answer key (OK / Cancel, Cancel by default), and it leads with the address: the name is only what
        /// the other computer says about itself.
        /// </summary>
        private bool AskAllowComputer(string address, string computer)
        {
            bool suspended = _claimsSuspended;
            _claimsSuspended = true; // clicks on the dialog must reach it
            try
            {
                return MessageBox.Show(
                    $"The computer at {address} wants to show its plugins on this desktop.\n" +
                    $"It calls itself “{computer}”.\n\n" +
                    "Its plugins run on that computer and appear here; they get no access to files on this one. " +
                    "Allow it only if you recognize this address (your own computer on your home network or VPN). The connection isn't encrypted.\n\n" +
                    "Click OK to allow it. You can remove it later on the control panel's Settings tab.",
                    "InfiniDesktop: allow a computer?", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK;
            }
            finally { _claimsSuspended = suspended; }
        }

        /// <summary>Allowed (or reconnected under a new name): kept in the settings list with its latest name.</summary>
        private void RememberComputer(string address, string computer)
        {
            var c = _settings.AllowedComputers.FirstOrDefault(x => x.Address == address);
            if (c != null && c.Name == computer) return;
            if (c == null) _settings.AllowedComputers.Add(new AllowedComputer { Address = address, Name = computer });
            else c.Name = computer;
            _settings.Save();
            SnapshotAllowed();
            NotifySurfaceState();
        }

        // ───────────────────────── Settings tab ─────────────────────────

        public bool AcceptingRemotePlugins => _settings.AcceptRemotePlugins;
        public bool RemoteListening => _remote?.Listening == true;
        public string RemoteError => _remote?.LastError;

        /// <summary>The allowed computers, with whether each one's agent is connected now.</summary>
        public IReadOnlyList<(string address, string name, bool online)> AllowedComputers =>
            _settings.AllowedComputers.Select(c => (c.Address, c.Name ?? c.Address, _remote?.IsOnline(c.Address) == true)).ToList();

        public void SetAcceptRemotePlugins(bool on)
        {
            if (_remote == null) return;
            _settings.AcceptRemotePlugins = on;
            _settings.Save();
            if (on) _remote.Start(_settings.RemotePort, RemoteLoopbackOnly); else _remote.Stop();
            NotifySurfaceState();
        }

        public bool SetRemotePort(int port, out string error)
        {
            error = null;
            if (port < 1024 || port > 65535) { error = "Use a port from 1024 to 65535."; return false; }
            _settings.RemotePort = port;
            _settings.Save();
            if (_settings.AcceptRemotePlugins && _remote != null && !_remote.Start(port, RemoteLoopbackOnly)) { error = _remote.LastError; NotifySurfaceState(); return false; }
            NotifySurfaceState();
            return true;
        }

        public void RemoveAllowedComputer(string address)
        {
            if (_settings.AllowedComputers.RemoveAll(c => c.Address == address) == 0) return;
            _settings.Save();
            SnapshotAllowed();
            Log.Info($"Remote plugins: {address} removed from the allowed computers");
            _remote?.Forget(address);
            NotifySurfaceState();
        }
    }
}
