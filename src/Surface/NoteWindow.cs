using System.Windows;
using System.Windows.Controls;
using InfiniDesktop.Canvas;

namespace InfiniDesktop.Surface
{
    /// <summary>#70 (Phase 35): writing or changing a note or label: its text, size, colour and whether it has a card.</summary>
    internal sealed class NoteWindow : Window
    {
        private readonly TextBox _text;
        private readonly ComboBox _size, _color;
        private readonly CheckBox _card;

        private NoteWindow(string title, NoteRecord note)
        {
            Title = title;
            WindowStyle = WindowStyle.ToolWindow;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Topmost = true; // from the canvas: above everything, or it could open behind other windows
            ShowInTaskbar = false;
            Background = SurfaceTheme.B(SurfaceTheme.Panel);
            Resources.MergedDictionaries.Add(SurfaceTheme.Resources);

            _text = new TextBox
            {
                Text = note.Text ?? "", Width = 360, Height = 120, Margin = new Thickness(12, 12, 12, 6),
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };
            _size = new ComboBox { Width = 120, Margin = new Thickness(0, 0, 10, 0) };
            foreach (var s in NoteLook.Sizes) _size.Items.Add(s.name);
            _size.SelectedIndex = note.Size;
            _color = new ComboBox { Width = 100, Margin = new Thickness(0, 0, 10, 0) };
            foreach (var c in NoteLook.Colors) _color.Items.Add(c.name);
            _color.SelectedIndex = note.Color;
            _card = new CheckBox { Content = "On a card", IsChecked = note.Card, VerticalAlignment = VerticalAlignment.Center,
                                   Foreground = SurfaceTheme.B(SurfaceTheme.Text), ToolTip = "On: the text on a coloured card. Off: the text alone, like a sign painted on the canvas." };

            var options = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 12, 8) };
            options.Children.Add(_size);
            options.Children.Add(_color);
            options.Children.Add(_card);

            var ok = SurfaceTheme.Button("OK", null, (s, e) => DialogResult = true);
            ok.IsDefault = false; // Enter makes a new line in the text; OK is a click (or Ctrl+Enter)
            var cancel = SurfaceTheme.Button("Cancel", null, (s, e) => DialogResult = false);
            cancel.IsCancel = true;
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(8, 0, 8, 8) };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);

            var root = new StackPanel();
            root.Children.Add(_text);
            root.Children.Add(options);
            root.Children.Add(buttons);
            Content = root;
            PreviewKeyDown += (s, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Enter && (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) != 0)
                { DialogResult = true; e.Handled = true; }
            };
            Loaded += (s, e) => { _text.Focus(); _text.SelectAll(); };
        }

        /// <summary>Shows the editor for <paramref name="note"/>; on OK copies the answers into it and returns true.</summary>
        public static bool Edit(string title, NoteRecord note)
        {
            var w = new NoteWindow(title, note);
            if (w.ShowDialog() != true || string.IsNullOrWhiteSpace(w._text.Text)) return false;
            note.Text = w._text.Text.TrimEnd();
            note.Size = w._size.SelectedIndex < 0 ? note.Size : w._size.SelectedIndex;
            note.Color = w._color.SelectedIndex < 0 ? note.Color : w._color.SelectedIndex;
            note.Card = w._card.IsChecked == true;
            return true;
        }
    }
}
