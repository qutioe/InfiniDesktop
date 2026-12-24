using System;

namespace InfiniDesktop.Navigation
{
    internal enum TransitionKind
    {
        /// <summary>Entering a folder, or moving to a sibling: the old desktop rushes toward the camera, the new one rises from behind.</summary>
        Forward,
        /// <summary>Going up to the parent: the mirror image. The old desktop recedes, the new one settles in from in front.</summary>
        Back,
    }

    /// <summary>
    /// Timing and curves for switching desktops (design doc §5.3):
    ///   • outgoing: scales up slightly (~1.0 → 1.12, "toward the camera"), fades out quickly with a front-loaded curve, stays sharp;
    ///   • incoming: animates from the background-preview state (smaller, blurred, semi-transparent) to full scale, opacity
    ///     and sharpness on an ease-out, over the full (longer) duration.
    /// Going back up uses the mirror image (Phase 3 draft: §5.3 only describes the forward case).
    /// Pure math; the renderer asks for the values at the elapsed time.
    /// </summary>
    internal sealed class DesktopTransition
    {
        public const double OutgoingDuration = 0.18;  // seconds: quick
        public const double IncomingDuration = 0.42;  // seconds: the full transition
        public const double OutgoingScaleDelta = 0.12;
        public const double IncomingStartScaleForward = 0.86; // the default; going back starts at 2 − this (1.14)
        public const double IncomingStartOpacity = 0.35;

        public TransitionKind Kind { get; }
        public double Elapsed { get; private set; }
        public bool IsDone => Elapsed >= IncomingDuration;

        private readonly double _startScaleForward, _startOpacity;

        /// <param name="startScale">The forward incoming desktop's starting size (the background preview's, backlog #7);
        /// going back mirrors it (starts as much larger).</param>
        /// <param name="startOpacity">The incoming desktop's starting opacity (the preview's).</param>
        public DesktopTransition(TransitionKind kind, double startScale = IncomingStartScaleForward, double startOpacity = IncomingStartOpacity)
        {
            Kind = kind;
            _startScaleForward = startScale;
            _startOpacity = startOpacity;
        }

        /// <summary>
        /// Testing aid: INFINI_TRANSITION_SLOWMO=10 plays transitions 10× slower, so they can be screenshotted and judged.
        /// </summary>
        public static readonly double SlowMotion =
            double.TryParse(Environment.GetEnvironmentVariable("INFINI_TRANSITION_SLOWMO"), out var s) && s >= 1 ? s : 1;

        public void Advance(double dt) => Elapsed = Math.Min(IncomingDuration, Elapsed + Math.Max(0, dt) / SlowMotion);

        public double OutgoingScale
        {
            get
            {
                double p = EaseOutCubic(Clamp01(Elapsed / OutgoingDuration));
                return Kind == TransitionKind.Forward ? 1 + OutgoingScaleDelta * p : 1 - OutgoingScaleDelta * p;
            }
        }

        /// <summary>Front-loaded fade: most of the opacity is gone early.</summary>
        public double OutgoingOpacity => 1 - EaseOutCubic(Clamp01(Elapsed / OutgoingDuration));

        public double IncomingScale
        {
            get
            {
                double start = Kind == TransitionKind.Forward ? _startScaleForward : 2 - _startScaleForward; // 0.86 ↔ 1.14
                return start + (1 - start) * EaseOutCubic(Clamp01(Elapsed / IncomingDuration));
            }
        }

        public double IncomingOpacity => _startOpacity + (1 - _startOpacity) * EaseOutCubic(Clamp01(Elapsed / IncomingDuration));

        /// <summary>1 = fully blurred (background-preview look), 0 = sharp.</summary>
        public double IncomingBlur => 1 - EaseOutCubic(Clamp01(Elapsed / IncomingDuration));

        private static double EaseOutCubic(double t) => 1 - Math.Pow(1 - t, 3);
        private static double Clamp01(double v) => v < 0 ? 0 : v > 1 ? 1 : v;
    }
}
