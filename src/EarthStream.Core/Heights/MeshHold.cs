namespace EarthStream.Core.Heights;

/// <summary>
/// Which of the game's planet meshes to draw. The game takes the finest whose distance is more than the camera's height over the
/// ground straight below it, so crossing a canyon rim or a ridge drops the whole landscape to a coarser mesh and back. Here a finer
/// mesh is taken at once, and left only well above its distance. A finer mesh is the coarser one with more rings near the camera.
/// </summary>
public static class MeshHold
{
    /// <summary>A mesh is kept up to this many times its distance.</summary>
    public const double Margin = 2;

    /// <param name="held">The mesh drawn last, -1 for none.</param>
    /// <param name="wanted">The game's choice for this height. A higher index is a finer mesh.</param>
    /// <param name="distanceOf">A mesh's distance in metres.</param>
    public static int Choose(int held, int wanted, double height, Func<int, double> distanceOf)
    {
        if (!double.IsFinite(height)) return wanted;
        for (int mesh = held; mesh > wanted; mesh--)
            if (height < Margin * distanceOf(mesh)) return mesh;
        return wanted;
    }
}
