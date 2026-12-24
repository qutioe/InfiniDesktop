using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace InfiniDesktop.Surface
{
    /// <summary>Phase 34: "About InfiniDesktop" from the tray menu: which version this is.</summary>
    internal sealed class AboutWindow : Window
    {
        private static AboutWindow _open;

        /// <summary>Shows it (or brings the one already open forward).</summary>
        /// <param name="report">Makes the diagnostics text (About ▸ Diagnostics).</param>
        public static void ShowAbout(Func<string> report)
        {
            if (_open != null) { _open.Activate(); return; }
            _open = new AboutWindow(report);
            _open.Closed += (s, e) => _open = null;
            _open.Show();
            _open.Activate();
        }

        private AboutWindow(Func<string> report)
        {
            Title = "About InfiniDesktop";
            WindowStyle = WindowStyle.ToolWindow;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Topmost = true; // opened from the tray: above everything, or it could open behind other windows
            ShowInTaskbar = false;
            Background = SurfaceTheme.B(SurfaceTheme.Panel);
            Resources.MergedDictionaries.Add(SurfaceTheme.Resources);

            string version = AppVersion.IsDevelopment ? "Development build: " + AppVersion.Name : "Version " + AppVersion.Name;
            string built = string.Join(" · ", new[]
            {
                AppVersion.BuildDate != null ? "Built " + AppVersion.BuildDate : null,
                AppVersion.Commit != null ? "commit " + AppVersion.Commit : null,
            }.Where(s => s != null));
            string system = $"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} · {AppVersion.WindowsName}";

            var icon = new Image { Width = 48, Height = 48, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Top };
            try
            {
                using (var ico = AppIcon.Load(new System.Drawing.Size(48, 48)))
                    icon.Source = Imaging.CreateBitmapSourceFromHIcon(ico.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            }
            catch (Exception ex) { Log.Info("About: icon unavailable: " + ex.Message); }

            var text = new StackPanel();
            text.Children.Add(Line("InfiniDesktop", 18, FontWeights.SemiBold, 1));
            text.Children.Add(Line(version, 13, FontWeights.Normal, 1));
            if (built.Length > 0) text.Children.Add(Line(built, 12, FontWeights.Normal, 0.7));
            text.Children.Add(Line(system, 12, FontWeights.Normal, 0.7));
            text.Children.Add(Line("An infinite canvas for the Windows desktop.", 12, FontWeights.Normal, 0.85, top: 10));
            text.Children.Add(Line("Free software under the GNU GPL, version 3. No warranty.", 12, FontWeights.Normal, 0.7));

            var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(18, 18, 18, 10) };
            top.Children.Add(icon);
            top.Children.Add(text);

            string details = $"InfiniDesktop {AppVersion.Line}{Environment.NewLine}{(built.Length > 0 ? built + Environment.NewLine : "")}{system}";
            var copy = SurfaceTheme.Button("Copy", null, (s, e) => { try { Clipboard.SetText(details); } catch (Exception ex) { Log.Info("About: copy failed: " + ex.Message); } });
            copy.ToolTip = "Copy the version details (for a bug report)";
            var diagnostics = SurfaceTheme.Button("Diagnostics…", "For a bug report: versions, graphics card, monitors and the log, to look over and copy" + (AppVersion.Repository != null ? ", and the page to report it on" : ""),
                                                  (s, e) => new DiagnosticsWindow(report()).Show());
            var links = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(76, 0, 12, 10) };
            if (AppVersion.Repository != null) links.Children.Add(SurfaceTheme.Button("Website", AppVersion.Repository, (s, e) => DiagnosticsWindow.OpenPage(AppVersion.Repository)));
            string licence = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LICENSE.txt");
            links.Children.Add(SurfaceTheme.Button("License", "GNU General Public License, version 3", (s, e) => DiagnosticsWindow.OpenPage(System.IO.File.Exists(licence) ? licence : "https://www.gnu.org/licenses/gpl-3.0.html")));
            links.Children.Add(SurfaceTheme.Button("Open the log", Log.FilePath, (s, e) => { Log.Flush(); DiagnosticsWindow.OpenPage(Log.FilePath); }));
            links.Children.Add(SurfaceTheme.Button("Settings folder", System.IO.Path.GetDirectoryName(AppSettings.PathOnDisk), (s, e) => DiagnosticsWindow.OpenPage(System.IO.Path.GetDirectoryName(AppSettings.PathOnDisk))));
            var close = SurfaceTheme.Button("Close", null, (s, e) => Close());
            close.IsDefault = true;
            close.IsCancel = true;
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(8, 0, 12, 12) };
            buttons.Children.Add(diagnostics);
            buttons.Children.Add(copy);
            buttons.Children.Add(close);

            var root = new StackPanel();
            root.Children.Add(top);
            root.Children.Add(links);
            root.Children.Add(buttons);
            Content = root;
        }

        private static TextBlock Line(string text, double size, FontWeight weight, double opacity, double top = 0) => new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = weight,
            Opacity = opacity,
            Foreground = SurfaceTheme.B(SurfaceTheme.Text),
            Margin = new Thickness(0, top, 0, 2),
        };
    }
}
