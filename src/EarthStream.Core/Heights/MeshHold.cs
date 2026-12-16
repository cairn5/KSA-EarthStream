namespace EarthStream.Core.Heights;

/// <summary>
/// Which of the game's planet meshes to draw. The game takes the finest whose distance is more than the camera's height over the
/// ground straight below it, so crossing a canyon rim or a ridge drops the whole landscape to a coarser mesh and back. Here a finer
/// mesh is taken at once, and left only well above its distance. Near the ground a finer mesh is the coarser one with more rings
/// round the camera. High up it is not, and is coarser at the horizon, so there the margin is only what real relief needs.
/// </summary>
public static class MeshHold
{
    /// <summary>A mesh is kept up to twice its distance, but no more than this many metres beyond it.</summary>
    public const double MarginM = 2000;

    /// <param name="held">The mesh drawn last, -1 for none.</param>
    /// <param name="wanted">The game's choice for this height. A higher index is a finer mesh.</param>
    /// <param name="distanceOf">A mesh's distance in metres.</param>
    public static int Choose(int held, int wanted, double height, Func<int, double> distanceOf)
    {
        if (!double.IsFinite(height)) return wanted;
        for (int mesh = held; mesh > wanted; mesh--)
        {
            double distance = distanceOf(mesh);
            if (height < distance + Math.Min(distance, MarginM)) return mesh;
        }
        return wanted;
    }
}
