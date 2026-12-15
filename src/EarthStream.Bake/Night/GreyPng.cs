using System.Buffers.Binary;
using System.IO.Compression;

namespace EarthStream.Bake.Night;

/// <summary>Reads the first channel of an 8-bit PNG without palette or interlacing, which is what NASA's night tiles are.</summary>
public static class GreyPng
{
    public static byte[] Decode(ReadOnlySpan<byte> png, int width, int height)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (png.Length < 8 || !png[..8].SequenceEqual(signature)) throw new InvalidDataException("not a PNG");
        int at = 8, channels = 0;
        using var packed = new MemoryStream();
        while (at + 12 <= png.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png[at..]);
            if (length < 0 || length > png.Length - at - 12) throw new InvalidDataException("PNG cut short");
            var type = png.Slice(at + 4, 4);
            var data = png.Slice(at + 8, length);
            at += length + 12;
            if (type.SequenceEqual("IHDR"u8))
            {
                if (length < 13 || BinaryPrimitives.ReadInt32BigEndian(data) != width || BinaryPrimitives.ReadInt32BigEndian(data[4..]) != height)
                    throw new InvalidDataException($"PNG is not {width} x {height}");
                channels = data[9] switch { 0 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
                if (data[8] != 8 || channels == 0 || data[12] != 0) throw new InvalidDataException($"PNG kind not read: {data[8]} bit, colour type {data[9]}, interlace {data[12]}");
            }
            else if (type.SequenceEqual("IDAT"u8)) packed.Write(data);
            else if (type.SequenceEqual("IEND"u8)) break;
        }
        if (channels == 0) throw new InvalidDataException("PNG without a header");

        packed.Position = 0;
        using var zlib = new ZLibStream(packed, CompressionMode.Decompress);
        int stride = width * channels;
        byte[] row = new byte[stride], above = new byte[stride], grey = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            int filter = zlib.ReadByte();
            try
            {
                zlib.ReadExactly(row);
            }
            catch (EndOfStreamException e)
            {
                throw new InvalidDataException("PNG cut short", e);
            }
            for (int i = 0; i < stride; i++)
            {
                int a = i >= channels ? row[i - channels] : 0, b = above[i], c = i >= channels ? above[i - channels] : 0;
                row[i] += (byte)(filter switch
                {
                    0 => 0,
                    1 => a,
                    2 => b,
                    3 => (a + b) / 2,
                    4 => Paeth(a, b, c),
                    _ => throw new InvalidDataException($"PNG filter {filter}"),
                });
            }
            for (int x = 0; x < width; x++) grey[y * width + x] = row[x * channels];
            (row, above) = (above, row);
        }
        return grey;
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
