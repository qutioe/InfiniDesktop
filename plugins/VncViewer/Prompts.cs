using System;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace VncViewer
{
    /// <summary>
    /// The VNC password, remembered once given (your answer, Phase 15): encrypted for your Windows account on this
    /// computer (DPAPI), in %LOCALAPPDATA%\InfiniDesktop\vnc, never in a desktop's (possibly synced) layout.
    /// </summary>
    internal static class PasswordStore
    {
        private static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "vnc");

        private static string PathFor(string host, int port)
        {
            string name = host + "_" + port;
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return Path.Combine(Dir, name + ".bin");
        }

        public static string Load(string host, int port)
        {
            try
            {
                string path = PathFor(host, port);
                if (!File.Exists(path)) return null;
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
            }
            catch (Exception) { return null; } // unreadable (another account, another computer): ask again
        }

        public static void Save(string host, int port, string password)
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllBytes(PathFor(host, port), ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser));
        }

        public static void Forget(string host, int port)
        {
            try { File.Delete(PathFor(host, port)); } catch (Exception) { }
        }
    }

    /// <summary>Small dialogs of the plugin's own (on a thread of their own, so the plugin keeps running).</summary>
    internal static class Prompts
    {
        /// <summary>"Which computer?" → (host, port), or null if cancelled.</summary>
        public static (string host, int port)? AskComputer(string current)
        {
            string answer = null;
            RunDialog(() =>
            {
                using (var f = Form("VNC viewer: which computer?"))
                {
                    var label = new Label { Text = "Address or name of the computer running the VNC server (e.g. its VPN address), optionally with :port", Left = 12, Top = 12, Width = 400, Height = 34 };
                    var box = new TextBox { Text = current ?? "", Left = 12, Top = 50, Width = 400 };
                    f.ClientSize = new Size(424, 120);
                    AddButtons(f, 84);
                    f.Controls.AddRange(new Control[] { label, box });
                    if (f.ShowDialog() == DialogResult.OK) answer = box.Text.Trim();
                }
            });
            if (string.IsNullOrEmpty(answer)) return null;
            int port = 5900;
            int colon = answer.LastIndexOf(':');
            if (colon > 0 && int.TryParse(answer.Substring(colon + 1), out int p) && p > 0 && p < 65536) { port = p; answer = answer.Substring(0, colon); }
            else if (colon > 0 && int.TryParse(answer.Substring(colon + 1), out int display) && display >= 0 && display < 100) { port = 5900 + display; answer = answer.Substring(0, colon); }
            return (answer, port);
        }

        /// <summary>The password (and whether to remember it), or null if cancelled.</summary>
        public static (string password, bool remember)? AskPassword(string target, bool wasWrong)
        {
            (string, bool)? result = null;
            RunDialog(() =>
            {
                using (var f = Form("VNC password"))
                {
                    var label = new Label { Text = (wasWrong ? "That password didn't work. " : "") + $"VNC password for {target}:", Left = 12, Top = 12, Width = 460, Height = 34 };
                    var box = new TextBox { UseSystemPasswordChar = true, Left = 12, Top = 50, Width = 460 };
                    var remember = new CheckBox { Text = "Remember it on this computer (encrypted for your Windows account)", Checked = true, Left = 12, Top = 80, Width = 460, Height = 40 };
                    f.ClientSize = new Size(484, 164);
                    AddButtons(f, 128);
                    f.Controls.AddRange(new Control[] { label, box, remember });
                    if (f.ShowDialog() == DialogResult.OK) result = (box.Text, remember.Checked);
                }
            });
            return result;
        }

        private static Form Form(string title) => new Form
        {
            Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterScreen,
            MinimizeBox = false, MaximizeBox = false, TopMost = true, ShowInTaskbar = true, Font = SystemFonts.MessageBoxFont,
        };

        private static void AddButtons(Form f, int top)
        {
            var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Left = f.ClientSize.Width - 176, Top = top, Width = 80 };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = f.ClientSize.Width - 92, Top = top, Width = 80 };
            f.Controls.AddRange(new Control[] { ok, cancel });
            f.AcceptButton = ok;
            f.CancelButton = cancel;
            f.Shown += (s, e) => f.Activate();
        }

        private static void RunDialog(Action show)
        {
            var t = new Thread(() => { Application.EnableVisualStyles(); show(); }) { IsBackground = true };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
        }
    }
}
