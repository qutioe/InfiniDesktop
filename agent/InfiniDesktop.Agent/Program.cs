using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using InfiniDesktop.Plugins;

namespace InfiniDesktop.Agent
{
    /// <summary>
    /// InfiniDesktop Agent (Phase 12): a tray program for the computers whose plugins you want to see on InfiniDesktop
    /// elsewhere. One copy per user (a second start just opens the first one's window).
    /// </summary>
    internal static class Program
    {
        /// <summary>
        /// Testing (INFINI_AGENT_DATA set): a test agent is a separate "one copy", so it runs beside the user's own agent
        /// instead of just opening that one's window.
        /// </summary>
        internal static readonly string TestSuffix = Environment.GetEnvironmentVariable("INFINI_AGENT_DATA") is string t && t.Length > 0
            ? "." + ((uint)t.ToLowerInvariant().GetHashCode()).ToString("x8") : "";
        private static readonly string MutexName = "InfiniDesktop.Agent.SingleInstance" + TestSuffix;
        private static readonly string ShowMessageName = "InfiniDesktop.Agent.Show" + TestSuffix;

        /// <summary>Phase 24: "InfiniDesktop.Agent.exe --stop" asks the running agent to exit (the updater uses it).</summary>
        internal static readonly string StopEventName = "InfiniDesktop.Agent.Stop" + TestSuffix;

        [STAThread]
        private static void Main(string[] args)
        {
            if (args.Any(a => string.Equals(a, "--stop", StringComparison.OrdinalIgnoreCase)))
            {
                if (EventWaitHandle.TryOpenExisting(StopEventName, out var stop)) using (stop) stop.Set();
                return;
            }
            using (var mutex = new Mutex(true, MutexName, out bool first))
            {
                if (!first)
                {
                    // Send to ▸ InfiniDesktop: the running copy sends the files; otherwise it opens its window.
                    if (SendToShortcuts.Parse(args) is var (host, files) && files.Count > 0) NativeShow.SendFiles(host, files);
                    else NativeShow.Broadcast(ShowMessageName);
                    return;
                }
                Log.Reset();
                Log.Info($"InfiniDesktop Agent {AppVersion.Line}, built {AppVersion.BuildDate ?? "(unknown)"}"); // Phase 34
                Log.Info($"Agent starting on {Environment.MachineName}");
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var context = new AgentContext(ShowMessageName, args)) Application.Run(context);
                Log.Info("Agent exiting");
                Log.Flush();
            }
        }
    }

    /// <summary>The tray icon, the window, and the agent core, for as long as the agent runs.</summary>
    internal sealed class AgentContext : ApplicationContext
    {
        private readonly NotifyIcon _tray;
        private readonly AgentCore _core = new AgentCore();
        private readonly AgentConfig _config = AgentConfig.Load();
        private readonly SynchronizationContext _ui;
        private readonly NativeShow _showListener;
        private AgentWindow _window;
        private readonly EventWaitHandle _stop;

        public AgentContext(string showMessageName, string[] args)
        {
            _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            _core.Confirm = ConfirmOnUiThread;
            _core.StatusChanged += () => _ui.Post(_ => { UpdateTray(); _window?.Refresh(_core, _config); }, null);
            _core.Notice += (title, text) => _ui.Post(_ => _tray.ShowBalloonTip(5000, title, text, ToolTipIcon.Info), null);
            _core.NamesChanged += () => _ui.Post(_ => UpdateSendTo(), null);

            var menu = new ContextMenuStrip();
            menu.Items.Add("Open InfiniDesktop Agent", null, (s, e) => ShowWindow());
            var send = new ToolStripMenuItem("Send files to");
            menu.Items.Add(send);
            menu.Opening += (s, e) => FillSendMenu(send);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, (s, e) => ExitThread());
            _tray = new NotifyIcon { Icon = AppIcon.Small, Text = "InfiniDesktop Agent", ContextMenuStrip = menu, Visible = true };
            _tray.DoubleClick += (s, e) => ShowWindow();
            _showListener = new NativeShow(showMessageName, ShowWindow, (host, files) => SendWhenConnected(host, files));

            // Phase 24: --stop from another run (the updater) exits cleanly, as the tray's Exit does.
            _stop = new EventWaitHandle(false, EventResetMode.AutoReset, Program.StopEventName);
            ThreadPool.RegisterWaitForSingleObject(_stop, (s, timedOut) => _ui.Post(_ => { Log.Info("Agent: asked to stop"); ExitThread(); }, null), null, Timeout.Infinite, executeOnlyOnce: true);

            _core.Start(_config);
            UpdateTray();
            UpdateSendTo();
            if (SendToShortcuts.Parse(args) is var (sendHost, sendFiles) && sendFiles.Count > 0)
                SendWhenConnected(sendHost, sendFiles); // Send to started the agent: it connects first
            // First run (nothing to connect to yet), or started by hand rather than at sign-in: show the window.
            else if (_config.Hosts.Count == 0 || Array.IndexOf(args, "--background") < 0) ShowWindow();
        }

        /// <summary>The tray's Send files to ▸: one entry per InfiniDesktop computer connected now.</summary>
        private void FillSendMenu(ToolStripMenuItem send)
        {
            send.DropDownItems.Clear();
            var hosts = _core.ConnectedHosts;
            foreach (var (host, name) in hosts)
                send.DropDownItems.Add(name + "…", null, (s, e) => PickAndSend(host, name));
            send.Enabled = hosts.Count > 0;
            send.Text = hosts.Count > 0 ? "Send files to" : "Send files to (not connected)";
        }

        private void PickAndSend(string host, string name)
        {
            using (var dlg = new OpenFileDialog { Title = $"Copy to InfiniDesktop on {name}", Multiselect = true })
                if (dlg.ShowDialog() == DialogResult.OK && dlg.FileNames.Length > 0)
                    _ = _core.SendFiles(host, dlg.FileNames);
        }

        /// <summary>Explorer's Send to: the agent may have just started, so it waits up to 20 s for that connection.</summary>
        private async void SendWhenConnected(string host, List<string> files)
        {
            for (int i = 0; i < 100 && !_core.ConnectedHosts.Any(h => string.Equals(h.host, host, StringComparison.OrdinalIgnoreCase)); i++)
                await System.Threading.Tasks.Task.Delay(200);
            await _core.SendFiles(host, files);
        }

        /// <summary>Makes or removes the Send to shortcuts to match the checkbox and the computers' names.</summary>
        private void UpdateSendTo()
        {
            if (!_config.SendToShortcuts && _config.SendToMade.Count == 0) return;
            var hosts = _config.Hosts.Select(h => (h, _core.KnownHosts.FirstOrDefault(k => string.Equals(k.host, h, StringComparison.OrdinalIgnoreCase)).name ?? h)).ToList();
            if (SendToShortcuts.Update(_config, hosts)) _config.Save();
        }

        private bool ConfirmOnUiThread(PluginManifest m)
        {
            bool yes = false;
            _ui.Send(_ => yes = MessageBox.Show(
                $"Allow the plugin “{m.Name}” to run on this computer for InfiniDesktop?\n\n{m.ExecutablePath}\n\n" +
                "Plugins run as you, with the same access to your files as any program you install. Only allow plugins you trust.",
                "InfiniDesktop Agent", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes, null);
            return yes;
        }

        private void ShowWindow()
        {
            if (_window == null || _window.IsDisposed)
            {
                _window = new AgentWindow();
                _window.SettingsChanged += () => { _config.Save(); _core.Start(_config); UpdateSendTo(); _window.Refresh(_core, _config); };
                _window.SendToChanged += () => { UpdateSendTo(); _config.Save(); };
            }
            _window.Refresh(_core, _config);
            _window.Show();
            if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
            _window.Activate();
        }

        private void UpdateTray()
        {
            int connected = 0, total = 0;
            foreach (var (_, status) in _core.Status) { total++; if (status == "Connected") connected++; }
            string text = total == 0 ? "InfiniDesktop Agent: not set up" : $"InfiniDesktop Agent: {connected} of {total} connected, {_core.Running.Count} running";
            _tray.Text = text.Length > 63 ? text.Substring(0, 63) : text;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _core.Dispose();
                _showListener.Dispose();
                _tray.Visible = false;
                _tray.Dispose();
                _window?.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// A registered window message: a second start of the agent asks the first one to open its window. Phase 16: or, from
    /// Explorer's Send to, hands it files to send (WM_COPYDATA to this window, found by its title).
    /// </summary>
    internal sealed class NativeShow : NativeWindow, IDisposable
    {
        private static readonly string Title = "InfiniDesktop Agent: messages" + Program.TestSuffix;
        private const int WM_COPYDATA = 0x004A;
        private const int SendFilesTag = 0x49444631; // "IDF1"
        private readonly int _message;
        private readonly Action _show;
        private readonly Action<string, List<string>> _send;

        public NativeShow(string name, Action show, Action<string, List<string>> send)
        {
            _message = RegisterWindowMessage(name);
            _show = show;
            _send = send;
            CreateHandle(new CreateParams { Caption = Title }); // a top-level hidden window: it receives broadcasts
        }

        public static void Broadcast(string name) => PostMessage((IntPtr)0xFFFF, RegisterWindowMessage(name), IntPtr.Zero, IntPtr.Zero);

        /// <summary>Second start: the running agent sends these files to that InfiniDesktop computer.</summary>
        public static void SendFiles(string host, List<string> files)
        {
            IntPtr target = FindWindow(null, Title);
            if (target == IntPtr.Zero) return;
            string text = host + "\n" + string.Join("\n", files);
            IntPtr data = Marshal.StringToHGlobalUni(text);
            IntPtr cds = Marshal.AllocHGlobal(Marshal.SizeOf<CopyData>());
            try
            {
                Marshal.StructureToPtr(new CopyData { Tag = (IntPtr)SendFilesTag, Bytes = (text.Length + 1) * 2, Data = data }, cds, false);
                SendMessageTimeout(target, WM_COPYDATA, IntPtr.Zero, cds, 2 /* abort if hung */, 5000, out _);
            }
            finally { Marshal.FreeHGlobal(cds); Marshal.FreeHGlobal(data); }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == _message) _show();
            else if (m.Msg == WM_COPYDATA && m.LParam != IntPtr.Zero)
            {
                var cd = Marshal.PtrToStructure<CopyData>(m.LParam);
                if (cd.Tag == (IntPtr)SendFilesTag && cd.Bytes > 2 && cd.Bytes < 4 * 1024 * 1024)
                {
                    var lines = Marshal.PtrToStringUni(cd.Data, cd.Bytes / 2 - 1).Split('\n');
                    var files = lines.Skip(1).Where(f => System.IO.File.Exists(f) || System.IO.Directory.Exists(f)).ToList();
                    if (lines.Length > 1 && files.Count > 0) _send(lines[0], files);
                    m.Result = (IntPtr)1;
                    return;
                }
            }
            base.WndProc(ref m);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CopyData { public IntPtr Tag; public int Bytes; public IntPtr Data; }

        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, IntPtr w, IntPtr l, int flags, int timeout, out IntPtr result);

        public void Dispose() => DestroyHandle();

        [System.Runtime.InteropServices.DllImport("user32", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int RegisterWindowMessage(string name);
        [System.Runtime.InteropServices.DllImport("user32")]
        private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
    }
}
