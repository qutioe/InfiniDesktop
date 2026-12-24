using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using InfiniDesktop.Navigation;

namespace InfiniDesktop.Surface
{
    /// <summary>
    /// The map's second mode (design doc §8.3 mode 2, Phase 6 decision D4, a basic v1): the top-level stack, which can be
    /// reordered by dragging its grips (Home stays first, §5.1), and the folder tree of the current top-level entry,
    /// opened down to where you are. Tapping any entry goes there.
    /// </summary>
    internal sealed class OverviewPanel : DockPanel
    {
        private readonly ISurfaceHost _host;
        private readonly StackPanel _stack = new StackPanel();
        private readonly TreeView _tree = new TreeView
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = SurfaceTheme.B(SurfaceTheme.Text),
        };
        private bool _syncing;

        // Reordering drag.
        private FrameworkElement _dragRow;
        private string _dragPath;
        private double _dragStartY;

        /// <summary>#2 (Phase 21): the narrow list beside the map: names only, no reordering grips or buttons (the Desktops
        /// tab keeps those).</summary>
        private readonly bool _compact;

        public OverviewPanel(ISurfaceHost host, bool compact = false)
        {
            _host = host;
            _compact = compact;
            Margin = compact ? new Thickness(6, 6, 0, 6) : new Thickness(6);
            var top = new StackPanel();
            top.Children.Add(SurfaceTheme.Heading("DESKTOPS"));
            top.Children.Add(_stack);
            if (!compact)
            {
                var newVd = SurfaceTheme.Button(SurfaceTheme.GlyphText(SurfaceTheme.GAdd, "New virtual desktop"), "A desktop that gathers files from anywhere, by hand or by rules", (s, e) => _host.NewVirtualDesktop());
                newVd.HorizontalAlignment = HorizontalAlignment.Left;
                // Phase 17: any real folder in the stack, a root of its own like a drive.
                var pin = SurfaceTheme.Button(SurfaceTheme.GlyphText(SurfaceTheme.GAdd, "Add folder"), "Pin a folder to the stack: the real folder, as if you'd wheeled into it", (s, e) => _host.PinPickedFolder());
                var buttons = new WrapPanel();
                buttons.Children.Add(newVd);
                buttons.Children.Add(pin);
                top.Children.Add(buttons);
            }
            top.Children.Add(SurfaceTheme.Heading("FOLDERS"));
            SetDock(top, Dock.Top);
            Children.Add(top);
            ScrollViewer.SetPanningMode(_tree, PanningMode.VerticalOnly);
            if (compact) ScrollViewer.SetHorizontalScrollBarVisibility(_tree, ScrollBarVisibility.Disabled); // #2: narrow; long names are cut
            // Dark-theme selection instead of the system's white-on-blue (or grey when unfocused).
            _tree.Resources[SystemColors.HighlightBrushKey] = SurfaceTheme.B(Color.FromRgb(0x2E, 0x4A, 0x7A));
            _tree.Resources[SystemColors.HighlightTextBrushKey] = SurfaceTheme.B(SurfaceTheme.Text);
            _tree.Resources[SystemColors.InactiveSelectionHighlightBrushKey] = SurfaceTheme.B(Color.FromRgb(0x2E, 0x4A, 0x7A));
            _tree.Resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = SurfaceTheme.B(SurfaceTheme.Text);
            Children.Add(_tree);
            _tree.SelectedItemChanged += (s, e) =>
            {
                if (_syncing || !(e.NewValue is TreeViewItem item) || !(item.Tag is string path)) return;
                _host.Navigate(path);
            };
        }

        public void Refresh()
        {
            var state = _host.State;
            BuildStack(state);
            BuildTree(state);
        }

        // ───────────────────────── The top-level stack ─────────────────────────

        private void BuildStack(SurfaceState state)
        {
            _stack.Children.Clear();
            if (!state.HasNavigation) return;
            string currentRoot = state.Breadcrumb.Count > 0 ? state.Breadcrumb[0].path : null;
            var entries = _host.TopLevel;
            for (int i = 0; i < entries.Count; i++)
            {
                string path = entries[i];
                bool home = i == 0;
                bool isVirtual = _host.IsVirtual(path);
                bool current = currentRoot != null && NavigationModel.Same(path, currentRoot);
                var row = new DockPanel { MinHeight = SurfaceTheme.Target, Tag = path };
                if (!_compact)
                {
                    var grip = new Border
                    {
                        Width = SurfaceTheme.Target, Background = Brushes.Transparent, Cursor = home ? Cursors.Arrow : Cursors.SizeNS,
                        Child = home ? SurfaceTheme.Glyph(SurfaceTheme.GHome, 14) : SurfaceTheme.Glyph(SurfaceTheme.GDrag, 14),
                        ToolTip = home ? "Home always comes first" : "Drag to reorder",
                    };
                    if (!home) AttachReorder(grip, row, path);
                    SetDock(grip, Dock.Left);
                    row.Children.Add(grip);
                }
                var go = SurfaceTheme.Button(new TextBlock
                {
                    Text = isVirtual ? "▦  " + _host.Label(path) : _host.Label(path) + (home || _compact ? "" : "   " + path),
                    FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = current ? SurfaceTheme.B(SurfaceTheme.Accent) : SurfaceTheme.B(SurfaceTheme.Text),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                }, isVirtual ? "Virtual desktop" : path, (s, e) => _host.Navigate(path));
                go.HorizontalContentAlignment = HorizontalAlignment.Left;
                if (_compact) { go.MinWidth = 0; go.Padding = new Thickness(6, 0, 4, 0); }
                go.HorizontalAlignment = HorizontalAlignment.Stretch;
                row.Children.Add(go);
                if (isVirtual) MakeVirtualEntry(go, path);
                else if (_host.IsPinned(path)) MakePinnedEntry(go, path);
                _stack.Children.Add(row);
            }
        }

        /// <summary>
        /// Phase 7 E1/A4: a virtual desktop's entry takes dropped files (from Explorer; canvas icons are handled by the
        /// app through <see cref="ControlSurfaceWindow.VirtualDesktopAt"/>) and has its own menu.
        /// </summary>
        private void MakeVirtualEntry(FrameworkElement entry, string vpath)
        {
            entry.Tag = vpath;
            entry.AllowDrop = true;
            entry.DragOver += (s, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Link : DragDropEffects.None; e.Handled = true; };
            entry.Drop += (s, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) _host.AddToVirtual(vpath, paths); e.Handled = true; };
            Menus.AttachContextMenu(entry, () =>
            {
                var m = new ContextMenu();
                m.Items.Add(Menus.Item("Open", () => _host.Navigate(vpath)));
                m.Items.Add(Menus.Item("Add files…", () => _host.AddFilesToVirtual(vpath)));
                m.Items.Add(Menus.Item("Add a folder…", () => _host.AddFolderToVirtual(vpath)));
                m.Items.Add(Menus.Item("Show in Explorer's Send to", () => _host.ToggleSendTo(vpath), isChecked: _host.IsInSendTo(vpath)));
                m.Items.Add(Menus.Item("Rules…", () => _host.OpenRules(vpath)));
                m.Items.Add(Menus.Item("Rename…", () => _host.RenameVirtual(vpath)));
                m.Items.Add(Menus.Item("Delete virtual desktop", () => _host.DeleteVirtual(vpath)));
                return m;
            });
        }

        /// <summary>Phase 17: a pinned folder's entry: its menu unpins it (the folder itself stays).</summary>
        private void MakePinnedEntry(FrameworkElement entry, string path)
        {
            Menus.AttachContextMenu(entry, () =>
            {
                var m = new ContextMenu();
                m.Items.Add(Menus.Item("Open", () => _host.Navigate(path)));
                m.Items.Add(Menus.Item("Remove from the stack (the folder stays)", () => _host.UnpinFolder(path)));
                return m;
            });
        }

        /// <summary>The virtual desktop whose entry is under a point of this panel, or null.</summary>
        public string VirtualDesktopAt(Point p)
        {
            var hit = InputHitTest(p) as DependencyObject;
            for (var d = hit; d != null && d != this; d = VisualTreeHelper.GetParent(d))
                if (d is FrameworkElement fe && fe.Tag is string s && _host.IsVirtual(s)) return s;
            return null;
        }

        private void AttachReorder(FrameworkElement grip, FrameworkElement row, string path)
        {
            System.Windows.Input.Stylus.SetIsPressAndHoldEnabled(grip, false);
            void Begin(double y)
            {
                _dragRow = row; _dragPath = path; _dragStartY = y;
                row.Opacity = 0.6;
            }
            void Follow(double y) { if (_dragRow == row) row.RenderTransform = new TranslateTransform(0, y - _dragStartY); }
            grip.MouseLeftButtonDown += (s, e) =>
            {
                Begin(e.GetPosition(_stack).Y);
                grip.CaptureMouse();
                e.Handled = true;
            };
            grip.MouseMove += (s, e) => { if (grip.IsMouseCaptured) Follow(e.GetPosition(_stack).Y); };
            grip.MouseLeftButtonUp += (s, e) =>
            {
                if (_dragRow != row) return;
                double y = e.GetPosition(_stack).Y;
                grip.ReleaseMouseCapture();
                Drop(y);
            };
            grip.LostMouseCapture += (s, e) => { if (_dragRow == row) EndDrag(); };
            // #64: a finger on the control surface (no mouse involved).
            SurfaceTouch.SetDrag(grip, new TouchDrag(
                at => { Begin(grip.TranslatePoint(at, _stack).Y); return true; },
                at => Follow(grip.TranslatePoint(at, _stack).Y),
                at => { if (_dragRow == row) Drop(grip.TranslatePoint(at, _stack).Y); }));

            void Drop(double y)
            {
                EndDrag();
                // The row the pointer ended over decides the new position (never above Home, which is row 0).
                int target = 0, self = _stack.Children.IndexOf(row);
                for (int i = 0; i < _stack.Children.Count; i++)
                {
                    if (i == self) continue; // it moves with the pointer
                    var r = (FrameworkElement)_stack.Children[i];
                    double mid = r.TranslatePoint(new Point(0, r.ActualHeight / 2), _stack).Y;
                    if (y > mid) target = i;
                }
                int from = _stack.Children.IndexOf(row);
                if (from > target) target++; // moving up: lands below the row it passed
                if (target != from) _host.MoveTopLevel(path, Math.Max(1, target));
                Refresh();
            }
        }

        private void EndDrag()
        {
            if (_dragRow != null) { _dragRow.Opacity = 1; _dragRow.RenderTransform = null; }
            _dragRow = null;
            _dragPath = null;
        }

        // ───────────────────────── The folder tree ─────────────────────────

        private void BuildTree(SurfaceState state)
        {
            _syncing = true;
            try
            {
                _tree.Items.Clear();
                if (!state.HasNavigation || state.Breadcrumb.Count == 0) return;
                var path = state.Breadcrumb.Select(c => c.path).ToList();
                var root = Node(path[0]);
                _tree.Items.Add(root);
                // Open down to the current folder.
                var node = root;
                for (int depth = 1; depth < path.Count && node != null; depth++)
                {
                    Expand(node);
                    node = node.Items.OfType<TreeViewItem>().FirstOrDefault(n => n.Tag is string p && NavigationModel.Same(p, path[depth]));
                }
                if (node != null)
                {
                    Expand(node);
                    node.IsSelected = true;
                    node.FontWeight = FontWeights.SemiBold;
                    node.Dispatcher.BeginInvoke(new Action(node.BringIntoView), System.Windows.Threading.DispatcherPriority.ContextIdle); // after the opened levels are laid out
                }
            }
            finally { _syncing = false; }
        }

        private TreeViewItem Node(string path)
        {
            bool isVirtual = _host.IsVirtual(path);
            var item = new TreeViewItem { Header = (isVirtual ? "▦  " : "") + _host.Label(path), Tag = path, ToolTip = isVirtual ? "Virtual desktop" : path };
            if (isVirtual) { MakeVirtualEntry(item, path); return item; } // no children to list (its folders lead to the real ones)
            item.Items.Add(Placeholder); // shows the expander until the real children are listed
            item.Expanded += (s, e) => { if (ReferenceEquals(s, e.OriginalSource)) Fill((TreeViewItem)s); };
            return item;
        }

        private static readonly object Placeholder = new object();

        private void Expand(TreeViewItem item)
        {
            Fill(item);
            item.IsExpanded = true;
        }

        private void Fill(TreeViewItem item)
        {
            if (!(item.Items.Count == 1 && item.Items[0] == Placeholder)) return;
            item.Items.Clear();
            foreach (var sub in _host.Subfolders((string)item.Tag).Take(500)) item.Items.Add(Node(sub));
        }
    }
}
