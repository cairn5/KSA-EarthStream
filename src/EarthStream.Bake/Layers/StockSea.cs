using System.IO.MemoryMappedFiles;
using EarthStream.Core;

namespace EarthStream.Bake.Layers;

/// <summary>
/// Where stock KSA has land and how deep its sea is, as the on-demand water rule needs it (review step2-gap-water):
/// the land fraction is 1 where the stock ground is above the sea, 0 where KSA's ocean is drawn over the stock sea bed.
/// </summary>
public interface IStockLand
{
    /// <summary>Stock land fraction at (lat, lon) in degrees, in [0, 1].</summary>
    float LandFraction(double latDeg, double lonDeg);

    /// <summary>Stock ground height in metres at (lat, lon) (bilinear; below 0 is under KSA's ocean).</summary>
    float HeightAt(double latDeg, double lonDeg);
}

/// <summary>
/// The game's own height map, <c>Content/Core/Textures/Earth_Height.ktx2</c> (R16_UNORM cube, 4096 x 4096 x 6 faces,
/// not supercompressed; heights from <see cref="MinM"/> to <see cref="MaxM"/> as Astronomicals.xml says), read in place
/// through a memory map. Nothing from it is shipped; only the water rule's alpha depends on it.
/// <para>
/// <see cref="LandFraction"/> is the bilinear weight of the four texels round the point whose height is at or above
/// the sea (0 m), sampled as the GPU samples the cube (texel centres at (i + 0.5) / 4096). That is how much stock land
/// the stock colour map blends in there (Earth_Diffuse has the same 4096 texels per face: brown where the height map
/// is land, near-black navy where it is sea), and where the drawn stock mesh stands above KSA's ocean sphere. Stock's
/// own far-ocean mask (<c>GetShoreFilterFade</c>) thresholds the same map at 0 m, so 0.5 is roughly the coast KSA's
/// opaque ocean keeps from orbit.
/// </para>
/// </summary>
public sealed unsafe class StockSea : IStockLand, IDisposable
{
    public const string RelativePath = "Content/Core/Textures/Earth_Height.ktx2";
    public const int FaceSize = 4096;
    public const double MinM = -10930.0, MaxM = 8631.0;
    private const int VkFormatR16Unorm = 70;

    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private readonly long _offset;
    // Read through this, not the accessor: each accessor read takes and gives back the handle, and the bake threads fought
    // over it (most of the water rule's time, 15 Dec).
    private byte* _base;

    /// <summary>The file it was opened from.</summary>
    public string Path { get; }

    private StockSea(string path, MemoryMappedFile file, MemoryMappedViewAccessor view, long offset)
    {
        Path = path;
        _file = file;
        _view = view;
        _offset = offset;
        byte* p = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
        _base = p + view.PointerOffset;
    }

    /// <summary>Opens the map, or returns null with the reason when it is missing or not the expected format.</summary>
    public static StockSea? TryOpen(string path, out string? error)
    {
        error = null;
        if (!File.Exists(path))
        {
            error = $"{path} not found";
            return null;
        }
        MemoryMappedFile? file = null;
        MemoryMappedViewAccessor? view = null;
        try
        {
            long length = new FileInfo(path).Length;
            file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
            view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            Span<byte> id = stackalloc byte[12];
            for (int i = 0; i < 12; i++) id[i] = view.ReadByte(i);
            if (id[0] != 0xAB || id[1] != (byte)'K' || id[2] != (byte)'T' || id[3] != (byte)'X' || id[5] != (byte)'2')
                throw new InvalidDataException("not a KTX2 file");
            uint vk = view.ReadUInt32(12), w = view.ReadUInt32(20), h = view.ReadUInt32(24), faces = view.ReadUInt32(36), sc = view.ReadUInt32(44);
            if (vk != VkFormatR16Unorm || w != FaceSize || h != FaceSize || faces != 6 || sc != 0)
                throw new InvalidDataException($"expected an uncompressed R16_UNORM cube of {FaceSize} px, got vkFormat {vk}, {w} x {h}, {faces} faces, supercompression {sc}");
            long offset = view.ReadInt64(80);   // level index entry 0: byteOffset of the full-size level
            long levelBytes = view.ReadInt64(88);
            if (levelBytes < 6L * FaceSize * FaceSize * 2 || offset + levelBytes > length)
                throw new InvalidDataException($"level 0 at {offset} ({levelBytes} bytes) does not fit the file ({length} bytes)");
            return new StockSea(path, file, view, offset);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            view?.Dispose();
            file?.Dispose();
            error = $"{path}: {e.Message}";
            return null;
        }
    }

    /// <summary>The stock height in metres of texel (x, y) of a face (clamped to the face).</summary>
    public float HeightM(int face, int x, int y)
    {
        x = Math.Clamp(x, 0, FaceSize - 1);
        y = Math.Clamp(y, 0, FaceSize - 1);
        ObjectDisposedException.ThrowIf(_base == null, this);
        ushort v = *(ushort*)(_base + _offset + (((long)face * FaceSize + y) * FaceSize + x) * 2);
        return (float)(MinM + v / 65535.0 * (MaxM - MinM));
    }

    /// <summary>Bilinear stock height in metres at (lat, lon).</summary>
    public float HeightAt(double latDeg, double lonDeg)
    {
        var (face, x0, y0, fx, fy) = Texels(latDeg, lonDeg);
        float a = HeightM(face, x0, y0), b = HeightM(face, x0 + 1, y0), c = HeightM(face, x0, y0 + 1), d = HeightM(face, x0 + 1, y0 + 1);
        return (float)((a * (1 - fx) + b * fx) * (1 - fy) + (c * (1 - fx) + d * fx) * fy);
    }

    public float LandFraction(double latDeg, double lonDeg)
    {
        var (face, x0, y0, fx, fy) = Texels(latDeg, lonDeg);
        float L(int x, int y) => HeightM(face, x, y) >= 0f ? 1f : 0f;
        return (float)((L(x0, y0) * (1 - fx) + L(x0 + 1, y0) * fx) * (1 - fy) + (L(x0, y0 + 1) * (1 - fx) + L(x0 + 1, y0 + 1) * fx) * fy);
    }

    private static (int Face, int X0, int Y0, double Fx, double Fy) Texels(double latDeg, double lonDeg)
    {
        int face = CubeMap.DirectionToFaceUv(CubeMap.LatLonToDirection(latDeg, lonDeg), out double u, out double v);
        double x = u * FaceSize - 0.5, y = v * FaceSize - 0.5;
        int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
        return (face, x0, y0, x - x0, y - y0);
    }

    public void Dispose()
    {
        if (_base == null) return;
        _base = null;
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _file.Dispose();
    }
}
