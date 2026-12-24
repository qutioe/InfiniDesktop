using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Win32;

namespace InfiniDesktop.Agent
{
    /// <summary>
    /// The agent's window: which InfiniDesktop computers to connect to (and how that's going), the port, the plugins this
    /// computer offers, what's running, and Start with Windows. Closing it hides it; the agent keeps running in the tray.
    /// </summary>
    internal sealed class AgentWindow : Form
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunValue = "InfiniDesktop Agent";

        private readonly ListBox _hosts = new ListBox { IntegralHeight = false, Height = 110, Dock = DockStyle.Top };
        private readonly TextBox _newHost = new TextBox { Width = 230 };
        private readonly NumericUpDown _port = new NumericUpDown { Minimum = 1024, Maximum = 65535, Width = 90 };
        private readonly ListBox _plugins = new ListBox { IntegralHeight = false, Height = 90, Dock = DockStyle.Top, SelectionMode = SelectionMode.None };
        private readonly ListBox _running = new ListBox { IntegralHeight = false, Height = 70, Dock = DockStyle.Top, SelectionMode = SelectionMode.None };
        private readonly CheckBox _startWithWindows = new CheckBox { Text = "Start with Windows (in the tray)", Dock = DockStyle.Top, Height = 34, Padding = new Padding(0, 8, 0, 0) };
        // Phase 16: files
        private readonly CheckBox _acceptFiles = new CheckBox { Text = "Accept files from InfiniDesktop (dropped on this computer's machine area, or on its remote wells)", Dock = DockStyle.Top, Height = 40, AutoSize = false };
        private readonly TextBox _receiveFolder = new TextBox { Width = 300, ReadOnly = true };
        private readonly CheckBox _sendTo = new CheckBox { Text = "Add “Send to ▸ InfiniDesktop (…)” to Explorer's right-click menu", Dock = DockStyle.Top, Height = 30 };

        /// <summary>The Send to checkbox changed (the config has the new value): make or remove the shortcuts.</summary>
        public event Action SendToChanged;
        private AgentConfig _config;
        private bool _loading;

        /// <summary>The host list or port changed (already written to the config object).</summary>
        public event Action SettingsChanged;

        public AgentWindow()
        {
            Text = "InfiniDesktop Agent — " + Environment.MachineName;
            Font = new Font("Segoe UI", 9.5f);
            ClientSize = new Size(500, 800);
            MinimumSize = new Size(460, 760);
            StartPosition = FormStartPosition.CenterScreen;
            Icon = AppIcon.Large;
            Padding = new Padding(12);

            var add = new Button { Text = "Add", AutoSize = true };
            var remove = new Button { Text = "Remove selected", AutoSize = true };
            add.Click += (s, e) => AddHost();
            _newHost.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { AddHost(); e.SuppressKeyPress = true; } };
            remove.Click += (s, e) =>
            {
                if (_config == null || _hosts.SelectedIndex < 0 || _hosts.SelectedIndex >= _config.Hosts.Count) return;
                _config.Hosts.RemoveAt(_hosts.SelectedIndex);
                SettingsChanged?.Invoke();
            };
            _port.ValueChanged += (s, e) => { if (_loading || _config == null) return; _config.Port = (int)_port.Value; SettingsChanged?.Invoke(); };
            _startWithWindows.CheckedChanged += (s, e) => { if (!_loading) SetStartWithWindows(_startWithWindows.Checked); };

            _acceptFiles.CheckedChanged += (s, e) => { if (_loading || _config == null) return; _config.AcceptFiles = _acceptFiles.Checked; SettingsChanged?.Invoke(); };
            _sendTo.CheckedChanged += (s, e) => { if (_loading || _config == null) return; _config.SendToShortcuts = _sendTo.Checked; SendToChanged?.Invoke(); };
            var browse = new Button { Text = "Change…", AutoSize = true };
            var reset = new Button { Text = "Downloads", AutoSize = true };
            browse.Click += (s, e) =>
            {
                if (_config == null) return;
                using (var dlg = new FolderBrowserDialog { Description = "Where files from InfiniDesktop go", SelectedPath = _config.ReceiveFolderOrDefault, ShowNewFolderButton = true })
                    if (dlg.ShowDialog(this) == DialogResult.OK) { _config.ReceiveFolder = dlg.SelectedPath; SettingsChanged?.Invoke(); }
            };
            reset.Click += (s, e) => { if (_config == null) return; _config.ReceiveFolder = null; SettingsChanged?.Invoke(); };
            var folderRow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
            folderRow.Controls.AddRange(new Control[] { new Label { Text = "Into:", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, _receiveFolder, browse, reset });

            var addRow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
            addRow.Controls.AddRange(new Control[] { _newHost, add, remove });
            var portRow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
            portRow.Controls.AddRange(new Control[] { new Label { Text = "Port (the same as on the InfiniDesktop computer):", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, _port });

            // Docked top to bottom: added in reverse order.
            var layout = new Control[]
            {
                Heading("InfiniDesktop computers to connect to:"),
                new Label { Text = "Their address (on your network or VPN) or computer name. Not encrypted: trusted networks only.", Dock = DockStyle.Top, Height = 22, ForeColor = SystemColors.GrayText },
                _hosts, addRow, portRow,
                Heading("Plugins this computer offers:"), _plugins,
                Heading("Running now:"), _running,
                Heading("Files:"), _acceptFiles, folderRow,
                new Label { Text = "Remote wells copy into the folder they point at instead. Files sent to InfiniDesktop (tray menu or Send to) " +
                                   "land in its New files desktop.", Dock = DockStyle.Top, Height = 40, ForeColor = SystemColors.GrayText },
                _sendTo,
                _startWithWindows,
                new Label { Text = "On the InfiniDesktop computer, turn on Accept plugins from other computers (control panel, Settings tab). " +
                                   "The first time this computer connects, it asks you there.", Dock = DockStyle.Top, Height = 64, ForeColor = SystemColors.GrayText },
            };
            for (int i = layout.Length - 1; i >= 0; i--) Controls.Add(layout[i]);
        }

        private static Label Heading(string text) => new Label { Text = text, Dock = DockStyle.Top, AutoSize = false, Height = 30, Padding = new Padding(0, 10, 0, 0), Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };

        private void AddHost()
        {
            string host = _newHost.Text.Trim();
            if (_config == null || host.Length == 0) return;
            if (!_config.Hosts.Any(h => string.Equals(h, host, StringComparison.OrdinalIgnoreCase))) _config.Hosts.Add(host);
            _newHost.Clear();
            SettingsChanged?.Invoke();
        }

        /// <summary>Shows the current settings and status (UI thread).</summary>
        public void Refresh(AgentCore core, AgentConfig config)
        {
            if (IsDisposed) return;
            _config = config;
            _loading = true;
            try
            {
                int selected = _hosts.SelectedIndex;
                var status = core.Status.ToDictionary(s => s.host, s => s.status, StringComparer.OrdinalIgnoreCase);
                _hosts.BeginUpdate();
                _hosts.Items.Clear();
                var names = core.KnownHosts.ToDictionary(k => k.host, k => k.name, StringComparer.OrdinalIgnoreCase);
                foreach (var h in config.Hosts)
                    _hosts.Items.Add($"{h}{(names.TryGetValue(h, out var n) && n != h ? " (" + n + ")" : "")}  —  {(status.TryGetValue(h, out var st) ? st : "…")}");
                _hosts.EndUpdate();
                if (selected >= 0 && selected < _hosts.Items.Count) _hosts.SelectedIndex = selected;
                _port.Value = Math.Max(_port.Minimum, Math.Min(_port.Maximum, config.Port));
                _plugins.Items.Clear();
                foreach (var p in core.Plugins) _plugins.Items.Add($"{p.Name}  ({p.Id})");
                if (core.Plugins.Count == 0) _plugins.Items.Add("None found. Put plugin folders in: " + AgentCore.PluginRoots().Last());
                _running.Items.Clear();
                foreach (var r in core.Running) _running.Items.Add(r);
                _startWithWindows.Checked = StartsWithWindows();
                _acceptFiles.Checked = config.AcceptFiles;
                _receiveFolder.Text = config.ReceiveFolderOrDefault;
                _sendTo.Checked = config.SendToShortcuts;
            }
            finally { _loading = false; }
        }

        private static bool StartsWithWindows()
        {
            try { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k?.GetValue(RunValue) != null; }
            catch { return false; }
        }

        /// <summary>The user's own choice (this checkbox): their sign-in starts the agent, quietly, in the tray.</summary>
        private static void SetStartWithWindows(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue(RunValue, $"\"{Application.ExecutablePath}\" --background");
                    else k.DeleteValue(RunValue, throwOnMissingValue: false);
                }
                Log.Info($"Agent: start with Windows {(on ? "on" : "off")}");
            }
            catch (Exception ex) { MessageBox.Show("Couldn't change that: " + ex.Message, "InfiniDesktop Agent"); }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; } // keeps running in the tray
            base.OnFormClosing(e);
        }
    }
}
