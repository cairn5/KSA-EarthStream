using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;

namespace EarthStream.Core.Clutter;

/// <summary>
/// Which plants grow where (docs/research/12-biome-plants.md): the biome map (<c>mod/Biomes/biome_map.png</c>, one biome per
/// 0.05 degree cell) and each biome's shares of plants (<c>biomes.json</c>), laid out for the placement shader
/// (<see cref="ClutterDirectory"/>, rows 1 and up).
/// </summary>
public sealed class PlantBiomes
{
    /// <summary>Edge of the grid of biomes over the vegetation window (about 1 km a cell), and the biomes the table has room for.</summary>
    public const int Grid = 16, MaxBiomes = 32;

    /// <summary>The plants one list of a biome can hold, and the lists: scrub, trees of 3 to 8 m, trees over 8 m.</summary>
    public const int MaxEntries = 4, Lists = 3;

    private readonly int[][] _rows;       // per map row its runs: first column << 8 | biome
    private readonly int _cellsPerDegree, _width;

    /// <summary>Plants of the forest's kind of clutter and of the scrub's, in the order of their object numbers.</summary>
    public IReadOnlyList<string> Forest { get; }
    public IReadOnlyList<string> Scrub { get; }

    /// <summary>The table, <see cref="MaxBiomes"/> x 4 texels: one per list with up to four (2 x object + running share, -1 = end), then (open-ground share, mangrove biome, 0, 0).</summary>
    public float[] Table { get; }

    private PlantBiomes(int[][] rows, int width, int cellsPerDegree, List<string> forest, List<string> scrub, float[] table) =>
        (_rows, _width, _cellsPerDegree, Forest, Scrub, Table) = (rows, width, cellsPerDegree, forest, scrub, table);

    public static PlantBiomes Load(string folder)
    {
        string json = File.ReadAllText(Path.Combine(folder, "biomes.json"));
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement, map = root.GetProperty("map");
        int cells = map.GetProperty("cellsPerDegree").GetInt32();
        if (map.GetProperty("west").GetDouble() != -180 || map.GetProperty("north").GetDouble() != 90) throw new InvalidDataException("the biome map must start at 180 W, 90 N");

        // Object numbers follow the plant list's order, and hold only plants the table uses.
        List<string> plants = [.. root.GetProperty("plants").EnumerateObject().Select(p => p.Name)];
        var biomes = root.GetProperty("biomes").EnumerateObject().ToDictionary(b => int.Parse(b.Name), b => b.Value);
        List<string> Used(params string[] lists) => [.. plants.Where(p => biomes.Values.Any(b => lists.Any(l => b.GetProperty(l).EnumerateObject().Any(e => e.Name == p && e.Value.GetDouble() > 0))))];
        List<string> forest = Used("small", "tall"), scrub = Used("low");
        int mangrove = root.GetProperty("mangrove").GetProperty("biome").GetInt32();

        var table = new float[MaxBiomes * 16];
        Array.Fill(table, -1f);
        foreach (var (id, biome) in biomes)
        {
            if ((uint)id >= MaxBiomes) throw new InvalidDataException($"biome {id}: there is room for 0..{MaxBiomes - 1}");
            string[] lists = ["low", "small", "tall"];
            for (int l = 0; l < Lists; l++)
            {
                var shares = biome.GetProperty(lists[l]).EnumerateObject().Select(e => (e.Name, Share: e.Value.GetDouble())).Where(e => e.Share > 0).ToArray();
                if (shares.Length > MaxEntries) throw new InvalidDataException($"biome {id} {lists[l]}: {shares.Length} plants, there is room for {MaxEntries}");
                double total = shares.Sum(s => s.Share), sum = 0;
                for (int i = 0; i < shares.Length; i++)
                {
                    int number = (l == 0 ? scrub : forest).IndexOf(shares[i].Name);
                    if (number < 0) throw new InvalidDataException($"biome {id} {lists[l]}: unknown plant {shares[i].Name}");
                    sum += shares[i].Share / total;
                    table[id * 16 + l * 4 + i] = 2 * number + (i == shares.Length - 1 ? 1f : (float)sum);
                }
            }
            table[id * 16 + 12] = (float)biome.GetProperty("ground").GetDouble();
            table[id * 16 + 13] = mangrove;
            table[id * 16 + 14] = table[id * 16 + 15] = 0;
        }
        using FileStream png = File.OpenRead(Path.Combine(folder, map.GetProperty("file").GetString()!));
        var (rows, width) = ReadRuns(png);
        if (width != 360 * cells || rows.Length != 180 * cells) throw new InvalidDataException($"the biome map is {width} x {rows.Length}, expected {360 * cells} x {180 * cells}");
        if (rows.SelectMany(r => r).Any(run => !biomes.ContainsKey(run & 0xFF))) throw new InvalidDataException("the biome map has a biome the table lacks");
        return new PlantBiomes(rows, width, cells, forest, scrub, table);
    }

    public int At(double latDeg, double lonDeg)
    {
        int y = Math.Clamp((int)Math.Floor((90 - latDeg) * _cellsPerDegree), 0, _rows.Length - 1);
        int x = (((int)Math.Floor((lonDeg + 180) * _cellsPerDegree) % _width) + _width) % _width;
        int[] row = _rows[y];
        int i = Array.BinarySearch(row, x << 8 | 0xFF);
        return row[i >= 0 ? i : ~i - 1] & 0xFF;
    }

    /// <summary>The biome at the middle of each of <see cref="Grid"/> x <see cref="Grid"/> cells over a region.</summary>
    public int[] GridOver(ClutterRegion region)
    {
        var grid = new int[Grid * Grid];
        double n = PageLayout.PayloadSize * Math.Pow(2, region.Level);
        for (int j = 0; j < Grid; j++)
            for (int i = 0; i < Grid; i++)
            {
                var (lat, lon) = CubeMap.DirectionToLatLon(CubeMap.FaceUvToCubePoint(region.Face,
                    (region.X0 + (i + 0.5) / Grid * region.Width) / n, (region.Y0 + (j + 0.5) / Grid * region.Height) / n));
                grid[j * Grid + i] = At(lat, lon);
            }
        return grid;
    }

    /// <summary>A palette or grey PNG without interlacing, up to 8 bits, as runs per row: 26 MB of cells would be kept for a 15 km window otherwise.</summary>
    internal static (int[][] Rows, int Width) ReadRuns(Stream png)
    {
        Span<byte> head = stackalloc byte[8];
        png.ReadExactly(head);
        if (!head.SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) throw new InvalidDataException("not a PNG");
        int width = 0, height = 0, bits = 0;
        using var data = new MemoryStream();
        while (true)
        {
            png.ReadExactly(head);
            int length = BinaryPrimitives.ReadInt32BigEndian(head);
            uint type = BinaryPrimitives.ReadUInt32BigEndian(head[4..]);
            if (length < 0 || length > 1 << 26) throw new InvalidDataException("damaged PNG");
            var chunk = new byte[length + 4]; // with its checksum
            png.ReadExactly(chunk);
            if (type == 0x49484452) // IHDR
            {
                width = BinaryPrimitives.ReadInt32BigEndian(chunk);
                height = BinaryPrimitives.ReadInt32BigEndian(chunk.AsSpan(4));
                bits = chunk[8];
                if (width is <= 0 or > 65535 || height is <= 0 or > 65535 || bits > 8 || chunk[9] is not (0 or 3) || chunk[12] != 0)
                    throw new InvalidDataException("the PNG must be grey or palette, up to 8 bits, not interlaced");
            }
            else if (type == 0x49444154) data.Write(chunk, 0, length); // IDAT
            else if (type == 0x49454E44) break; // IEND
        }
        data.Position = 0;
        using var z = new ZLibStream(data, CompressionMode.Decompress);
        int stride = (width * bits + 7) / 8;
        byte[] line = new byte[stride], above = new byte[stride];
        var rows = new int[height][];
        var runs = new List<int>();
        for (int y = 0; y < height; y++)
        {
            int filter = z.ReadByte();
            z.ReadExactly(line);
            for (int i = 0; i < stride; i++)
            {
                int a = i > 0 ? line[i - 1] : 0, b = above[i], c = i > 0 ? above[i - 1] : 0; // one byte a pixel or less
                int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                line[i] += (byte)(filter switch
                {
                    0 => 0,
                    1 => a,
                    2 => b,
                    3 => (a + b) / 2,
                    4 => pa <= pb && pa <= pc ? a : pb <= pc ? b : c,
                    _ => throw new InvalidDataException("damaged PNG"),
                });
            }
            runs.Clear();
            int last = -1;
            for (int x = 0; x < width; x++)
            {
                int v = line[x * bits / 8] >> (8 - bits - x * bits % 8) & (1 << bits) - 1;
                if (v != last) runs.Add(x << 8 | (last = v));
            }
            rows[y] = [.. runs];
            (line, above) = (above, line);
        }
        return (rows, width);
    }
}
