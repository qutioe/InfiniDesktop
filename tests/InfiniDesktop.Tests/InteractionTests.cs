using System.Collections.Generic;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Input;
using Xunit;

namespace InfiniDesktop.Tests
{
    public class InteractionTests
    {
        // Screen pixels == canvas units in these tests (camera at 0,0, scale 1), and the renderer is unused.
        private readonly CanvasScene _scene = new CanvasScene();
        private readonly KineticCamera _camera = new KineticCamera();
        private readonly CanvasInteraction _ix;
        private readonly CanvasItem _a, _b, _c;
        private readonly List<CanvasItem> _moved = new List<CanvasItem>();
        private readonly List<CanvasItem> _opened = new List<CanvasItem>();
        private double _t = 1000;

        public InteractionTests()
        {
            _camera.SetViewport(1920, 1080);
            _ix = new CanvasInteraction(_scene, _camera)
            {
                ScreenToCanvas = (x, y) => (x + _camera.X, y + _camera.Y),
                DpiScale = () => 1f,
            };
            _ix.ItemsMoved += items => _moved.AddRange(items);
            _ix.OpenRequested += item => _opened.Add(item);
            _a = AddItem(100, 100);
            _b = AddItem(100, 200);
            _c = AddItem(400, 400);
        }

        private CanvasItem AddItem(double x, double y)
        {
            var item = new CanvasItem { Kind = CanvasItemKind.File };
            _scene.Add(item, x, y, CanvasScene.SmallIconSize, "x");
            return item;
        }

        private void Click(int x, int y, InputModifiers mods = InputModifiers.None)
        {
            _ix.Down(x, y, mods, _t += 1.0); // 1 s apart: beyond any double-click time, unless a test wants one
            _ix.Up(x, y, _t += 0.01);
        }

        private void Drag(int x0, int y0, int x1, int y1, InputModifiers mods = InputModifiers.None)
        {
            _ix.Down(x0, y0, mods, _t += 1.0);
            for (int i = 1; i <= 10; i++) _ix.Move(x0 + (x1 - x0) * i / 10, y0 + (y1 - y0) * i / 10, _t += 0.016);
            _ix.Up(x1, y1, _t += 0.016);
        }

        private CanvasItem[] Selected => _ix.Selection.OrderBy(i => i.Y).ThenBy(i => i.X).ToArray();

        [Fact]
        public void Click_selects_one_item_and_click_on_blank_clears()
        {
            Click(108, 108);
            Assert.Equal(new[] { _a }, Selected);
            Click(108, 208);
            Assert.Equal(new[] { _b }, Selected);
            Click(1000, 900);
            Assert.Empty(Selected);
            Assert.False(_b.IsSelected);
        }

        [Fact]
        public void Ctrl_click_toggles()
        {
            Click(108, 108);
            Click(108, 208, InputModifiers.Ctrl);
            Assert.Equal(new[] { _a, _b }, Selected);
            Click(108, 108, InputModifiers.Ctrl);
            Assert.Equal(new[] { _b }, Selected);
        }

        [Fact]
        public void Dragging_an_item_moves_it_and_reports_the_move()
        {
            Drag(108, 108, 608, 358);
            Assert.Equal(600, _a.X, 6);
            Assert.Equal(350, _a.Y, 6);
            Assert.Equal(new[] { _a }, _moved);
            Assert.Equal(0, _camera.X); // item drag must not pan
        }

        [Fact]
        public void Dragging_a_selected_item_moves_the_whole_selection()
        {
            Click(108, 108);
            Click(108, 208, InputModifiers.Ctrl);
            Drag(108, 208, 158, 258);
            Assert.Equal(150, _a.X, 6); Assert.Equal(150, _a.Y, 6);
            Assert.Equal(150, _b.X, 6); Assert.Equal(250, _b.Y, 6);
            Assert.Equal(400, _c.X, 6);
            Assert.Equal(2, _moved.Count);
        }

        [Fact]
        public void Tiny_jitter_below_the_drag_threshold_is_still_a_click()
        {
            _ix.Down(108, 108, InputModifiers.None, _t += 1.0);
            _ix.Move(109, 109, _t += 0.01);
            _ix.Up(109, 109, _t += 0.01);
            Assert.Equal(100, _a.X, 6);
            Assert.Empty(_moved);
            Assert.Equal(new[] { _a }, Selected);
        }

        [Fact]
        public void Drag_on_blank_pans_and_clears_the_selection_like_explorer()
        {
            Click(108, 108);
            _camera.CenterOn(5000, 5000);
            double x0 = _camera.X;
            Drag(1500, 900, 1300, 900);
            Assert.Equal(x0 + 200, _camera.X, 0);
            Assert.Empty(Selected); // nothing off-screen stays selected for a later Delete/Enter
        }

        [Fact]
        public void Shift_drag_on_blank_rubber_band_selects()
        {
            Drag(50, 50, 300, 300, InputModifiers.Shift);
            Assert.Equal(new[] { _a, _b }, Selected);
            Assert.Equal(0, _camera.X); // rubber band must not pan
        }

        [Fact]
        public void Ctrl_shift_rubber_band_adds_to_the_selection()
        {
            Click(408, 408);
            Drag(50, 50, 300, 150, InputModifiers.Shift | InputModifiers.Ctrl);
            Assert.Equal(new[] { _a, _c }, Selected);
        }

        [Fact]
        public void Double_click_opens()
        {
            _ix.Down(108, 108, InputModifiers.None, _t += 1.0);
            _ix.Up(108, 108, _t += 0.05);
            _ix.Down(108, 108, InputModifiers.None, _t += 0.1);
            _ix.Up(108, 108, _t += 0.05);
            Assert.Equal(new[] { _a }, _opened);
        }

        [Fact]
        public void Two_slow_clicks_do_not_open()
        {
            Click(108, 108);
            Click(108, 108);
            Assert.Empty(_opened);
        }

        [Fact]
        public void Cancel_mid_item_drag_keeps_position_and_reports_it()
        {
            _ix.Down(108, 108, InputModifiers.None, _t += 1.0);
            for (int i = 1; i <= 5; i++) _ix.Move(108 + i * 20, 108, _t += 0.016);
            _ix.Cancel();
            Assert.False(_ix.IsActive);
            Assert.Equal(200, _a.X, 6);
            Assert.Equal(new[] { _a }, _moved);
        }

        [Fact]
        public void Dropping_onto_a_folder_hands_the_files_over_and_puts_icons_back()
        {
            _c.IsFolder = true; // the item at (400,400) is a folder
            IReadOnlyList<CanvasItem> dropped = null; CanvasItem target = null;
            _ix.DroppedOnFolder += (items, folder, copy) => { dropped = items; target = folder; };

            Drag(108, 108, 408, 408);

            Assert.Same(_c, target);
            Assert.Equal(new[] { _a }, dropped);
            Assert.Equal(100, _a.X, 6); // back at its origin until the file actually moves
            Assert.Equal(100, _a.Y, 6);
            Assert.Empty(_moved);       // not a reposition
            Assert.Null(_ix.DropTarget);
        }

        [Fact]
        public void Ctrl_held_at_release_means_copy()
        {
            _c.IsFolder = true;
            bool? copied = null;
            _ix.DroppedOnFolder += (items, folder, copy) => copied = copy;
            _ix.Down(108, 108, InputModifiers.None, _t += 1);
            for (int i = 1; i <= 10; i++) _ix.Move(108 + 30 * i, 108 + 30 * i, _t += 0.016);
            _ix.Up(408, 408, _t += 0.016, InputModifiers.Ctrl);
            Assert.True(copied);
        }

        [Fact]
        public void Dropping_onto_a_non_folder_is_just_a_move()
        {
            bool fired = false;
            _ix.DroppedOnFolder += (items, folder, copy) => fired = true;
            Drag(108, 108, 408, 408); // _c is a plain file here
            Assert.False(fired);
            Assert.Equal(400, _a.X, 6);
        }

        [Fact]
        public void Default_bindings_match_the_design_doc()
        {
            Assert.Equal(CanvasAction.Pan, InputBindings.GetActionForInput(MouseButton.Left, InputModifiers.None, PointerTarget.Blank));
            Assert.Equal(CanvasAction.Pan, InputBindings.GetActionForInput(MouseButton.Left, InputModifiers.Ctrl, PointerTarget.Blank));
            Assert.Equal(CanvasAction.RubberBandSelect, InputBindings.GetActionForInput(MouseButton.Left, InputModifiers.Shift, PointerTarget.Blank));
            Assert.Equal(CanvasAction.ItemPress, InputBindings.GetActionForInput(MouseButton.Left, InputModifiers.Ctrl, PointerTarget.Item));
        }
    }
}
