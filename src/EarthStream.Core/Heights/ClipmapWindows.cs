namespace EarthStream.Core.Heights;

/// <summary>
/// Where each of the 11 windows sits (design 09 §4.1). A pure function of the layer set, the camera's ground point and
/// the previous plan, so the whole GPU state can be tested offline.
/// </summary>
public static class ClipmapWindows
{
    /// <summary>Window origins are multiples of this many texels.</summary>
    public const int Snap = 128;
    /// <summary>A camera-centred window is recomposed when the camera is more than this from its centre (per axis).</summary>
    public const int RecomposeTexels = 128;
    /// <summary>A jump: the camera is more than this from the centre of the coarsest camera-centred window (per axis).</summary>
    public const int JumpTexels = 384;
    /// <summary>A level is anchored when its coverage box is at most this wide and tall.</summary>
    public const int AnchorMaxTexels = 896;
    /// <summary>Coverage boxes are grown by this many texels on every side.</summary>
    public const int AnchorGrow = 16;
    public const int HalfTile = ClipmapLayout.TileSize / 2;

    /// <summary>
    /// The plan for this frame. <paramref name="cameraFace"/>, <paramref name="cameraU"/>, <paramref name="cameraV"/>
    /// are the main camera's ground point. <paramref name="previous"/> is the last plan returned (null on the first frame).
    /// </summary>
    public static ClipmapPlan Plan(HeightLayerSet layers, int cameraFace, double cameraU, double cameraV, ClipmapPlan? previous)
    {
        int windowFace = layers.HasCoverageOnFace(cameraFace) ? cameraFace : layers.FirstLayerCentreFace();
        bool onFace = cameraFace == windowFace;
        bool faceChanged = previous == null || previous.WindowFace != windowFace;
        var plan = new ClipmapPlan { WindowFace = windowFace, CameraOnWindowFace = onFace };

        int coarsestCentred = -1;
        for (int n = 0; n < ClipmapLayout.LevelCount; n++)
        {
            int level = ClipmapLayout.MinLevel + n;
            var prev = faceChanged ? default : previous!.Levels[n];
            if (layers.CoverageBox(windowFace, level) is { } box && box.Width <= AnchorMaxTexels && box.Height <= AnchorMaxTexels)
            {
                int ox = SnapOrigin((box.X0 + box.X1 + 1) / 2.0), oy = SnapOrigin((box.Y0 + box.Y1 + 1) / 2.0);
                bool same = !faceChanged && prev.Anchored && prev.OriginX == ox && prev.OriginY == oy;
                plan.Levels[n] = (ox, oy, true, !same);
                continue;
            }
            if (coarsestCentred < 0) coarsestCentred = level;
            if (!onFace)
            {
                // Invalid while the camera is off the window face; the old origin is kept only for reference.
                plan.Levels[n] = (prev.OriginX, prev.OriginY, false, false);
                continue;
            }
            double cx = HeightLevelMath.TexelCoord(cameraU, level), cy = HeightLevelMath.TexelCoord(cameraV, level);
            bool keep = !faceChanged && previous!.CameraOnWindowFace && !prev.Anchored
                && Math.Abs(cx - (prev.OriginX + HalfTile)) <= RecomposeTexels
                && Math.Abs(cy - (prev.OriginY + HalfTile)) <= RecomposeTexels;
            plan.Levels[n] = keep ? (prev.OriginX, prev.OriginY, false, false) : (SnapOrigin(cx), SnapOrigin(cy), false, true);
        }
        plan.CoarsestCameraCentredLevel = coarsestCentred;

        bool jump = faceChanged;
        if (!jump && onFace && coarsestCentred >= 0)
        {
            int n = coarsestCentred - ClipmapLayout.MinLevel;
            var prev = previous!.Levels[n];
            // Coming back onto the window face is a jump too: every camera-centred window is stale.
            if (!previous.CameraOnWindowFace || prev.Anchored) jump = true;
            else
            {
                double cx = HeightLevelMath.TexelCoord(cameraU, coarsestCentred), cy = HeightLevelMath.TexelCoord(cameraV, coarsestCentred);
                jump = Math.Abs(cx - (prev.OriginX + HalfTile)) > JumpTexels || Math.Abs(cy - (prev.OriginY + HalfTile)) > JumpTexels;
            }
        }
        plan.Jump = jump;
        if (jump && onFace)
        {
            for (int n = 0; n < ClipmapLayout.LevelCount; n++)
            {
                var l = plan.Levels[n];
                if (!l.Anchored) plan.Levels[n] = (l.OriginX, l.OriginY, false, true);
            }
        }
        return plan;
    }

    /// <summary>
    /// True when a page decides texels [x0, x1) x [y0, y1) of a level's grid: itself, or stretched over finer levels (its edge reaches a texel
    /// into its neighbours). A window over the face's edge also shows other faces: those pages count as touching it.
    /// </summary>
    public static bool Touches(PageKey page, int face, int level, int x0, int y0, int x1, int y1)
    {
        if (page.Level > level) return false;
        long edge = HeightLevelMath.FaceTexels(level);
        if (page.Face != face) return x0 < 0 || y0 < 0 || x1 > edge || y1 > edge;
        long width = (long)PageLayout.PayloadSize << (level - page.Level), reach = 1L << (level - page.Level);
        return x1 > page.X * width - reach && x0 < (page.X + 1) * width + reach && y1 > page.Y * width - reach && y0 < (page.Y + 1) * width + reach;
    }

    /// <summary>Origin whose window centre is the nearest multiple-of-128 position to <paramref name="centre"/>.</summary>
    public static int SnapOrigin(double centre) => checked((int)(Math.Round((centre - HalfTile) / Snap, MidpointRounding.AwayFromZero) * Snap));
}

/// <summary>The windows for one frame (design 09 §4.1, §4.2).</summary>
public sealed class ClipmapPlan
{
    public int WindowFace { get; set; }
    /// <summary>
    /// First frame, window-face change, the camera more than 384 texels from the coarsest camera-centred window, or the
    /// camera back on the window face: compose L9 (and L5 if not valid) from pinned pages on the main thread now.
    /// </summary>
    public bool Jump { get; set; }
    /// <summary>False when the camera's ground point is on another face: the camera-centred levels are invalid.</summary>
    public bool CameraOnWindowFace { get; set; }
    /// <summary>The coarsest level that is not anchored, or -1.</summary>
    public int CoarsestCameraCentredLevel { get; set; } = -1;
    /// <summary>11 entries, L5..L15. NeedsCompose: the origin is new (or the jump invalidated the window).</summary>
    public (int OriginX, int OriginY, bool Anchored, bool NeedsCompose)[] Levels { get; set; } =
        new (int, int, bool, bool)[ClipmapLayout.LevelCount];
}
