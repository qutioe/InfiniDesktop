using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace InfiniDesktop.Surface
{
    /// <summary>
    /// Phase 16: a remote well's folder on another computer. A small dark window: the drives, then folders, one level at
    /// a time, listed by that computer's agent (folder names only). Double-click or Open goes in, Up goes out; Choose takes
    /// the selected folder, or the one being shown if none is selected.
    /// </summary>
    internal sealed class RemoteFolderPicker : Window
    {
        private readonly Func<string, Task<List<string>>> _list;
        private readonly ListBox _folders = new ListBox { Width = 420, Height = 300, Margin = new Thickness(12, 6, 12, 6) };
        private readonly TextBox _path = new TextBox { Margin = new Thickness(12, 12, 12, 0), Width = 420 };
        private readonly TextBlock _status = new TextBlock { Margin = new Thickness(12, 4, 12, 0), TextTrimming = TextTrimming.CharacterEllipsis, Width = 420 };
        private readonly Button _up, _choose;
        private string _current; // null: the drives
        private int _request;
        public string Answer { get; private set; }

        public RemoteFolderPicker(string title, Func<string, Task<List<string>>> list, string start)
        {
            _list = list;
            Title = title;
            WindowStyle = WindowStyle.ToolWindow;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Topmost = true; // from the canvas: above everything, or it could open behind other windows
            ShowInTaskbar = false;
            Background = SurfaceTheme.B(SurfaceTheme.Panel);
            Resources.MergedDictionaries.Add(SurfaceTheme.Resources);
            _status.Foreground = SurfaceTheme.B(SurfaceTheme.Text);
            // A path can be typed or pasted too (Enter goes there): quicker than clicking down a long way.
            _path.PreviewKeyDown += (s, e) => { if (e.Key == Key.Enter) { e.Handled = true; _ = Show(_path.Text.Trim().Length == 0 ? null : _path.Text.Trim()); } };

            _up = SurfaceTheme.Button("Up", null, (s, e) => _ = Show(Parent(_current)));
            var open = SurfaceTheme.Button("Open", null, (s, e) => { if (_folders.SelectedItem is ListBoxItem i) _ = Show((string)i.Tag); });
            _choose = SurfaceTheme.Button("Choose", null, (s, e) => Finish());
            _choose.IsDefault = true;
            var cancel = SurfaceTheme.Button("Cancel", null, (s, e) => DialogResult = false);
            cancel.IsCancel = true;
            _folders.MouseDoubleClick += (s, e) => { if (_folders.SelectedItem is ListBoxItem i) _ = Show((string)i.Tag); };
            _folders.KeyDown += (s, e) => { if (e.Key == Key.Back) _ = Show(Parent(_current)); };

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(8, 0, 8, 8) };
            foreach (var b in new[] { _up, open, _choose, cancel }) buttons.Children.Add(b);
            var root = new StackPanel();
            root.Children.Add(_path);
            root.Children.Add(_status);
            root.Children.Add(_folders);
            root.Children.Add(buttons);
            Content = root;
            Loaded += (s, e) => _ = Show(string.IsNullOrWhiteSpace(start) ? null : start);
        }

        private static string Parent(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string trimmed = path.TrimEnd('\\');
            int i = trimmed.LastIndexOf('\\');
            return i < 0 ? null : i <= 2 ? trimmed.Substring(0, i + 1) : trimmed.Substring(0, i); // "D:\" stays a root
        }

        /// <summary>Lists <paramref name="path"/> (null: the drives). True if it could be listed (and is now the one shown).</summary>
        private async Task<bool> Show(string path)
        {
            int request = ++_request;
            _path.Text = path ?? "";
            _status.Text = "Loading…";
            _folders.Items.Clear();
            _up.IsEnabled = path != null;
            _choose.IsEnabled = false;
            try
            {
                var list = await _list(path);
                if (request != _request) return false; // a later click won
                _current = path;
                _path.Text = path ?? "";
                _status.Text = path == null ? "Drives" : list.Count == 1 ? "1 folder" : $"{list.Count} folders";
                foreach (var f in list)
                {
                    string name = path == null ? f : Path.GetFileName(f.TrimEnd('\\'));
                    _folders.Items.Add(new ListBoxItem { Content = string.IsNullOrEmpty(name) ? f : name, Tag = f });
                }
                if (list.Count == 0) _folders.Items.Add(new ListBoxItem { Content = "(no folders inside)", IsEnabled = false });
                _choose.IsEnabled = true;
                return true;
            }
            catch (Exception ex)
            {
                if (request != _request) return false;
                _current = path;
                _path.Text = path ?? "";
                _status.Text = ex.Message;
                _choose.IsEnabled = false; // a folder that can't be listed (mistyped, no access) isn't offered
                return false;
            }
        }

        private async void Finish()
        {
            // A typed or pasted path that isn't the one shown yet: it's listed first, and taken only if that worked.
            string typed = _path.Text.Trim();
            if (_folders.SelectedItem == null && typed.Length > 0 && !string.Equals(typed, _current ?? "", StringComparison.OrdinalIgnoreCase) && !await Show(typed)) return;
            string chosen = _folders.SelectedItem is ListBoxItem i && i.Tag is string tag ? tag : _current;
            if (string.IsNullOrEmpty(chosen)) return; // "Drives" itself isn't a folder
            Answer = chosen;
            DialogResult = true;
        }

        public static string Pick(string title, Func<string, Task<List<string>>> list, string start)
        {
            var w = new RemoteFolderPicker(title, list, start);
            return w.ShowDialog() == true ? w.Answer : null;
        }
    }
}
