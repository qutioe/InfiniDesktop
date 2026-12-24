using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using InfiniDesktop.Virtual;

namespace InfiniDesktop.Surface
{
    /// <summary>
    /// The rule editor (Phase 7 decision B2): one small, touch-friendly window for a virtual desktop's rules (several,
    /// each with its folders) or a zone's single rule (its own folder only, D2). Edits copies; the caller takes
    /// <see cref="Rules"/> when <see cref="Window.ShowDialog"/> returns true.
    /// </summary>
    internal sealed class RuleEditorWindow : Window
    {
        private readonly bool _zoneMode;
        private readonly IReadOnlyList<(string id, string name)> _zones;
        private readonly StackPanel _tabs = new StackPanel { Orientation = Orientation.Horizontal };
        private readonly StackPanel _fields = new StackPanel { Margin = new Thickness(12, 4, 12, 8) };
        private RuleRecord _current;

        // Field controls for the current rule.
        private TextBox _name, _patterns, _modified, _max, _days;
        private ListBox _folders;
        private CheckBox _subfolders, _newFiles;
        private RadioButton _expAck, _expDays, _expEither;
        private ComboBox _zone;

        /// <summary>The edited rules (empty for a zone means "no rule").</summary>
        public List<RuleRecord> Rules { get; }

        public RuleEditorWindow(string title, IEnumerable<RuleRecord> rules, bool zoneMode, IReadOnlyList<(string id, string name)> zones = null)
        {
            Title = title;
            _zoneMode = zoneMode;
            _zones = zones ?? Array.Empty<(string, string)>();
            Rules = rules.Select(Clone).ToList();
            Width = 560; Height = Math.Min(720, SystemParameters.WorkArea.Height - 20);
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Topmost = true;
            ShowInTaskbar = false;
            Background = SurfaceTheme.B(SurfaceTheme.Panel);
            Foreground = SurfaceTheme.B(SurfaceTheme.Text); // text in nested panels inherits it
            Resources.MergedDictionaries.Add(SurfaceTheme.Resources);

            var root = new DockPanel();
            var top = new WrapPanel { Margin = new Thickness(8, 8, 8, 0) };
            if (!zoneMode)
            {
                top.Children.Add(_tabs);
                top.Children.Add(SurfaceTheme.Button(SurfaceTheme.GlyphText(SurfaceTheme.GAdd, "Add rule"), "A new rule for this desktop", (s, e) => AddRule()));
                top.Children.Add(SurfaceTheme.Button("Delete rule", "Remove the rule shown", (s, e) => DeleteRule()));
            }
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);

            var bottom = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(8) };
            if (zoneMode && Rules.Count > 0)
                bottom.Children.Add(SurfaceTheme.Button("Remove rule", "The zone goes back to plain positional membership", (s, e) => { Rules.Clear(); _current = null; DialogResult = true; }));
            var save = SurfaceTheme.Button("Save", null, (s, e) => { Commit(); DialogResult = true; });
            save.IsDefault = true;
            var cancel = SurfaceTheme.Button("Cancel", null, (s, e) => DialogResult = false);
            cancel.IsCancel = true;
            bottom.Children.Add(save);
            bottom.Children.Add(cancel);
            DockPanel.SetDock(bottom, Dock.Bottom);
            root.Children.Add(bottom);

            root.Children.Add(new ScrollViewer { Content = _fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, PanningMode = PanningMode.VerticalOnly });
            Content = root;

            if (Rules.Count == 0) Rules.Add(NewRule());
            Show(Rules[0]);
        }

        private RuleRecord NewRule() => new RuleRecord { Name = _zoneMode ? "Zone rule" : "Rule " + (Rules.Count + 1) }.Sanitized();

        private static RuleRecord Clone(RuleRecord r)
        {
            var ser = new DataContractJsonSerializer(typeof(RuleRecord));
            using (var ms = new MemoryStream())
            {
                ser.WriteObject(ms, r);
                ms.Position = 0;
                return ((RuleRecord)ser.ReadObject(ms)).Sanitized();
            }
        }

        private void AddRule()
        {
            Commit();
            var r = NewRule();
            Rules.Add(r);
            Show(r);
        }

        private void DeleteRule()
        {
            if (_current == null) return;
            Rules.Remove(_current);
            _current = null;
            if (Rules.Count == 0) Rules.Add(NewRule());
            Show(Rules[0]);
        }

        private void BuildTabs()
        {
            _tabs.Children.Clear();
            foreach (var r in Rules)
            {
                var rule = r;
                var t = new RadioButton { Content = string.IsNullOrWhiteSpace(r.Name) ? "Rule" : r.Name, GroupName = "rules", IsChecked = r == _current };
                t.Click += (s, e) => { if (rule != _current) { Commit(); Show(rule); } };
                _tabs.Children.Add(t);
            }
        }

        // ───────────────────────── Fields ─────────────────────────

        private void Show(RuleRecord r)
        {
            _current = r;
            _fields.Children.Clear();

            _fields.Children.Add(Label("Name"));
            _fields.Children.Add(_name = new TextBox { Text = r.Name ?? "" });

            if (!_zoneMode)
            {
                _fields.Children.Add(Label("Look in these folders"));
                _folders = new ListBox { MinHeight = 90, MaxHeight = 160, Background = SurfaceTheme.B(SurfaceTheme.Window), Foreground = SurfaceTheme.B(SurfaceTheme.Text), FontSize = 14 };
                foreach (var f in r.Folders) _folders.Items.Add(f);
                _fields.Children.Add(_folders);
                var row = new WrapPanel();
                row.Children.Add(SurfaceTheme.Button(SurfaceTheme.GlyphText(SurfaceTheme.GAdd, "Add folder…"), null, (s, e) => BrowseFolder()));
                string downloads = KnownFolders.Downloads();
                if (downloads != null) row.Children.Add(SurfaceTheme.Button("Add Downloads", downloads, (s, e) => AddFolder(downloads)));
                row.Children.Add(SurfaceTheme.Button("Remove selected", null, (s, e) => { if (_folders.SelectedItem != null) _folders.Items.Remove(_folders.SelectedItem); }));
                _fields.Children.Add(row);
                _fields.Children.Add(_subfolders = Check($"Include subfolders (up to {RuleRecord.Depth} levels)", r.Subfolders));
            }
            else _fields.Children.Add(Note("This zone looks at the files of the folder it's in. It needs file names, the new-files option or an age; a rule with none of them would pull in every file, so it counts as no rule."));

            _fields.Children.Add(Label("File names (e.g. *.pdf; report*; jpg) — empty for all files"));
            _fields.Children.Add(_patterns = new TextBox { Text = r.Patterns ?? "" });

            _fields.Children.Add(_newFiles = Check("New-files bin: show files while they're new", r.NewFiles));
            var exp = new StackPanel { Margin = new Thickness(28, 0, 0, 0) };
            exp.Children.Add(_expEither = Radio("Until opened or dismissed, or older than the days below (whichever first)", r.Expiry == "Either"));
            exp.Children.Add(_expAck = Radio("Until opened or dismissed", r.Expiry == "Acknowledged"));
            exp.Children.Add(_expDays = Radio("For the days below", r.Expiry == "Days"));
            var daysRow = new StackPanel { Orientation = Orientation.Horizontal };
            daysRow.Children.Add(new TextBlock { Text = "Days:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            daysRow.Children.Add(_days = new TextBox { Text = r.Days.ToString("0.##"), Width = 80 });
            exp.Children.Add(daysRow);
            _fields.Children.Add(exp);
            void SyncExpiry() => exp.IsEnabled = _newFiles.IsChecked == true;
            _newFiles.Click += (s, e) => SyncExpiry();
            SyncExpiry();

            var mod = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            mod.Children.Add(new TextBlock { Text = "Otherwise, only files changed in the last", VerticalAlignment = VerticalAlignment.Center });
            mod.Children.Add(_modified = new TextBox { Text = r.ModifiedWithinDays > 0 ? r.ModifiedWithinDays.ToString("0.##") : "", Width = 70, Margin = new Thickness(8, 0, 8, 0) });
            mod.Children.Add(new TextBlock { Text = "days (empty = any)", VerticalAlignment = VerticalAlignment.Center });
            _fields.Children.Add(mod);

            var max = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            max.Children.Add(new TextBlock { Text = "Show at most", VerticalAlignment = VerticalAlignment.Center });
            max.Children.Add(_max = new TextBox { Text = r.MaxCount.ToString(), Width = 70, Margin = new Thickness(8, 0, 8, 0) });
            max.Children.Add(new TextBlock { Text = $"files, newest first (up to {RuleRecord.Limit})", VerticalAlignment = VerticalAlignment.Center });
            _fields.Children.Add(max);

            if (!_zoneMode)
            {
                _fields.Children.Add(Label("Where the files go"));
                _zone = new ComboBox { MinHeight = 36, FontSize = 14 };
                _zone.Items.Add(new ComboBoxItem { Content = "An area of their own", Tag = null });
                foreach (var (id, name) in _zones) _zone.Items.Add(new ComboBoxItem { Content = "Zone: " + (string.IsNullOrEmpty(name) ? id : name), Tag = id });
                _zone.SelectedIndex = Math.Max(0, _zone.Items.Cast<ComboBoxItem>().ToList().FindIndex(i => (string)i.Tag == r.ZoneId));
                _fields.Children.Add(_zone);
            }

            if (r.Excluded.Count > 0)
            {
                var clear = SurfaceTheme.Button($"Let {r.Excluded.Count} removed file(s) back in", "Files you took out of this rule by hand", (s, e) => { _current.Excluded.Clear(); ((Button)s).IsEnabled = false; });
                clear.HorizontalAlignment = HorizontalAlignment.Left;
                clear.Margin = new Thickness(0, 12, 0, 0);
                _fields.Children.Add(clear);
            }
            BuildTabs();
        }

        /// <summary>Copies the fields back into the rule shown.</summary>
        private void Commit()
        {
            var r = _current;
            if (r == null) return;
            r.Name = string.IsNullOrWhiteSpace(_name.Text) ? r.Name : _name.Text.Trim();
            if (!_zoneMode)
            {
                r.Folders = _folders.Items.Cast<string>().ToList();
                r.Subfolders = _subfolders.IsChecked == true;
                r.ZoneId = (_zone.SelectedItem as ComboBoxItem)?.Tag as string;
            }
            r.Patterns = _patterns.Text.Trim();
            r.NewFiles = _newFiles.IsChecked == true;
            r.Expiry = _expAck.IsChecked == true ? "Acknowledged" : _expDays.IsChecked == true ? "Days" : "Either";
            if (Number(_days.Text, out double d) && d > 0) r.Days = d;
            r.ModifiedWithinDays = Number(_modified.Text, out double m) && m > 0 ? m : 0;
            if (int.TryParse(_max.Text, out int n)) r.MaxCount = n;
            r.Sanitized();
        }

        /// <summary>"1.5" and "1,5" both, whatever the country's settings.</summary>
        internal static bool Number(string text, out double value) =>
            double.TryParse((text ?? "").Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value);

        private void BrowseFolder()
        {
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = "A folder for this rule to look in" })
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) AddFolder(dlg.SelectedPath);
        }

        private void AddFolder(string path)
        {
            if (string.IsNullOrEmpty(path) || _folders.Items.Cast<string>().Any(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase))) return;
            _folders.Items.Add(path);
        }

        private static TextBlock Label(string text) => new TextBlock { Text = text, Margin = new Thickness(0, 12, 0, 4), Foreground = SurfaceTheme.B(SurfaceTheme.Dim), TextWrapping = TextWrapping.Wrap };
        private static TextBlock Note(string text) => new TextBlock { Text = text, Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap };

        private static CheckBox Check(string text, bool value) =>
            new CheckBox { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 11.5 }, IsChecked = value, Margin = new Thickness(0, 10, 0, 0) };

        private static RadioButton Radio(string text, bool value)
        {
            // A plain radio (not the toolbar style), large enough to tap.
            var r = new RadioButton { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, IsChecked = value, GroupName = "expiry", MinHeight = 36, VerticalContentAlignment = VerticalAlignment.Center, Foreground = SurfaceTheme.B(SurfaceTheme.Text), FontSize = 14 };
            r.Style = new Style(typeof(RadioButton)); // not the surface's button-like RadioButton style
            return r;
        }
    }
}
