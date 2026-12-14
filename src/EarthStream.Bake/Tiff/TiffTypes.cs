namespace EarthStream.Bake.Tiff;

/// <summary>TIFF Compression tag values the reader knows by name. Only None, Lzw, Deflate and AdobeDeflate decode.</summary>
public enum TiffCompression : ushort
{
    None = 1,
    Ccitt = 2,
    Lzw = 5,
    OldJpeg = 6,
    Jpeg = 7,
    AdobeDeflate = 8,
    PackBits = 32773,
    Deflate = 32946,
    Lerc = 34887,
    Lzma = 34925,
    Zstd = 50000,
    WebP = 50001,
    JpegXl = 50002,
}

/// <summary>TIFF SampleFormat tag (339).</summary>
public enum TiffSampleFormat : ushort
{
    UInt = 1,
    Int = 2,
    Float = 3,
}

/// <summary>TIFF PlanarConfiguration tag (284): Chunky = pixel-interleaved, Separate = one plane per band.</summary>
public enum TiffPlanar : ushort
{
    Chunky = 1,
    Separate = 2,
}

/// <summary>GeoTIFF GTRasterTypeGeoKey (1025).</summary>
public enum GeoRasterType
{
    /// <summary>Key absent. GDAL treats this as PixelIsArea.</summary>
    Unknown = 0,
    PixelIsArea = 1,
    PixelIsPoint = 2,
}

/// <summary>The element type of decoded samples: <see cref="TiffSampleFormat"/> and bits per sample together.</summary>
public enum SampleType
{
    UInt8, Int8, UInt16, Int16, UInt32, Int32, UInt64, Int64, Float16, Float32, Float64,
}

public static class SampleTypeInfo
{
    public static int Size(this SampleType t) => t switch
    {
        SampleType.UInt8 or SampleType.Int8 => 1,
        SampleType.UInt16 or SampleType.Int16 or SampleType.Float16 => 2,
        SampleType.UInt32 or SampleType.Int32 or SampleType.Float32 => 4,
        _ => 8,
    };

    public static bool IsFloat(this SampleType t) => t is SampleType.Float16 or SampleType.Float32 or SampleType.Float64;

    /// <summary>The CLR type that matches the element type (byte, sbyte, ushort, short, uint, int, ulong, long, Half, float, double).</summary>
    public static Type ClrType(this SampleType t) => t switch
    {
        SampleType.UInt8 => typeof(byte),
        SampleType.Int8 => typeof(sbyte),
        SampleType.UInt16 => typeof(ushort),
        SampleType.Int16 => typeof(short),
        SampleType.UInt32 => typeof(uint),
        SampleType.Int32 => typeof(int),
        SampleType.UInt64 => typeof(ulong),
        SampleType.Int64 => typeof(long),
        SampleType.Float16 => typeof(Half),
        SampleType.Float32 => typeof(float),
        _ => typeof(double),
    };

    internal static SampleType? From(TiffSampleFormat fmt, int bits) => (fmt, bits) switch
    {
        (TiffSampleFormat.UInt, 8) => SampleType.UInt8,
        (TiffSampleFormat.Int, 8) => SampleType.Int8,
        (TiffSampleFormat.UInt, 16) => SampleType.UInt16,
        (TiffSampleFormat.Int, 16) => SampleType.Int16,
        (TiffSampleFormat.UInt, 32) => SampleType.UInt32,
        (TiffSampleFormat.Int, 32) => SampleType.Int32,
        (TiffSampleFormat.UInt, 64) => SampleType.UInt64,
        (TiffSampleFormat.Int, 64) => SampleType.Int64,
        (TiffSampleFormat.Float, 16) => SampleType.Float16,
        (TiffSampleFormat.Float, 32) => SampleType.Float32,
        (TiffSampleFormat.Float, 64) => SampleType.Float64,
        _ => null,
    };
}

/// <summary>Tag numbers used by the reader.</summary>
internal static class TiffTag
{
    public const ushort NewSubfileType = 254;
    public const ushort ImageWidth = 256;
    public const ushort ImageLength = 257;
    public const ushort BitsPerSample = 258;
    public const ushort Compression = 259;
    public const ushort Photometric = 262;
    public const ushort StripOffsets = 273;
    public const ushort SamplesPerPixel = 277;
    public const ushort RowsPerStrip = 278;
    public const ushort StripByteCounts = 279;
    public const ushort PlanarConfiguration = 284;
    public const ushort Predictor = 317;
    public const ushort TileWidth = 322;
    public const ushort TileLength = 323;
    public const ushort TileOffsets = 324;
    public const ushort TileByteCounts = 325;
    public const ushort SampleFormat = 339;
    public const ushort ModelPixelScale = 33550;
    public const ushort ModelTiepoint = 33922;
    public const ushort ModelTransformation = 34264;
    public const ushort GeoKeyDirectory = 34735;
    public const ushort GeoDoubleParams = 34736;
    public const ushort GeoAsciiParams = 34737;
    public const ushort GdalMetadata = 42112;
    public const ushort GdalNoData = 42113;

    public static bool IsChunkArray(ushort tag) =>
        tag is StripOffsets or StripByteCounts or TileOffsets or TileByteCounts;
}
