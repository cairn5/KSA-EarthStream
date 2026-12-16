using System.Runtime.InteropServices;

namespace EarthStream.Bake.Tiff;

/// <summary>
/// Decoded samples: <see cref="Width"/> x <see cref="Height"/> pixels, <see cref="Bands"/> samples per pixel,
/// pixel-interleaved (band fastest, then x, then y) whatever the file's planar layout, little-endian
/// (host order) whatever the file's byte order. Sample (x, y, band) is element <c>(y*Width + x)*Bands + band</c>.
/// </summary>
public sealed class RasterBuffer
{
    public RasterBuffer(int width, int height, int bands, SampleType type, byte[] data)
    {
        if (data.Length < (long)width * height * bands * type.Size()) throw new ArgumentException("buffer size does not match its shape");
        Width = width;
        Height = height;
        Bands = bands;
        Type = type;
        Data = data;
    }

    public int Width { get; }
    public int Height { get; }
    public int Bands { get; }
    public SampleType Type { get; }
    /// <summary>The raw bytes, Width * Height * Bands * Type.Size() of them; the array may be longer when it is borrowed (<see cref="Scratch"/>).</summary>
    public byte[] Data { get; }

    public int BytesPerSample => Type.Size();
    public int RowBytes => Width * Bands * Type.Size();

    /// <summary>The samples as <typeparamref name="T"/>; T's size must match <see cref="Type"/> (e.g. ushort for UInt16).</summary>
    public Span<T> As<T>() where T : unmanaged
    {
        if (Marshal.SizeOf<T>() != BytesPerSample) throw new InvalidOperationException($"{typeof(T).Name} does not match sample type {Type}");
        return MemoryMarshal.Cast<byte, T>(Data.AsSpan(0, Height * RowBytes));
    }

    /// <summary>One sample converted to double (for tests and diagnostics; slow).</summary>
    public double GetDouble(int x, int y, int band = 0)
    {
        int i = (y * Width + x) * Bands + band;
        var d = Data.AsSpan(i * BytesPerSample);
        return Type switch
        {
            SampleType.UInt8 => d[0],
            SampleType.Int8 => (sbyte)d[0],
            SampleType.UInt16 => MemoryMarshal.Read<ushort>(d),
            SampleType.Int16 => MemoryMarshal.Read<short>(d),
            SampleType.UInt32 => MemoryMarshal.Read<uint>(d),
            SampleType.Int32 => MemoryMarshal.Read<int>(d),
            SampleType.UInt64 => MemoryMarshal.Read<ulong>(d),
            SampleType.Int64 => MemoryMarshal.Read<long>(d),
            SampleType.Float16 => (double)MemoryMarshal.Read<Half>(d),
            SampleType.Float32 => MemoryMarshal.Read<float>(d),
            _ => MemoryMarshal.Read<double>(d),
        };
    }

    /// <summary>
    /// The bytes of one sample of value <paramref name="value"/> in <paramref name="type"/>, or null if it does not
    /// fit (e.g. -999999 as uint16) or is not an integer for an integer type.
    /// </summary>
    public static byte[]? EncodeSample(SampleType type, double value)
    {
        var b = new byte[type.Size()];
        bool isInt = !type.IsFloat();
        if (isInt && (double.IsNaN(value) || value != Math.Floor(value))) return null;
        bool InRange(double lo, double hi) => value >= lo && value <= hi;
        switch (type)
        {
            case SampleType.UInt8: if (!InRange(byte.MinValue, byte.MaxValue)) return null; b[0] = (byte)value; break;
            case SampleType.Int8: if (!InRange(sbyte.MinValue, sbyte.MaxValue)) return null; b[0] = (byte)(sbyte)value; break;
            case SampleType.UInt16: if (!InRange(ushort.MinValue, ushort.MaxValue)) return null; MemoryMarshal.Write(b, (ushort)value); break;
            case SampleType.Int16: if (!InRange(short.MinValue, short.MaxValue)) return null; MemoryMarshal.Write(b, (short)value); break;
            case SampleType.UInt32: if (!InRange(uint.MinValue, uint.MaxValue)) return null; MemoryMarshal.Write(b, (uint)value); break;
            case SampleType.Int32: if (!InRange(int.MinValue, int.MaxValue)) return null; MemoryMarshal.Write(b, (int)value); break;
            case SampleType.UInt64: if (!InRange(0, 1.8446744073709552E19)) return null; MemoryMarshal.Write(b, (ulong)value); break;
            case SampleType.Int64: if (!InRange(-9.2233720368547758E18, 9.2233720368547758E18)) return null; MemoryMarshal.Write(b, (long)value); break;
            case SampleType.Float16: MemoryMarshal.Write(b, (Half)value); break;
            case SampleType.Float32: MemoryMarshal.Write(b, (float)value); break;
            default: MemoryMarshal.Write(b, value); break;
        }
        return b;
    }

    /// <summary>Fills a byte span with a repeated sample pattern (a no-op for null or all-zero patterns on a cleared span).</summary>
    internal static void Fill(Span<byte> dest, byte[]? sample)
    {
        if (sample == null || sample.All(v => v == 0)) { dest.Clear(); return; }
        for (int i = 0; i + sample.Length <= dest.Length; i += sample.Length) sample.CopyTo(dest[i..]);
    }
}
