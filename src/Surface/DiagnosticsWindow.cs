using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace InfiniDesktop.Surface
{
    /// <summary>0.5: About ▸ Diagnostics: exactly what would be copied, to read and change first; Copy; and the page to report a problem on.</summary>
    internal sealed class DiagnosticsWindow : Window
    {
        private readonly TextBox _text;
        private readonly TextBlock _status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 12, 0), TextWrapping = TextWrapping.Wrap, Foreground = SurfaceTheme.B(SurfaceTheme.Dim) };

        public DiagnosticsWindow(string report)
        {
            Title = "InfiniDesktop: diagnostics";
            Width = 720;
            Height = 560;
            MinWidth = 420;
            MinHeight = 300;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Topmost = true; // as About, which opens it
            Background = SurfaceTheme.B(SurfaceTheme.Panel);
            Resources.MergedDictionaries.Add(SurfaceTheme.Resources);

            var note = new TextBlock
            {
                Text = "For a bug report. Paths, quoted names and addresses are taken out, but look it over: names can remain. " +
                       "You can change the text here. Copy puts it on the clipboard; nothing is sent.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 12, 12, 8), Foreground = SurfaceTheme.B(SurfaceTheme.Text),
            };
            _text = new TextBox
            {
                Text = report, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Consolas"), FontSize = 12, Margin = new Thickness(12, 0, 12, 8),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top,
            };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(SurfaceTheme.Button("Copy", "Copy this text", (s, e) => Copy()));
            if (AppVersion.Repository != null)
                buttons.Children.Add(SurfaceTheme.Button("Report a problem…", "Copies this text and opens the page for a new report in your browser; paste it there", (s, e) => { if (Copy()) OpenPage(AppVersion.Repository + "/issues/new"); }));
            var close = SurfaceTheme.Button("Close", null, (s, e) => Close());
            close.IsCancel = true;
            buttons.Children.Add(close);
            var bottom = new DockPanel { Margin = new Thickness(12, 0, 8, 12) };
            DockPanel.SetDock(buttons, Dock.Right);
            bottom.Children.Add(buttons);
            bottom.Children.Add(_status);

            var root = new DockPanel();
            DockPanel.SetDock(note, Dock.Top);
            DockPanel.SetDock(bottom, Dock.Bottom);
            root.Children.Add(note);
            root.Children.Add(bottom);
            root.Children.Add(_text);
            Content = root;
        }

        private bool Copy()
        {
            try { Clipboard.SetDataObject(_text.Text, true); _status.Text = "Copied."; return true; }
            catch (System.Runtime.InteropServices.ExternalException ex) { _status.Text = "Another program is using the clipboard. Try again."; Log.Info("Diagnostics: copy failed: " + ex.Message); return false; }
        }

        /// <summary>A web page, folder or text file, in the program Windows opens it with.</summary>
        public static void OpenPage(string target)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); }
            catch (Exception ex) { Log.Info("Couldn't open it: " + ex.Message); }
        }
    }
}
