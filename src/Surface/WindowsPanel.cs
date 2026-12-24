using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace InfiniDesktop.Surface
{
    /// <summary>
    /// Phase 36 (#85, docs/phase36-decisions.md): the control surface's Windows tab, a taskbar for plugin windows. Every
    /// plugin window on every desktop, grouped by desktop: tap one to fly to it (its desktop opens if needed, a minimized
    /// one opens), with minimize and close beside it, and what its program costs. Below: windows closed this run, to open
    /// again as they were.
    /// </summary>
    internal sealed class WindowsPanel : DockPanel
    {
        private readonly ISurfaceHost _host;
        private readonly StackPanel _list = new StackPanel();
        private readonly DispatcherTimer _refresh;
        private string _shown; // what the list shows now (to skip rebuilding it for nothing)
        private static readonly Dictionary<string, ImageSource> Icons = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);

        public WindowsPanel(ISurfaceHost host)
        {
            _host = host;
            LastChildFill = true;
            var scroll = new ScrollViewer
            {
                Content = _list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                PanningMode = PanningMode.VerticalOnly, Margin = new Thickness(6, 0, 6, 6),
            };
            Children.Add(scroll);
            _host.WindowsChanged += Refresh;
            _refresh = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (s, e) => Refresh(), Dispatcher); // the cost figures
            IsVisibleChanged += (s, e) => { if (IsVisible) { Refresh(); _refresh.Start(); } else _refresh.Stop(); };
        }

        public void Refresh()
        {
            if (!IsVisible) return;
            var windows = _host.Windows;
            string key = string.Join("\n", windows.Select(w => $"{w.Key}|{w.Name}|{w.Title}|{w.Minimized}|{w.Maximized}|{w.Frameless}|{w.Focused}|{w.Running}|{w.Stopped}|{w.Shown}|{w.Monitor}|{(w.Cpu is double c ? Math.Round(c) : -1)}"));
            if (key == _shown) return;
            _shown = key;
            _list.Children.Clear();
            if (windows.Count == 0)
            {
                _list.Children.Add(new TextBlock
                {
                    Text = "No plugin windows yet. Add one from the canvas menu (right-click the canvas ▸ Add).",
                    TextWrapping = TextWrapping.Wrap, Foreground = SurfaceTheme.B(SurfaceTheme.Dim), Margin = new Thickness(6, 14, 6, 6),
                });
                return;
            }
            foreach (var group in windows.Where(w => !w.Closed).GroupBy(w => w.Desktop, StringComparer.OrdinalIgnoreCase))
            {
                var first = group.First();
                _list.Children.Add(SurfaceTheme.Heading(first.DesktopLabel + (first.Shown ? "  (shown now" + (first.Monitor != null ? ", " + first.Monitor : "") + ")" : "")));
                foreach (var w in group) _list.Children.Add(Row(w));
            }
            var closed = windows.Where(w => w.Closed).ToList();
            if (closed.Count > 0)
            {
                _list.Children.Add(SurfaceTheme.Heading("Closed recently (open again as they were)"));
                foreach (var w in closed) _list.Children.Add(ClosedRow(w));
            }
        }

        private FrameworkElement Row(WindowInfo w)
        {
            var grid = new Grid { Margin = new Thickness(0, 1, 0, 1) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var main = SurfaceTheme.Button(Describe(w), w.Shown ? "Go to this window" : "Open its desktop and go to this window", (s, e) => _host.ShowWindow(w.Key));
            main.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            if (w.Focused) main.Background = SurfaceTheme.B(Color.FromRgb(0x2E, 0x4A, 0x7A));
            Grid.SetColumn(main, 0);
            grid.Children.Add(main);
            if (w.Shown)
            {
                var min = SurfaceTheme.Button(SurfaceTheme.Glyph(w.Minimized ? "" : "", 12), w.Minimized ? "Open it (restore)" : "Minimize (fold it to an icon where it is)", (s, e) => _host.MinimizeWindow(w.Key));
                var close = SurfaceTheme.Button(SurfaceTheme.Glyph("", 12), "Close it (it can be opened again below)", (s, e) => _host.CloseWindow(w.Key));
                // Phase 39: frameless on/off (a frame glyph; highlighted while frameless).
                var frame = SurfaceTheme.Button(SurfaceTheme.Glyph("", 12), w.Frameless ? "Give it its frame back" : "Frameless: nothing drawn around it (Alt+drag moves it)", (s, e) => _host.ToggleFrameless(w.Key));
                if (w.Frameless) frame.Background = SurfaceTheme.B(Color.FromRgb(0x2E, 0x4A, 0x7A));
                Grid.SetColumn(frame, 1); Grid.SetColumn(min, 2); Grid.SetColumn(close, 3);
                grid.Children.Add(frame); grid.Children.Add(min); grid.Children.Add(close);
            }
            return grid;
        }

        private FrameworkElement ClosedRow(WindowInfo w)
        {
            var b = SurfaceTheme.Button(Describe(w), "Open it again, where it was, as it was", (s, e) => _host.ReopenWindow(w.ClosedIndex));
            b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            b.Opacity = 0.8;
            return b;
        }

        /// <summary>Icon, name and title, then a second line: its state and its program's cost.</summary>
        private static FrameworkElement Describe(WindowInfo w)
        {
            var row = new DockPanel { LastChildFill = true };
            var icon = new Image { Width = 22, Height = 22, Margin = new Thickness(0, 0, 10, 0), Source = IconFor(w.IconPath), VerticalAlignment = VerticalAlignment.Center };
            if (w.Minimized) icon.Opacity = 0.55;
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 4) };
            text.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(w.Title) ? w.Name : w.Name + " — " + w.Title, TextTrimming = TextTrimming.CharacterEllipsis,
                FontStyle = w.Minimized ? FontStyles.Italic : FontStyles.Normal, FontWeight = w.Focused ? FontWeights.SemiBold : FontWeights.Normal,
            });
            var details = new List<string>();
            if (w.Closed) details.Add("closed " + w.ClosedAt.ToString("t"));
            if (w.Minimized) details.Add("minimized");
            if (w.Maximized) details.Add("maximized");
            if (w.Pinned) details.Add("pinned to the screen");
            if (w.Remote) details.Add("on another computer");
            if (w.Stopped) details.Add("stopped");
            else if (w.Shown && !w.Closed && !w.Running && !w.Remote) details.Add("not running");
            if (w.Cpu is double cpu) details.Add($"CPU {cpu:0.#}%" + (w.SharedBy > 1 ? $" (its program, shared by {w.SharedBy} windows)" : ""));
            if (!w.Shown && !w.Closed) details.Add("as last saved");
            if (details.Count > 0)
                text.Children.Add(new TextBlock { Text = string.Join(" · ", details), FontSize = 11.5, Foreground = SurfaceTheme.B(SurfaceTheme.Dim), TextTrimming = TextTrimming.CharacterEllipsis });
            row.Children.Add(text);
            return row;
        }

        private static ImageSource IconFor(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            if (Icons.TryGetValue(path, out var cached)) return cached;
            ImageSource source = null;
            try
            {
                if (File.Exists(path))
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad; // the file isn't kept open
                    bmp.DecodePixelWidth = 44;
                    bmp.UriSource = new Uri(path);
                    bmp.EndInit();
                    bmp.Freeze();
                    source = bmp;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is NotSupportedException || ex is UriFormatException || ex is InvalidOperationException) { }
            Icons[path] = source;
            return source;
        }
    }
}
