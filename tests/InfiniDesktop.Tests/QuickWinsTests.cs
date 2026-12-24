using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using InfiniDesktop.Canvas;
using InfiniDesktop.Input;
using InfiniDesktop.Navigation;
using InfiniDesktop.Rendering;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 10, the quick wins: #21 right-drag box, #35 periphery click, #7 preview look, #9 countdown layout, settings.</summary>
    public class QuickWinsTests
    {
        private readonly CanvasScene _scene = new CanvasScene();
        private readonly KineticCamera _camera = new KineticCamera();
        private readonly CanvasInteraction _ix;
        private readonly CanvasItem _a, _b;
        private bool _inFocus = true;
        private readonly List<(int x, int y)> _peripheryClicks = new List<(int, int)>();
        private double _t = 1000;

        public QuickWinsTests()
        {
            _camera.SetViewport(1920, 1080);
            _ix = new CanvasInteraction(_scene, _camera)
            {
                ScreenToCanvas = (x, y) => (x + _camera.X, y + _camera.Y),
                DpiScale = () => 1f,
                CanTouchItemsAt = (x, y) => _inFocus,
            };
            _ix.PeripheryClicked += (x, y) => _peripheryClicks.Add((x, y));
            _a = Add(100, 100);
            _b = Add(100, 200);
        }

        private CanvasItem Add(double x, double y)
        {
            var item = new CanvasItem { Kind = CanvasItemKind.File };
            _scene.Add(item, x, y, CanvasScene.SmallIconSize, "x");
            return item;
        }

        [Fact]
        public void A_right_drag_on_blank_canvas_draws_a_selection_box()
        {
            Assert.True(_ix.Down(50, 50, InputModifiers.None, _t, MouseButton.Right));
            _ix.Move(400, 300, _t += 0.05);
            Assert.NotNull(_ix.RubberBand);
            _ix.Up(400, 300, _t += 0.05);
            Assert.Equal(new[] { _a, _b }.OrderBy(i => i.Y), _ix.Selection.OrderBy(i => i.Y));
            Assert.Equal(0, _camera.X); // it never pans
        }

        [Fact]
        public void A_right_press_on_an_icon_or_in_the_periphery_is_left_to_the_menu()
        {
            Assert.False(_ix.Down(105, 105, InputModifiers.None, _t, MouseButton.Right));
            Assert.False(_ix.IsActive);
            _inFocus = false;
            Assert.False(_ix.Down(900, 900, InputModifiers.None, _t += 1, MouseButton.Right));
            Assert.Equal(CanvasAction.RubberBandSelect, InputBindings.GetActionForInput(MouseButton.Right, InputModifiers.Shift, PointerTarget.Blank));
            Assert.Equal(CanvasAction.None, InputBindings.GetActionForInput(MouseButton.Right, InputModifiers.None, PointerTarget.Blank, zoneEditMode: true));
        }

        [Fact]
        public void A_click_in_the_fisheye_periphery_asks_for_the_lens_and_a_drag_there_still_pans()
        {
            _camera.MoveTo(5000, 5000);
            _inFocus = false;
            _ix.Down(30, 40, InputModifiers.None, _t);
            _ix.Up(30, 40, _t += 0.05);
            Assert.Equal(new[] { (30, 40) }, _peripheryClicks);

            _ix.Down(30, 40, InputModifiers.None, _t += 1);
            _ix.Move(130, 40, _t += 0.05);
            _ix.Up(130, 40, _t += 0.05);
            Assert.Single(_peripheryClicks);
            Assert.Equal(4900, _camera.X, 0);
        }

        [Fact]
        public void The_default_preview_look_is_the_old_one_and_the_transition_starts_from_any_look()
        {
            Assert.Equal(0.5, BackgroundPreview.RenderResolution, 9);
            Assert.Equal(0.25, BackgroundPreview.HalfResolution, 9);
            Assert.Equal(0.125, BackgroundPreview.BlurResolution, 9);
            Assert.Equal(3, BackgroundPreview.BlurHalvings);

            var forward = new DesktopTransition(TransitionKind.Forward, 0.6, 0.8);
            Assert.Equal(0.6, forward.IncomingScale, 9);
            Assert.Equal(0.8, forward.IncomingOpacity, 9);
            Assert.Equal(1.4, new DesktopTransition(TransitionKind.Back, 0.6, 0.8).IncomingScale, 9); // mirrored
        }

        [Fact]
        public void The_countdown_buttons_sit_below_the_ring_side_by_side()
        {
            var l = new DeleteCountdownLayout(100, 100, 32);
            Assert.True(l.DeleteNow.Top > l.Center.Y + l.Radius);
            Assert.True(l.Cancel.Left > l.DeleteNow.Right);
            Assert.Equal(l.DeleteNow.Top, l.Cancel.Top);
            Assert.True(l.Radius >= 16);

            var corner = new DeleteCountdownLayout(0, 1060, 16, 1920, 1080); // bottom-left icon
            Assert.True(corner.DeleteNow.Left >= 0);
            Assert.True(corner.DeleteNow.Bottom < corner.Center.Y - corner.Radius); // above the ring, on screen
        }

        [Fact]
        public void New_settings_have_defaults_when_absent_and_are_clamped()
        {
            var s = Read("{}");
            Assert.Equal(DesktopTransition.IncomingStartOpacity, s.PreviewOpacity, 9);
            Assert.Equal(BackgroundPreview.DefaultBlur, s.PreviewBlur, 9);
            Assert.Equal(DesktopTransition.IncomingStartScaleForward, s.PreviewScale, 9);
            Assert.False(s.IdleHome);
            Assert.Equal(5, s.IdleHomeMinutes);
            Assert.True(s.DeleteCountdown);
            Assert.Equal(0.5, s.FisheyeLabelMinScale, 9);

            s = Read("{\"PreviewOpacity\":0,\"PreviewBlur\":7,\"PreviewScale\":0.1,\"IdleHomeMinutes\":0.2}").Sanitized();
            Assert.Equal(0.05, s.PreviewOpacity, 9);
            Assert.Equal(1, s.PreviewBlur, 9);
            Assert.Equal(0.5, s.PreviewScale, 9);
            Assert.Equal(1, s.IdleHomeMinutes);
        }

        private static AppSettings Read(string json)
        {
            using (var ms = new System.IO.MemoryStream(Encoding.UTF8.GetBytes(json)))
                return (AppSettings)new DataContractJsonSerializer(typeof(AppSettings)).ReadObject(ms);
        }
    }
}
