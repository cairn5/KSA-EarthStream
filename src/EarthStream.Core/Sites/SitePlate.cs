namespace EarthStream.Core.Sites;

/// <summary>
/// A launch site's ground plate (tools/buildings/sitegen/pack.py): <c>&lt;data root&gt;\sitegen\&lt;site&gt;\site.esmat</c>, two BC7 layers
/// with full mip chains, north up, and the place they cover. Only the header is kept here.
/// </summary>
public sealed record SitePlate(string Name, string Path, int Side, double Latitude, double Longitude, float West, float South, float East, float North)
{
    public const string FileName = "site.esmat";
    public const string PlantsFileName = "plants.esmk";
    public const int Version = 3, Layers = 2, HeaderBytes = 64, DigestBytes = 32, BlockBytes = 16;

    /// <summary>The marker the plate's metres are counted from, and the axes there.</summary>
    public Vec3d Up { get; } = CubeMap.LatLonToDirection(Latitude, Longitude);
    public Vec3d EastAxis { get; } = Vec3d.Cross(new Vec3d(0, 0, 1), CubeMap.LatLonToDirection(Latitude, Longitude)).Normalized();
    public Vec3d NorthAxis => Vec3d.Cross(Up, EastAxis);
    public float Size => East - West;
    public int Mips => System.Numerics.BitOperations.Log2((uint)Side) + 1;
    /// <summary>4 x 4 texel blocks along one side of a mip.</summary>
    public int Blocks(int mip) => Math.Max(1, (Side >> mip) / 4);
    /// <summary>Bytes of both layers with their mips.</summary>
    public long PayloadBytes
    {
        get
        {
            long blocks = 0;
            for (int mip = 0; mip < Mips; mip++) blocks += (long)Blocks(mip) * Blocks(mip);
            return Layers * BlockBytes * blocks;
        }
    }

    public static string Root(string dataRoot) => System.IO.Path.Combine(dataRoot, "sitegen");

    /// <summary>Reads and checks the header. Throws when the file is not such a plate.</summary>
    public static SitePlate Read(string path)
    {
        using FileStream file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        if (file.Length < HeaderBytes || !reader.ReadBytes(4).AsSpan().SequenceEqual("ESMT"u8) || reader.ReadInt32() != Version)
            throw new InvalidDataException("not a site plate of this version");
        int side = reader.ReadInt32(), layers = reader.ReadInt32();
        var plate = new SitePlate(System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path)) ?? "", path, side,
            reader.ReadDouble(), reader.ReadDouble(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        if (layers != Layers || side is < 4 or > 8192 || !System.Numerics.BitOperations.IsPow2(side))
            throw new InvalidDataException($"unexpected size {side} x {layers}");
        if (!(Math.Abs(plate.Latitude) <= 90 && Math.Abs(plate.Longitude) <= 180 && plate.Size is > 0 and <= 8192
              && Math.Abs(plate.Size - (plate.North - plate.South)) < 0.01f))
            throw new InvalidDataException("unexpected place or extent");
        if (file.Length != HeaderBytes + plate.PayloadBytes + DigestBytes)
            throw new InvalidDataException("incomplete");
        return plate;
    }

    /// <summary>Every plate under the data root. One that cannot be read is reported and left out.</summary>
    public static IReadOnlyList<SitePlate> Find(string dataRoot, Action<string>? warn = null) => Find([dataRoot], warn);

    /// <summary>
    /// Every plate under the roots (<see cref="ModPaths.SiteRoots"/>), a site in an earlier root before the same site in a
    /// later one. One that cannot be read is reported and left out.
    /// </summary>
    public static IReadOnlyList<SitePlate> Find(IEnumerable<string> roots, Action<string>? warn = null)
    {
        var plates = new List<SitePlate>();
        foreach (string path in ModPaths.SiteFiles(roots, FileName))
        {
            try
            {
                plates.Add(Read(path));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                warn?.Invoke($"{path}: {ex.Message}");
            }
        }
        return plates;
    }
}
