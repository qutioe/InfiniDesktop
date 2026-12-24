using System;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;

namespace InfiniDesktop.Portals
{
    internal enum PortalPart { None, TitleBar, FullscreenButton, CloseButton, ResizeGrip, Content }

    /// <summary>
    /// A live window onto another folder's desktop (design doc §6.5, Phase 3 draft P1–P8): pinned to the screen, with its
    /// own scene, zones, file watcher and kinetic camera. Geometry is in screen DIPs relative to the canvas window.
    /// </summary>
    internal sealed class Portal : IDisposable
    {
        public const double TitleHeight = 24, ButtonSize = 18, GripSize = 14, MinWidth = 200, MinHeight = 140;
        public const double DefaultWidth = 480, DefaultHeight = 320;

        public string Target;
        public double X, Y, Width, Height;   // windowed frame, screen DIPs
        public bool Fullscreen;
        /// <summary>#34 (Phase 20): it pans with the canvas: anchored at <see cref="AX"/>, <see cref="AY"/> (its top-left, in canvas units).</summary>
        public bool Anchored;
        public double AX, AY;

        // Live state (not persisted except the camera position).
        public CanvasScene Scene;
        public ZoneSet Zones;
        public FolderCanvasSource Source;
        public readonly KineticCamera Camera = new KineticCamera();
        public Vortice.Direct2D1.ID2D1BitmapRenderTarget Content; // cached content, sized to the content area
        public bool ContentStale = true;
        /// <summary>The target desktop's background (Phase 8 B8b), and where the content was on screen when last drawn.</summary>
        public Backgrounds.ResolvedBackground Background;
        public (double x, double y) DrawnAt = (double.NaN, double.NaN);
        public string Title;

        /// <summary>The frame actually shown: the windowed rectangle, or the whole view when fullscreen.</summary>
        public CanvasRect Frame(double viewWidth, double viewHeight) =>
            Fullscreen ? new CanvasRect(0, 0, viewWidth, viewHeight) : new CanvasRect(X, Y, Width, Height);

        public static CanvasRect ContentRect(in CanvasRect frame) =>
            new CanvasRect(frame.X, frame.Y + TitleHeight, frame.Width, Math.Max(1, frame.Height - TitleHeight));

        public static CanvasRect CloseRect(in CanvasRect f) => new CanvasRect(f.Right - ButtonSize - 4, f.Y + (TitleHeight - ButtonSize) / 2, ButtonSize, ButtonSize);
        public static CanvasRect FullscreenRect(in CanvasRect f) => new CanvasRect(f.Right - 2 * ButtonSize - 8, f.Y + (TitleHeight - ButtonSize) / 2, ButtonSize, ButtonSize);
        public static CanvasRect GripRect(in CanvasRect f) => new CanvasRect(f.Right - GripSize, f.Bottom - GripSize, GripSize, GripSize);

        public PortalPart HitTest(double x, double y, double viewWidth, double viewHeight)
        {
            var f = Frame(viewWidth, viewHeight);
            if (!f.Contains(x, y)) return PortalPart.None;
            if (CloseRect(f).Contains(x, y)) return PortalPart.CloseButton;
            if (FullscreenRect(f).Contains(x, y)) return PortalPart.FullscreenButton;
            if (!Fullscreen && GripRect(f).Contains(x, y)) return PortalPart.ResizeGrip;
            if (y < f.Y + TitleHeight) return PortalPart.TitleBar;
            return PortalPart.Content;
        }

        private readonly FittedPlace _place = new FittedPlace();

        /// <summary>The size and place the user gave it (an anchored one's place on screen follows the canvas: just its size).</summary>
        private CanvasRect Wanted() => _place.Wanted(new CanvasRect(Anchored ? 0 : X, Anchored ? 0 : Y, Width, Height));

        /// <summary>The view changed: made to fit, but only for as long as the view is that small (<see cref="FittedPlace"/>).</summary>
        public void FitToView(double viewWidth, double viewHeight)
        {
            var wanted = Wanted();
            (Width, Height) = (wanted.Width, wanted.Height);
            if (!Anchored) (X, Y) = (wanted.X, wanted.Y);
            ClampToView(viewWidth, viewHeight);
            _place.Fitted(wanted, new CanvasRect(Anchored ? 0 : X, Anchored ? 0 : Y, Width, Height));
        }

        /// <summary>Keeps the windowed frame at least the minimum size and with its title bar on screen.</summary>
        public void ClampToView(double viewWidth, double viewHeight)
        {
            Width = Math.Max(MinWidth, Math.Min(Width, viewWidth));
            Height = Math.Max(MinHeight, Math.Min(Height, viewHeight));
            if (Anchored) return; // #34: it goes off screen with its part of the canvas
            X = Math.Max(0, Math.Min(X, viewWidth - Width));
            Y = Math.Max(0, Math.Min(Y, viewHeight - TitleHeight));
        }

        /// <summary>#34: an anchored portal's screen frame follows the canvas camera (call before drawing or hit-testing).</summary>
        public void FollowCanvas(double camX, double camY)
        {
            if (!Anchored) return;
            X = AX - camX;
            Y = AY - camY;
        }

        /// <summary>#34: anchors it where it is on screen now (or lets it go, keeping that spot on screen).</summary>
        public void SetAnchored(bool on, double camX, double camY)
        {
            Anchored = on;
            if (on) { AX = X + camX; AY = Y + camY; }
        }

        /// <summary>The portal camera's viewport follows the content area (windowed or fullscreen).</summary>
        public void SyncCameraViewport(double viewWidth, double viewHeight)
        {
            var c = ContentRect(Frame(viewWidth, viewHeight));
            if (Camera.ViewWidth != c.Width || Camera.ViewHeight != c.Height)
            {
                Camera.SetViewport(c.Width, c.Height);
                Camera.SnapToPageNow(); // pages are sized to the frame (Phase 11)
                ContentStale = true;
            }
        }

        public PortalRecord ToRecord() => ToRecord(Wanted());

        private PortalRecord ToRecord(CanvasRect at) => new PortalRecord
        {
            Target = Target, X = at.X, Y = at.Y, Width = at.Width, Height = at.Height, // #34: an anchored one is where its canvas spot is (panning mustn't rewrite a synced layout)
            CameraX = Math.Round(Camera.Destination.x), CameraY = Math.Round(Camera.Destination.y), Fullscreen = Fullscreen, // mid page-settle: its page
            Anchored = Anchored, AX = Anchored ? Math.Round(AX) : 0, AY = Anchored ? Math.Round(AY) : 0,
        };

        public void DisposeContent()
        {
            try { Content?.Dispose(); } catch { }
            Content = null;
            ContentStale = true;
        }

        public void Dispose()
        {
            DisposeContent();
            Source?.Dispose();
            Source = null;
        }
    }
}
