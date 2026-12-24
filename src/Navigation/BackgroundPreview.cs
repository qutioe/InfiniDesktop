using System;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using Vortice.Direct2D1;

namespace InfiniDesktop.Navigation
{
    /// <summary>
    /// The next desktop shown behind the current one (design doc §6, Phase 4 draft B1–B7): scaled down, blurred,
    /// semi-transparent, panning at a parallax factor below 1.
    ///
    /// Its look is exactly where a forward transition's incoming desktop starts (<see cref="DesktopTransition"/>), so
    /// moving to that desktop continues from what was already on screen. It is a live desktop (own scene, zones and folder
    /// watcher), and navigating to it adopts its scene instead of loading the folder again (§5.3 "pre-warming").
    ///
    /// Rendering cost (§6: "blur cached; only the parallax position changes per frame"): a region larger than the view
    /// is rendered once at reduced resolution and blurred. Each frame then just draws part of that bitmap. It is
    /// re-rendered only when its content changes or the parallax camera leaves the cached region.
    /// </summary>
    internal sealed class BackgroundPreview : IDisposable
    {
        // Backlog #7: the look is the user's (Settings tab). Static because a forward transition's incoming desktop starts from
        // the very same look, whether or not a preview is showing.
        /// <summary>Size of the preview relative to the screen (smaller = further back).</summary>
        public static double Scale { get; set; } = DesktopTransition.IncomingStartScaleForward;
        /// <summary>How visible the preview is (0..1).</summary>
        public static double Opacity { get; set; } = DesktopTransition.IncomingStartOpacity;
        /// <summary>Blur, 0 = sharp … 1 = very soft. Each fifth halves the resolution once more (the slider steps in fifths); the default (0.6) is 1/8.</summary>
        public static double Blur { get; set; } = DefaultBlur;
        public const double DefaultBlur = 0.6;
        /// <summary>Resolution of the final, softest layer relative to the screen.</summary>
        public static double BlurResolution => Math.Pow(2, -BlurHalvings); // whole halvings, exactly like the transition's blur
        /// <summary>Whole halvings matching <see cref="Blur"/>, for the transition's blur chain (which halves from full size).</summary>
        public static int BlurHalvings => (int)Math.Round(5 * Math.Max(0, Math.Min(1, Blur)));
        /// <summary>Extra cached area on each side, as a fraction of the view size.</summary>
        public const double Margin = 0.25;
        /// <summary>Resolution of the cached render relative to the screen, before blurring (the blur halves it up to twice
        /// more, down to <see cref="BlurResolution"/>; each step at most halves, so the downsampling stays smooth).</summary>
        public static double RenderResolution => Math.Min(1, 4 * BlurResolution);
        public static double HalfResolution => Math.Max(BlurResolution, RenderResolution / 2);

        public string Target;
        public CanvasScene Scene;
        public ZoneSet Zones;
        public FolderCanvasSource Source;

        /// <summary>The preview desktop's own camera (top-left, its canvas units) when the main camera is at the anchor.</summary>
        public double BaseX, BaseY;
        /// <summary>Main camera position when the preview was set up; parallax is measured from here.</summary>
        public double AnchorX, AnchorY;

        // Cache: the canvas region last rendered, and whether its content changed since.
        public CanvasRect? Region;
        public bool Stale = true;
        public ID2D1BitmapRenderTarget Render, BlurHalf, BlurQuarter;
        public float RenderDpi;   // device pixels per DIP the cache was rendered for
        public int Failures;      // consecutive render failures (the owner gives up after a few)

        public Action SceneChangedHandler; // detached when the scene is adopted

        /// <summary>
        /// Where the preview's camera is for a main camera position. Moving the main desktop by Δ moves the preview's
        /// on-screen image by <paramref name="factor"/>·Δ; the image is drawn at <see cref="Scale"/>, so its camera moves by
        /// factor·Δ/Scale. Clamped to the canvas like any camera.
        /// </summary>
        public (double x, double y) CameraFor(double mainX, double mainY, double factor, double viewWidth, double viewHeight)
        {
            double x = BaseX + (mainX - AnchorX) * factor / Scale;
            double y = BaseY + (mainY - AnchorY) * factor / Scale;
                        double w = Scene?.Width ?? CanvasShape.LegacySide, h = Scene?.Height ?? CanvasShape.LegacySide;
            return (Clamp(x, 0, Math.Max(0, w - viewWidth)), Clamp(y, 0, Math.Max(0, h - viewHeight)));
        }

        /// <summary>
        /// The part of the preview desktop on screen: its camera view, enlarged by 1/<see cref="Scale"/> about its center.
        /// Drawn at <see cref="Scale"/>, it fills the whole screen (not just a smaller rectangle in the middle, which cut the
        /// preview off before the screen's edges).
        /// </summary>
        public static CanvasRect VisibleRect(double camX, double camY, double viewWidth, double viewHeight)
        {
            double w = viewWidth / Scale, h = viewHeight / Scale;
            return new CanvasRect(camX + viewWidth / 2 - w / 2, camY + viewHeight / 2 - h / 2, w, h);
        }

        /// <summary>The region to cache around a camera view: its visible rect plus <see cref="Margin"/> (of the view size) on every side.</summary>
        public static CanvasRect RegionAround(double camX, double camY, double viewWidth, double viewHeight)
        {
            var v = VisibleRect(camX, camY, viewWidth, viewHeight);
            double mx = viewWidth * Margin, my = viewHeight * Margin;
            return new CanvasRect(v.X - mx, v.Y - my, v.Width + 2 * mx, v.Height + 2 * my);
        }

        /// <summary>True if the cached bitmap can't show this camera view (content changed, or the view left the region).</summary>
        public bool NeedsRender(double camX, double camY, double viewWidth, double viewHeight)
        {
            if (Stale || !(Region is CanvasRect r) || Render == null) return true;
            var expected = RegionAround(camX, camY, viewWidth, viewHeight);
            if (Math.Abs(r.Width - expected.Width) > 0.5 || Math.Abs(r.Height - expected.Height) > 0.5) return true; // view resized
            var v = VisibleRect(camX, camY, viewWidth, viewHeight);
            return v.X < r.X || v.Y < r.Y || v.Right > r.Right || v.Bottom > r.Bottom;
        }

        /// <summary>GPU surfaces die with the device or when the view size changes; the next frame rebuilds them.</summary>
        public void DisposeLayers()
        {
            Render?.Dispose(); BlurHalf?.Dispose(); BlurQuarter?.Dispose();
            Render = BlurHalf = BlurQuarter = null;
            Region = null;
        }

        /// <summary>Hands the scene, zones and folder watcher over to the main desktop; this object keeps nothing.</summary>
        public void DetachForAdoption()
        {
            if (SceneChangedHandler != null && Source != null) Source.SceneChanged -= SceneChangedHandler;
            SceneChangedHandler = null;
            Source = null;
            Scene = null;
            Zones = null;
            DisposeLayers();
        }

        public void Dispose()
        {
            DisposeLayers();
            if (SceneChangedHandler != null && Source != null) Source.SceneChanged -= SceneChangedHandler;
            Source?.Dispose();
            Source = null;
        }

        private static double Clamp(double v, double lo, double hi) => v < lo ? lo : v > hi ? hi : v;
    }
}
