using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using InfiniDesktop.Backgrounds;

namespace InfiniDesktop.Surface
{
    /// <summary>
    /// The background editor (Phase 8, design doc §10): for one desktop (its own background, or "use the default") or for
    /// the default of all desktops (a colour, a picture, or the Windows wallpaper; plus the grid). Every change is shown
    /// live through <c>preview</c>; the caller saves <see cref="Result"/> on OK and restores on Cancel.
    /// </summary>
    internal sealed class BackgroundEditorWindow : Window
    {
        private readonly bool _global;
        private readonly Action<BackgroundRecord, double> _preview;
        private readonly (double x, double y) _anchor;
        private BackgroundRecord _rec;          // what's being edited (never null while editing)
        private bool _useDefault;               // desktop mode: no background of its own
        private double _globalGrid;
        private bool _loading;

        private RadioButton _kindDefault, _kindColour, _kindImage, _kindWindows;
        private TextBox _hex;
        private Border _swatch;
        private TextBlock _imageName;
        private Slider _parallax, _scale, _imageOpacity, _grid;
        private TextBlock _parallaxLabel, _scaleLabel, _imageOpacityLabel, _gridLabel;
        private ComboBox _sizing, _overflow;
        private CheckBox _ownGrid;
        private StackPanel _imagePanel, _screenPanel, _canvasPanel;

        /// <summary>The background to save: null = "use the default" (desktop mode) or the plain default (global).</summary>
        public BackgroundRecord Result => Current();

        /// <summary>
        /// What the editor stands for now. "Use the default" with its own grid visibility is a Default record that carries
        /// only that (B5b); without one, null.
        /// </summary>
        private BackgroundRecord Current() =>
            !_useDefault ? _rec.Copy().Sanitized()
            : _rec.GridOpacity != null ? new BackgroundRecord { Kind = BackgroundRecord.Default, GridOpacity = _rec.GridOpacity }.Sanitized()
            : null;

        private bool _anchorSet; // a placed picture was centred on the view in this session
        public double GlobalGrid => _globalGrid;

        public BackgroundEditorWindow(bool global, BackgroundRecord current, double globalGrid, (double x, double y) anchor, Action<BackgroundRecord, double> preview)
        {
            _global = global;
            _preview = preview;
            _anchor = anchor;
            _globalGrid = globalGrid;
            _useDefault = !global && (current == null || current.Kind == BackgroundRecord.Default);
            _rec = (current != null && current.Kind != BackgroundRecord.Default ? current.Copy() : new BackgroundRecord { GridOpacity = current?.GridOpacity }).Sanitized();

            Title = global ? "Background — all desktops" : "Background — this desktop";
            Width = 520; SizeToContent = SizeToContent.Height; MaxHeight = Math.Min(900, SystemParameters.WorkArea.Height - 20);
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Topmost = true;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            Background = SurfaceTheme.B(SurfaceTheme.Panel);
            Foreground = SurfaceTheme.B(SurfaceTheme.Text);
            Resources.MergedDictionaries.Add(SurfaceTheme.Resources);
            AllowDrop = true;
            DragOver += (s, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
            Drop += (s, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] f && f.Length > 0) UseImage(f[0]); };

            var body = new StackPanel { Margin = new Thickness(14, 8, 14, 8) };

            // Kind.
            var kinds = new WrapPanel();
            if (!global) kinds.Children.Add(_kindDefault = Kind("Use the default"));
            kinds.Children.Add(_kindColour = Kind("Colour"));
            kinds.Children.Add(_kindImage = Kind("Picture"));
            if (global) kinds.Children.Add(_kindWindows = Kind("Windows wallpaper"));
            body.Children.Add(kinds);

            // Colour (also what shows around a single picture or through a faded one).
            body.Children.Add(Label("Colour"));
            var colourRow = new StackPanel { Orientation = Orientation.Horizontal };
            colourRow.Children.Add(_swatch = new Border { Width = 40, Height = 32, CornerRadius = new CornerRadius(4), BorderBrush = SurfaceTheme.B(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 8, 0) });
            colourRow.Children.Add(_hex = new TextBox { Width = 110 });
            _hex.TextChanged += (s, e) =>
            {
                if (_loading || BackgroundRecord.ParseColour(_hex.Text) == null) return;
                _rec.ColourHex = "#" + _hex.Text.Trim().TrimStart('#').ToUpperInvariant();
                if (_useDefault) { _useDefault = false; _rec.Kind = BackgroundRecord.Colour; } // typing a colour means "this colour", as Pick… does
                Sync();
                Changed();
            };
            colourRow.Children.Add(SurfaceTheme.Button("Pick…", "Choose a colour", (s, e) => PickColour()));
            body.Children.Add(colourRow);

            // Picture.
            _imagePanel = new StackPanel();
            _imagePanel.Children.Add(Label("Picture (or drop one onto this window)"));
            var imageRow = new StackPanel { Orientation = Orientation.Horizontal };
            imageRow.Children.Add(SurfaceTheme.Button("Choose picture…", null, (s, e) => { BrowseImage(); Sync(); }));
            imageRow.Children.Add(_imageName = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 300 });
            _imagePanel.Children.Add(imageRow);
            _imagePanel.Children.Add(SliderRow(out _parallaxLabel, out _parallax, 0, 1, () => $"Moves with the canvas: {(_parallax.Value <= 0.001 ? "no, fixed to the screen" : _parallax.Value >= 0.999 ? "fully" : $"{_parallax.Value:0.00} (depth)")}"));
            _screenPanel = new StackPanel();
            _screenPanel.Children.Add(Label("Sizing on the screen"));
            _screenPanel.Children.Add(_sizing = Combo("Fill", "Fit", "Stretch", "Center"));
            _imagePanel.Children.Add(_screenPanel);
            _canvasPanel = new StackPanel();
            _canvasPanel.Children.Add(Label("Beyond the picture's edges"));
            _canvasPanel.Children.Add(_overflow = Combo("Tile", "Single"));
            _canvasPanel.Children.Add(SliderRow(out _scaleLabel, out _scale, 0.25, 4, () => $"Size: {_scale.Value:0.00} × the screen"));
            _imagePanel.Children.Add(_canvasPanel);
            _imagePanel.Children.Add(SliderRow(out _imageOpacityLabel, out _imageOpacity, 0, 1, () => $"Picture visibility: {_imageOpacity.Value * 100:0} %"));
            body.Children.Add(_imagePanel);

            // Grid.
            body.Children.Add(Label("Grid"));
            if (!global)
            {
                _ownGrid = new CheckBox { Content = new TextBlock { Text = "Its own grid visibility (otherwise the default's)", FontSize = 11.5 }, Margin = new Thickness(0, 2, 0, 2) };
                _ownGrid.Click += (s, e) => { _rec.GridOpacity = _ownGrid.IsChecked == true ? _grid.Value : (double?)null; Sync(); Changed(); };
                body.Children.Add(_ownGrid);
            }
            body.Children.Add(SliderRow(out _gridLabel, out _grid, 0, 1, () => $"Grid visibility: {(_grid.Value <= 0.001 ? "off" : $"{_grid.Value * 100:0} %")}"));

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            var ok = SurfaceTheme.Button("OK", null, (s, e) => DialogResult = true);
            ok.IsDefault = true;
            var cancel = SurfaceTheme.Button("Cancel", null, (s, e) => DialogResult = false);
            cancel.IsCancel = true;
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            body.Children.Add(buttons);
            Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

            _parallax.ValueChanged += (s, e) =>
            {
                if (_loading) return;
                double before = _rec.Parallax;
                _rec.Parallax = Snap(_parallax.Value);
                // Leaving the screen for the canvas: centre the picture where you're looking (a Windows wallpaper or a
                // picture chosen earlier would otherwise sit wherever it was last centred, maybe far off screen).
                if (before <= 0.001 && _rec.Parallax > 0.001 && !_anchorSet) { (_rec.AnchorX, _rec.AnchorY) = _anchor; _anchorSet = true; }
                Sync();
                Changed();
            };
            _scale.ValueChanged += (s, e) => { if (_loading) return; _rec.Scale = _scale.Value; Changed(); };
            _imageOpacity.ValueChanged += (s, e) => { if (_loading) return; _rec.ImageOpacity = _imageOpacity.Value; Changed(); };
            _grid.ValueChanged += (s, e) =>
            {
                if (_loading) return;
                if (_global) _globalGrid = _grid.Value;
                else if (_ownGrid.IsChecked == true) _rec.GridOpacity = _grid.Value;
                Changed();
            };
            _sizing.SelectionChanged += (s, e) => { if (!_loading) { _rec.Sizing = (string)((ComboBoxItem)_sizing.SelectedItem).Content; Changed(); } };
            _overflow.SelectionChanged += (s, e) => { if (!_loading) { _rec.Overflow = (string)((ComboBoxItem)_overflow.SelectedItem).Content; Changed(); } };
            Sync();
        }

        /// <summary>Near the ends, the slider snaps to exactly 0 or 1 (screen-fixed and canvas are the common choices).</summary>
        private static double Snap(double v) => v < 0.03 ? 0 : v > 0.97 ? 1 : v;

        private RadioButton Kind(string text)
        {
            var r = new RadioButton { Content = text, GroupName = "kind" };
            r.Click += (s, e) =>
            {
                if (_loading) return;
                var (wasDefault, wasKind) = (_useDefault, _rec.Kind);
                _useDefault = r == _kindDefault;
                if (r == _kindColour) _rec.Kind = BackgroundRecord.Colour;
                else if (r == _kindImage)
                {
                    _rec.Kind = BackgroundRecord.Image;
                    if (_rec.ImageFile == null && !BrowseImage()) { (_useDefault, _rec.Kind) = (wasDefault, wasKind); } // cancelled: as it was
                }
                else if (r == _kindWindows) _rec.Kind = BackgroundRecord.Windows;
                Sync();
                Changed();
            };
            return r;
        }

        /// <summary>Controls ← the record.</summary>
        private void Sync()
        {
            _loading = true;
            try
            {
                if (_kindDefault != null) _kindDefault.IsChecked = _useDefault;
                _kindColour.IsChecked = !_useDefault && _rec.Kind == BackgroundRecord.Colour;
                _kindImage.IsChecked = !_useDefault && _rec.Kind == BackgroundRecord.Image;
                if (_kindWindows != null) _kindWindows.IsChecked = !_useDefault && _rec.Kind == BackgroundRecord.Windows;
                if (BackgroundRecord.ParseColour(_hex.Text) != BackgroundRecord.ParseColour(_rec.ColourHex)) _hex.Text = _rec.ColourHex;
                uint c = BackgroundRecord.ParseColour(_rec.ColourHex) ?? 0xFF131519;
                _swatch.Background = SurfaceTheme.B(Color.FromRgb((byte)(c >> 16), (byte)(c >> 8), (byte)c));
                bool picture = !_useDefault && _rec.Kind != BackgroundRecord.Colour;
                _imagePanel.Visibility = picture ? Visibility.Visible : Visibility.Collapsed;
                _imageName.Text = _rec.Kind == BackgroundRecord.Windows ? "Your Windows wallpaper" : _rec.ImageFile == null ? "(none)" : "Picture chosen";
                _parallax.Value = _rec.Parallax;
                bool fixedToScreen = _rec.Parallax <= 0.001;
                _screenPanel.Visibility = fixedToScreen ? Visibility.Visible : Visibility.Collapsed;
                _canvasPanel.Visibility = fixedToScreen ? Visibility.Collapsed : Visibility.Visible;
                _sizing.SelectedIndex = Array.IndexOf(new[] { "Fill", "Fit", "Stretch", "Center" }, _rec.Sizing) is int i && i >= 0 ? i : 0;
                _overflow.SelectedIndex = _rec.Overflow == "Single" ? 1 : 0;
                _scale.Value = _rec.Scale;
                _imageOpacity.Value = _rec.ImageOpacity;
                if (_global) _grid.Value = _globalGrid;
                else
                {
                    _ownGrid.IsChecked = _rec.GridOpacity != null;
                    _grid.Value = _rec.GridOpacity ?? _globalGrid;
                    _grid.IsEnabled = _rec.GridOpacity != null; // works with "Use the default" too (a grid-only override)
                }
                foreach (var (label, text) in new[] { (_parallaxLabel, _parallaxLabel.Tag), (_scaleLabel, _scaleLabel.Tag), (_imageOpacityLabel, _imageOpacityLabel.Tag), (_gridLabel, _gridLabel.Tag) })
                    if (text is Func<string> f) label.Text = f();
            }
            finally { _loading = false; }
        }

        private void Changed() => _preview(Current(), _globalGrid);

        private void PickColour()
        {
            uint c = BackgroundRecord.ParseColour(_rec.ColourHex) ?? 0xFF131519;
            using (var dlg = new System.Windows.Forms.ColorDialog { FullOpen = true, Color = System.Drawing.Color.FromArgb((int)c) })
            {
                if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
                _rec.ColourHex = $"#{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}";
                if (_useDefault) { _useDefault = false; _rec.Kind = BackgroundRecord.Colour; }
                Sync();
                Changed();
            }
        }

        /// <summary>True if a picture was chosen.</summary>
        private bool BrowseImage()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Choose a picture",
                Filter = "Pictures|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff;*.webp;*.heic|All files|*.*",
            };
            if (dlg.ShowDialog(this) == true) return UseImage(dlg.FileName);
            return false;
        }

        /// <summary>B4: the picture is copied into the app's own store; the original can go anywhere afterwards.</summary>
        private bool UseImage(string path)
        {
            try
            {
                _rec.ImageFile = BackgroundImages.Import(path);
                _rec.Kind = BackgroundRecord.Image;
                _useDefault = false;
                // A newly chosen picture placed on the canvas is centred where you're looking.
                (_rec.AnchorX, _rec.AnchorY) = _anchor;
                _anchorSet = true;
                Sync();
                Changed();
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"That file can't be used as a picture:\n{ex.Message}", "Background", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
        }

        // ───────────────────────── Little builders ─────────────────────────

        private static TextBlock Label(string text) => new TextBlock { Text = text, Margin = new Thickness(0, 12, 0, 4), Foreground = SurfaceTheme.B(SurfaceTheme.Dim) };

        private static ComboBox Combo(params string[] items)
        {
            var c = new ComboBox { MinHeight = 36, FontSize = 14, Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
            foreach (var i in items) c.Items.Add(new ComboBoxItem { Content = i });
            return c;
        }

        private StackPanel SliderRow(out TextBlock label, out Slider slider, double min, double max, Func<string> text)
        {
            var p = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            var l = new TextBlock { Tag = text };
            var s = new Slider { Minimum = min, Maximum = max, SmallChange = (max - min) / 100, LargeChange = (max - min) / 10 };
            s.ValueChanged += (o, e) => l.Text = text();
            p.Children.Add(l);
            p.Children.Add(s);
            label = l;
            slider = s;
            return p;
        }
    }
}
