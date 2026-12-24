using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace InfiniDesktop.Surface
{
    /// <summary>
    /// 0.5: "InfiniDesktop.exe --remove-traces" (Settings ▸ Starting): shows what InfiniDesktop left on this computer
    /// (<see cref="Traces"/>), and after a question closes the running InfiniDesktop and removes what's ticked.
    /// </summary>
    internal sealed class RemoveTracesWindow : Window
    {
        public const string Arg = "--remove-traces";

        private readonly Traces _traces = new Traces();
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly StackPanel _body = new StackPanel { Margin = new Thickness(18, 14, 18, 14) };
        private readonly CheckBox _windows, _data, _files;
        private readonly TextBlock _filesText;
        private readonly Button _remove, _showFiles, _close;
        private List<string> _found = new List<string>();

        /// <summary>The whole run: its own window, no canvas.</summary>
        public static int Run() => new Application().Run(new RemoveTracesWindow());

        private RemoveTracesWindow()
        {
            Title = "Remove InfiniDesktop's traces";
            Width = 520;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.CanMinimize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = SurfaceTheme.B(SurfaceTheme.Panel);
            Resources.MergedDictionaries.Add(SurfaceTheme.Resources);
            Content = _body;

            Text("For when you stop using InfiniDesktop on this computer. It closes, and what's ticked here goes: files to the Recycle Bin. " +
                 "None of your own files are touched, only InfiniDesktop's.");
            string inWindows = _traces.InWindows();
            _windows = Tick("What it set up in Windows", inWindows.Length > 0);
            Text(inWindows.Length > 0 ? char.ToUpper(inWindows[0]) + inWindows.Substring(1) + "." : "Nothing.", dim: true);
            _data = Tick("Its settings and data", _traces.HasData);
            Text(_traces.HasData ? $"Settings, virtual desktops (the files in them stay where they are), pictures, saved passwords for plugins, and plugins you put there. In {_traces.DataFolder}" : "Nothing.", dim: true);
            _files = Tick("The arrangements saved in your folders", false);
            _files.IsEnabled = false;
            _filesText = Text("Looking for them…", dim: true);
            _showFiles = SurfaceTheme.Button("Show the list…", null, (s, e) => ShowFiles());
            _showFiles.HorizontalAlignment = HorizontalAlignment.Left;
            _showFiles.Margin = new Thickness(20, 4, 0, 0);
            _showFiles.Visibility = Visibility.Collapsed;
            _body.Children.Add(_showFiles);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, -2, 0) };
            _remove = SurfaceTheme.Button("Remove…", null, (s, e) => Remove());
            _close = SurfaceTheme.Button("Cancel", null, (s, e) => Close());
            _close.IsCancel = true;
            buttons.Children.Add(_remove);
            buttons.Children.Add(_close);
            _body.Children.Add(buttons);

            foreach (var c in new[] { _windows, _data, _files }) { c.Checked += (s, e) => Enable(); c.Unchecked += (s, e) => Enable(); }
            Enable();
            Loaded += async (s, e) => await Search();
            Closed += (s, e) => _stop.Cancel();
        }

        private void Enable() => _remove.IsEnabled = _windows.IsChecked == true || _data.IsChecked == true || _files.IsChecked == true;

        private async Task Search()
        {
            var places = _traces.PlacesToSearch();
            _found = await Task.Run(() => Traces.Search(places, _stop.Token, n => Dispatcher.BeginInvoke(new Action(() => { if (!_files.IsEnabled) _filesText.Text = $"Looking for them… {n:N0} folders so far"; }))));
            if (_stop.IsCancellationRequested) return;
            int folders = _found.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            await Dispatcher.InvokeAsync(() => { }); // the last count shown first
            _files.IsEnabled = _found.Count > 0;
            _showFiles.Visibility = _found.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            _filesText.Text = _found.Count == 0 ? "None found in your own folders or the ones you pinned."
                : $"Hidden {FolderNames} in {folders:N0} folder{(folders == 1 ? "" : "s")}: where the icons, zones, notes and windows are. If a folder is synced with other computers, they lose its arrangement too. " +
                  "Only your own folders, and any you pinned, are searched.";
        }

        private static string FolderNames => $"{Folder.FolderLayoutStore.FileName} and {Folder.FolderViewStore.DirectoryName}";

        private void ShowFiles()
        {
            var list = new Window
            {
                Title = "Arrangements saved in your folders", Owner = this, Width = 760, Height = 460, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Background,
                Content = new TextBox { Text = string.Join(Environment.NewLine, _found), IsReadOnly = true, TextWrapping = TextWrapping.NoWrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top, Margin = new Thickness(10) },
            };
            list.Resources.MergedDictionaries.Add(SurfaceTheme.Resources);
            list.ShowDialog();
        }

        private async void Remove()
        {
            bool windows = _windows.IsChecked == true, data = _data.IsChecked == true, files = _files.IsChecked == true;
            var what = new[] { windows ? "what it set up in Windows" : null, data ? "its settings and data (Recycle Bin)" : null, files ? $"{_found.Count:N0} arrangement file(s) in your folders (Recycle Bin)" : null }.Where(w => w != null);
            if (MessageBox.Show(this, "InfiniDesktop closes if it's running, and this is removed:\n\n• " + string.Join("\n• ", what) + "\n\nGo on?",
                                Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            _stop.Cancel();
            _body.IsEnabled = false;
            _filesText.Text = "Closing InfiniDesktop…";
            // While this holds InfiniDesktop's lock, no copy can start and write its files again.
            bool closed = await Task.Run(() => Program.CloseRunning(TimeSpan.FromSeconds(20)));
            using (var only = closed ? Program.KeepFromStarting() : null)
            {
                if (only == null)
                {
                    _body.IsEnabled = true;
                    _filesText.Text = "";
                    MessageBox.Show(this, "InfiniDesktop is still running, so nothing was removed. Close it (its icon by the clock ▸ Exit) and try again.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                bool ok = true;
                if (files) ok &= _traces.RemoveFiles(_found);
                if (windows) ok &= _traces.RemoveFromWindows(); // before the settings: they list the Send to shortcuts
                if (data) ok &= _traces.RemoveData();
                Done(ok);
            }
        }

        private void Done(bool ok)
        {
            string program = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            _body.Children.Clear();
            _body.IsEnabled = true;
            Text(ok ? "Done." : "Some of it couldn't be removed (a file was in use, or you chose to keep one). You can run this again.", bold: true);
            Text("To finish, delete InfiniDesktop's own folder:");
            Text(program, dim: true);
            Text("InfiniDesktop Agent, if you used it here, is a program of its own: turn off its start with Windows in its window, then delete its folder and %LOCALAPPDATA%\\InfiniDesktop Agent.", dim: true);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, -2, 0) };
            buttons.Children.Add(SurfaceTheme.Button("Show the folder", null, (s, e) => { try { Process.Start("explorer.exe", "/select,\"" + program + "\"")?.Dispose(); } catch (Exception ex) { Log.Info("Explorer didn't start: " + ex.Message); } }));
            buttons.Children.Add(SurfaceTheme.Button("Close", null, (s, e) => Close()));
            _body.Children.Add(buttons);
        }

        private CheckBox Tick(string text, bool on)
        {
            var c = new CheckBox { Content = new TextBlock { Text = text, FontWeight = FontWeights.SemiBold }, IsChecked = on, IsEnabled = on, Margin = new Thickness(0, 12, 0, 0) };
            _body.Children.Add(c);
            return c;
        }

        private TextBlock Text(string text, bool dim = false, bool bold = false)
        {
            var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(dim ? 20 : 0, 2, 0, 2), FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Foreground = SurfaceTheme.B(dim ? SurfaceTheme.Dim : SurfaceTheme.Text) };
            _body.Children.Add(t);
            return t;
        }
    }
}
