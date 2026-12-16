using System.IO.Compression;
using EarthStream.Core;
using EarthStream.Core.Buildings;

namespace EarthStream.Bake.Maps;

/// <summary>
/// The buildings of one map tile on disk: "ESCT", the version of the code that worked them out (<see cref="Recipe"/>),
/// then gzip (which checks itself) of every building. Coordinates are whole 1e-7 degrees, about a centimetre, each as
/// the step from the one before.
/// </summary>
internal static class CityFile
{
    private const uint Magic = 0x54435345;
    private const double Scale = 1e7;

    /// <summary>Null when it is not there, damaged, or made by other code.</summary>
    public static IReadOnlyList<CityBuilding>? Read(string path, int version)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
            using var head = new BinaryReader(file);
            if (head.ReadUInt32() != Magic || head.ReadInt32() != version) return null;
            using var r = new BinaryReader(new BufferedStream(new GZipStream(file, CompressionMode.Decompress), 65536));
            var all = new CityBuilding[r.Read7BitEncodedInt()];
            long lat = 0, lon = 0;
            LatLon Point() => new((lat += Back(r.Read7BitEncodedInt64())) / Scale, (lon += Back(r.Read7BitEncodedInt64())) / Scale);
            for (int i = 0; i < all.Length; i++)
            {
                string id = r.ReadString();
                double height = r.ReadDouble(), area = r.ReadDouble();
                int looks = r.ReadByte();
                LatLon centre = Point();
                var rings = new IReadOnlyList<LatLon>[r.Read7BitEncodedInt()];
                for (int k = 0; k < rings.Length; k++)
                {
                    var ring = new LatLon[r.Read7BitEncodedInt()];
                    for (int p = 0; p < ring.Length; p++) ring[p] = Point();
                    rings[k] = ring;
                }
                all[i] = new CityBuilding(id, rings, height, (WallStyle)(looks >> 1), (looks & 1) != 0) { AreaM2 = area, Centre = centre };
            }
            return all;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or FormatException or OverflowException or OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>Best effort: a tile that cannot be kept is worked out again next time.</summary>
    public static void Write(string path, int version, IReadOnlyList<CityBuilding> all)
    {
        string part = $"{path}.{Guid.NewGuid():N}.part";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var head = new BinaryWriter(file))
            {
                head.Write(Magic);
                head.Write(version);
                head.Flush();
                using var w = new BinaryWriter(new BufferedStream(new GZipStream(file, CompressionLevel.Fastest), 65536));
                w.Write7BitEncodedInt(all.Count);
                long lat = 0, lon = 0;
                void Point(LatLon at)
                {
                    long a = (long)Math.Round(at.Lat * Scale), o = (long)Math.Round(at.Lon * Scale);
                    w.Write7BitEncodedInt64(Fold(a - lat));
                    w.Write7BitEncodedInt64(Fold(o - lon));
                    (lat, lon) = (a, o);
                }
                foreach (var b in all)
                {
                    w.Write(b.Id);
                    w.Write(b.HeightM);
                    w.Write(b.AreaM2);
                    w.Write((byte)((int)b.Wall << 1 | (b.Gable ? 1 : 0)));
                    Point(b.Centre);
                    w.Write7BitEncodedInt(b.Rings.Length);
                    foreach (var ring in b.Rings)
                    {
                        w.Write7BitEncodedInt(ring.Count);
                        foreach (LatLon at in ring) Point(at);
                    }
                }
            }
            File.Move(part, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(part); }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException) { }
        }
    }

    private static long Fold(long v) => v << 1 ^ v >> 63;
    private static long Back(long v) => (long)((ulong)v >> 1) ^ -(v & 1);
}
