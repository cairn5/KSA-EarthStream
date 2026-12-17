using System.Buffers.Binary;

namespace EarthStream.Core.Heights;

/// <summary>
/// The height atlas of design 09 §1.4: one RGBA8 UNORM image of 4096 x 3072, twelve 1024² tiles; tiles 0..10 hold
/// the windows of L5..L15 (tile = L - 5), tile 11 row 0 the header. A zeroed image has no magic, so the shader
/// falls back to stock: the header is the switch.
/// </summary>
public static class ClipmapLayout
{
    public const int AtlasWidth = 4096, AtlasHeight = 3072, TileSize = 1024, MinLevel = 5, MaxLevel = 15, HeaderTile = 11;
    public const int TilesPerRow = AtlasWidth / TileSize;
    public const int LevelCount = MaxLevel - MinLevel + 1;
    public const int TileBytes = TileSize * TileSize * PageLayout.BytesPerTexel;
    public const int HeaderRowBytes = TileSize * PageLayout.BytesPerTexel;

    /// <summary>The entry's Seed; its bytes 45 53 48 31 ("ESH1", most significant first) are the header magic.</summary>
    public const int Seed = 0x45534831;
    public const byte Version = 1;

    /// <summary>Header texel indices (row 0 of tile 11).</summary>
    public const int TexelMagic = 0, TexelVersion = 1, TexelWindow = 2, TexelOcean = 3, TexelLevels = 8, TexelsPerLevel = 4;

    public const byte FlagArmed = 1, FlagDebugTint = 2, FlagCapePlate = 4, FlagCapeDeck = 8, LevelFlagValid = 1;

    /// <summary>Units of the header's byte fields.</summary>
    public const double SagKUnit = 0.0005, SagCapUnitM = 0.1, OceanD0UnitM = 0.01, OceanD1UnitM = 0.1;

    public static (int X, int Y) TileOrigin(int tile)
    {
        if ((uint)tile > HeaderTile) throw new ArgumentOutOfRangeException(nameof(tile), tile, "tile must be 0..11");
        return (tile % TilesPerRow * TileSize, tile / TilesPerRow * TileSize);
    }

    public static int TileForLevel(int level)
    {
        if (level < MinLevel || level > MaxLevel) throw new ArgumentOutOfRangeException(nameof(level), level, "level must be 5..15");
        return level - MinLevel;
    }

    /// <summary>Writes the 4096-byte header row. Byte fields are rounded and clamped to 0..255.</summary>
    public static void WriteHeader(Span<byte> headerRowRgba, ClipmapHeader header)
    {
        if (headerRowRgba.Length < HeaderRowBytes) throw new ArgumentException($"header row must be {HeaderRowBytes} bytes", nameof(headerRowRgba));
        if (header.Levels is not { Length: LevelCount }) throw new ArgumentException($"header needs {LevelCount} levels", nameof(header));
        var row = headerRowRgba[..HeaderRowBytes];
        row.Clear();

        Texel(row, TexelMagic, 0x45, 0x53, 0x48, 0x31);
        byte flags = (byte)((header.Armed ? FlagArmed : 0) | (header.DebugTint ? FlagDebugTint : 0) | (header.CapePlate ? FlagCapePlate : 0) | (header.CapeDeck ? FlagCapeDeck : 0));
        Texel(row, TexelVersion, Version, flags, Byte(header.MinLevel), Byte(header.MaxLevel));
        Texel(row, TexelWindow, Byte(header.WindowFace), HeightLevelMath.BiasByte(header.LevelBias),
            Byte(header.SagK / SagKUnit), Byte(header.SagCapM / SagCapUnitM));
        Texel(row, TexelOcean, Byte(header.OceanD0M / OceanD0UnitM), Byte(header.OceanD1M / OceanD1UnitM), Byte(header.OceanMaxLevel), 0);
        for (int n = 0; n < LevelCount; n++)
        {
            var (ox, oy, valid) = header.Levels[n];
            int t = TexelLevels + TexelsPerLevel * n;
            BinaryPrimitives.WriteInt32LittleEndian(row[(t * 4)..], ox);
            BinaryPrimitives.WriteInt32LittleEndian(row[((t + 1) * 4)..], oy);
            Texel(row, t + 2, valid ? LevelFlagValid : (byte)0, 0, 0, 0);
        }
    }

    private static void Texel(Span<byte> row, int t, byte r, byte g, byte b, byte a)
    {
        row[t * 4] = r; row[t * 4 + 1] = g; row[t * 4 + 2] = b; row[t * 4 + 3] = a;
    }

    private static byte Byte(double v) => double.IsNaN(v) ? (byte)0 : (byte)Math.Clamp(Math.Round(v), 0, 255);
}

/// <summary>Plain data: the fields of the atlas header (design 09 §1.4).</summary>
public sealed class ClipmapHeader
{
    public bool Armed { get; set; }
    public bool DebugTint { get; set; }
    public bool CapeDeck { get; set; }
    public bool CapePlate { get; set; }
    public int MinLevel { get; set; } = ClipmapLayout.MinLevel;
    public int MaxLevel { get; set; } = ClipmapLayout.MaxLevel;
    public int WindowFace { get; set; }
    public int OceanMaxLevel { get; set; }
    /// <summary>Levels; stored in signed eighths.</summary>
    public float LevelBias { get; set; }
    /// <summary>Far-water sag factor; stored in units of 0.0005.</summary>
    public float SagK { get; set; }
    /// <summary>Stored in decimetres.</summary>
    public float SagCapM { get; set; }
    /// <summary>Stored in centimetres.</summary>
    public float OceanD0M { get; set; }
    /// <summary>Stored in decimetres.</summary>
    public float OceanD1M { get; set; }
    /// <summary>11 entries, L5..L15: the window origin in face-grid texels and whether the tile holds it.</summary>
    public (int OriginX, int OriginY, bool Valid)[] Levels { get; set; } = new (int, int, bool)[ClipmapLayout.LevelCount];
}
