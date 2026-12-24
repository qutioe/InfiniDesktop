namespace InfiniDesktop.Canvas
{
    /// <summary>
    /// Something placed on the screen (a portal, a pinned window) that had to be moved or shrunk because the view got too
    /// small for it: remembers where the user put it, until they place it anew. The view may be small only for a moment
    /// (the canvas window resized, a game changing the resolution, Remote Desktop).
    /// </summary>
    internal sealed class FittedPlace
    {
        private CanvasRect? _wanted, _fitted;

        /// <summary>Where the user put it: <paramref name="now"/>, unless that's just where it was made to fit.</summary>
        public CanvasRect Wanted(CanvasRect now) => _wanted is CanvasRect w && _fitted is CanvasRect f && Same(f, now) ? w : now;

        /// <summary>It was made to fit: from <paramref name="wanted"/> to <paramref name="fitted"/>.</summary>
        public void Fitted(CanvasRect wanted, CanvasRect fitted)
        {
            if (Same(wanted, fitted)) (_wanted, _fitted) = (null, null);
            else (_wanted, _fitted) = (wanted, fitted);
        }

        private static bool Same(CanvasRect a, CanvasRect b) => a.X == b.X && a.Y == b.Y && a.Width == b.Width && a.Height == b.Height;
    }
}
