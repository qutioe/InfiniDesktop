using System;
using InfiniDesktop.Canvas;
using Xunit;

namespace InfiniDesktop.Tests
{
    public class KineticCameraTests
    {
        private static KineticCamera NewCamera()
        {
            var cam = new KineticCamera();
            cam.SetViewport(1920, 1080);
            cam.CenterOn(CanvasShape.LegacySide / 2, CanvasShape.LegacySide / 2);
            return cam;
        }

        /// <summary>Drags at a constant pointer velocity (units/s) for a duration, sampling at 120 Hz, then releases.</summary>
        private static double Fling(KineticCamera cam, double vx, double vy, double seconds = 0.15, double releaseDelay = 0.008)
        {
            double t = 100;
            cam.BeginDrag(t);
            const double dt = 1.0 / 120;
            for (double e = 0; e < seconds; e += dt)
            {
                t += dt;
                cam.DragBy(vx * dt, vy * dt, t);
            }
            cam.EndDrag(t + releaseDelay);
            return t + releaseDelay;
        }

        private static int RunToRest(KineticCamera cam, double frameDt, int maxFrames = 100000)
        {
            int frames = 0;
            while (cam.IsCoasting && frames < maxFrames) { cam.Step(frameDt); frames++; }
            return frames;
        }

        [Fact]
        public void Drag_moves_camera_opposite_to_pointer()
        {
            var cam = NewCamera();
            double x0 = cam.X, y0 = cam.Y;
            cam.BeginDrag(0);
            cam.DragBy(100, -40, 0.01);
            Assert.Equal(x0 - 100, cam.X, 6);
            Assert.Equal(y0 + 40, cam.Y, 6);
        }

        [Fact]
        public void Camera_is_clamped_to_canvas_bounds()
        {
            var cam = NewCamera();
            cam.BeginDrag(0);
            cam.DragBy(1e6, 1e6, 0.01);   // pointer far right/down → camera far left/up
            Assert.Equal(0, cam.X);
            Assert.Equal(0, cam.Y);
            cam.DragBy(-1e7, -1e7, 0.02);
            Assert.Equal(CanvasShape.LegacySide - cam.ViewWidth, cam.X, 6);
            Assert.Equal(CanvasShape.LegacySide - cam.ViewHeight, cam.Y, 6);
        }

        [Fact]
        public void Fling_coasts_about_velocity_times_tau_and_then_stops()
        {
            var cam = NewCamera();
            const double v = 2000; // pointer moving right at 2000 units/s → camera moves left
            Fling(cam, v, 0);
            Assert.True(cam.IsCoasting);
            double xAtRelease = cam.X;

            RunToRest(cam, 1.0 / 60);

            Assert.False(cam.IsCoasting);
            double coast = xAtRelease - cam.X;
            double expected = v * KineticCamera.DecayTau;
            // Stop threshold truncates the tail by StopSpeed·τ at most.
            Assert.InRange(coast, expected - KineticCamera.StopSpeed * KineticCamera.DecayTau - 1, expected + 1);
        }

        [Fact]
        public void Releasing_after_holding_still_does_not_fling()
        {
            var cam = NewCamera();
            Fling(cam, 3000, 0, releaseDelay: 0.2);
            Assert.False(cam.IsCoasting);
        }

        [Fact]
        public void Coast_is_frame_rate_independent()
        {
            var a = NewCamera();
            var b = NewCamera();
            Fling(a, 1500, -900);
            Fling(b, 1500, -900);
            RunToRest(a, 1.0 / 30);
            RunToRest(b, 1.0 / 144);
            Assert.Equal(a.X, b.X, 0);
            Assert.Equal(a.Y, b.Y, 0);
        }

        [Fact]
        public void Grabbing_during_coast_stops_motion()
        {
            var cam = NewCamera();
            double t = Fling(cam, 2500, 0);
            cam.Step(1.0 / 60);
            Assert.True(cam.IsCoasting);
            cam.BeginDrag(t + 0.05);
            Assert.False(cam.IsCoasting);
            double x = cam.X;
            Assert.False(cam.Step(1.0 / 60));
            Assert.Equal(x, cam.X);
        }

        [Fact]
        public void Hitting_an_edge_kills_velocity_on_that_axis_only()
        {
            var cam = NewCamera();
            cam.BeginDrag(0);
            cam.DragBy(-(CanvasShape.LegacySide), 0, 0.001); // park the camera at the right edge
            cam.EndDrag(1);
            Fling(cam, -4000, -2000); // pointer moving left/up → camera wants to move right (blocked) and down
            Assert.True(cam.IsCoasting);
            double y0 = cam.Y;
            cam.Step(1.0 / 60);
            Assert.Equal(CanvasShape.LegacySide - cam.ViewWidth, cam.X, 6);
            Assert.True(cam.Y > y0);
        }

        [Fact]
        public void A_huge_stalled_frame_does_not_teleport()
        {
            var cam = NewCamera();
            Fling(cam, 2000, 0);
            double x0 = cam.X;
            cam.Step(5.0); // e.g. the machine was suspended mid-coast
            Assert.True(x0 - cam.X <= 2000 * KineticCamera.DecayTau * (1 - Math.Exp(-0.1 / KineticCamera.DecayTau)) + 1e-6);
        }
    }
}
