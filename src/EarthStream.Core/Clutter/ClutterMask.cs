using System.Buffers.Binary;
using System.IO.Compression;

namespace EarthStream.Core.Clutter;

/// <summary>
/// One ESCM clutter density mask (docs/format.md §3b): an RG8 texel rectangle on one face's payload grid at one
/// level. R = vegetation density, G = imagery coverage. Texel (i, j) is centred at
/// u = (X0 + i + 0.5) / (240·2^Level), v likewise with Y0 and j; row 0 is the smallest v.
/// </summary>
public sealed class ClutterMask
{
    public const string Magic = "ESCM";
    public const int Version = 1;
    public const int HeaderBytes = 36;
    public const int Channels = 2;
    public const int MaxDimension = 16384;
    public const string Extension = ".esmk";

    public int Face { get; }
    public int Level { get; }
    public int X0 { get; }
    public int Y0 { get; }
    public int Width { get; }
    public int Height { get; }

    /// <summary>Row-major, two bytes per texel (R density, G coverage).</summary>
    public byte[] Data { get; }

    public ClutterMask(int face, int level, int x0, int y0, int width, int height, byte[] data)
    {
        if ((uint)face >= CubeMap.FaceCount || (uint)level > 27)
            throw new InvalidDataException($"face {face} / level {level} out of range");
        if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension)
            throw new InvalidDataException($"mask {width}x{height} is empty or larger than {MaxDimension}");
        long edge = (long)PageLayout.PayloadSize << level;
        if (x0 < 0 || y0 < 0 || x0 + (long)width > edge || y0 + (long)height > edge)
            throw new InvalidDataException("mask rectangle leaves the face");
        if (data.Length != width * height * Channels)
            throw new InvalidDataException($"mask data is {data.Length} bytes, expected {width * height * Channels}");
        Face = face;
        Level = level;
        X0 = x0;
        Y0 = y0;
        Width = width;
        Height = height;
        Data = data;
    }

    public static ClutterMask Read(string path)
    {
        using FileStream fs = File.OpenRead(path);
        return Read(fs, path);
    }

    public static ClutterMask Read(Stream stream, string name = "mask")
    {
        byte[] head = new byte[HeaderBytes];
        stream.ReadExactly(head);
        if (head[0] != 'E' || head[1] != 'S' || head[2] != 'C' || head[3] != 'M')
            throw new InvalidDataException($"{name}: not an ESCM file");
        uint U(int i) => BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4 + 4 * i));
        if (U(0) != Version || U(7) != Channels)
            throw new InvalidDataException($"{name}: ESCM version {U(0)} with {U(7)} channels; expected v{Version}, {Channels}");
        uint face = U(1), level = U(2), x0 = U(3), y0 = U(4), w = U(5), h = U(6);
        if (w == 0 || h == 0 || w > MaxDimension || h > MaxDimension)
            throw new InvalidDataException($"{name}: bad size {w}x{h}");
        if (face >= CubeMap.FaceCount || level > 27 || x0 > int.MaxValue || y0 > int.MaxValue)
            throw new InvalidDataException($"{name}: bad face/level/origin");
        byte[] data = new byte[checked((int)(w * h * Channels))];
        try
        {
            using var z = new ZLibStream(stream, CompressionMode.Decompress, leaveOpen: true);
            z.ReadExactly(data);
            if (z.ReadByte() != -1)
                throw new InvalidDataException($"{name}: payload is longer than {w}x{h}x{Channels}");
        }
        catch (EndOfStreamException)
        {
            throw new InvalidDataException($"{name}: payload is shorter than {w}x{h}x{Channels}");
        }
        return new ClutterMask((int)face, (int)level, (int)x0, (int)y0, (int)w, (int)h, data);
    }

    public static void Write(Stream stream, ClutterMask mask)
    {
        Span<byte> head = stackalloc byte[HeaderBytes];
        head[0] = (byte)'E'; head[1] = (byte)'S'; head[2] = (byte)'C'; head[3] = (byte)'M';
        uint[] fields = [Version, (uint)mask.Face, (uint)mask.Level, (uint)mask.X0, (uint)mask.Y0, (uint)mask.Width, (uint)mask.Height, Channels];
        for (int i = 0; i < fields.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(head[(4 + 4 * i)..], fields[i]);
        stream.Write(head);
        using var z = new ZLibStream(stream, CompressionLevel.Optimal, leaveOpen: true);
        z.Write(mask.Data);
    }

    /// <summary>R (density) and G (coverage) of texel (i, j) as 0..1.</summary>
    public (float R, float G) Texel(int i, int j)
    {
        int o = (j * Width + i) * Channels;
        return (Data[o] / 255f, Data[o + 1] / 255f);
    }
}
