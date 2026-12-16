namespace EarthStream.Bake.Tiff;

/// <summary>
/// WebP decoding for TIFF compression 50001, where GDAL stores each tile as a complete RIFF WebP file: simple lossy
/// ("VP8 "), simple lossless ("VP8L"), or extended (VP8X with an ALPH chunk before "VP8 "). Lossless streams are in
/// <see cref="WebPLossless"/>, lossy key frames in <see cref="Vp8"/>, which matches libwebp's output byte for byte
/// (fancy chroma upsampling, libwebp's YUV to RGB). LINZ's COGs are lossless at full resolution and lossy in their
/// overviews (gap aerials, 15 Dec). Animation is refused.
/// </summary>
internal static class WebP
{
    /// <summary>Decodes a RIFF WebP into <paramref name="dest"/> as <paramref name="samples"/> bytes per pixel (1 grey, 2 grey + alpha, 3 RGB, 4 RGBA), rows of <paramref name="destWidth"/> pixels. Returns the bytes written.</summary>
    public static int Decode(ReadOnlySpan<byte> src, Span<byte> dest, int destWidth, int destHeight, int samples)
    {
        if (samples is not (1 or 2 or 3 or 4)) throw new NotSupportedException($"WebP into {samples} samples per pixel");
        if (src.Length < 20 || !src[..4].SequenceEqual("RIFF"u8) || !src.Slice(8, 4).SequenceEqual("WEBP"u8))
            throw new InvalidDataException("not a RIFF WebP stream");
        ReadOnlySpan<byte> alph = default;
        bool hasAlph = false;
        int pos = 12;
        while (pos + 8 <= src.Length)
        {
            var fourcc = src.Slice(pos, 4);
            int size = (int)BitConverter.ToUInt32(src.Slice(pos + 4, 4));
            int body = pos + 8;
            if (size < 0 || body + size > src.Length) size = src.Length - body;
            var chunk = src.Slice(body, size);
            if (fourcc.SequenceEqual("VP8L"u8))
            {
                var argb = WebPLossless.Decode(chunk, out int w, out int h);
                return Write(argb, w, h, dest, destWidth, destHeight, samples);
            }
            if (fourcc.SequenceEqual("VP8 "u8))
            {
                var rgba = Vp8.Decode(chunk, out int w, out int h);
                if (hasAlph) DecodeAlpha(alph, w, h, rgba);
                return Write(rgba, w, h, dest, destWidth, destHeight, samples);
            }
            if (fourcc.SequenceEqual("ALPH"u8)) { alph = chunk; hasAlph = true; }
            else if (fourcc.SequenceEqual("ANIM"u8) || fourcc.SequenceEqual("ANMF"u8)) throw new NotSupportedException("animated WebP");
            pos = body + size + (size & 1);
        }
        throw new InvalidDataException("WebP stream has no image chunk");
    }

    /// <summary>
    /// An ALPH chunk (WebP container spec): header byte (compression 0 raw / 1 lossless, filter none / horizontal /
    /// vertical / gradient, pre-processing hint), then the alpha plane; unfiltered as libwebp's filters.c does. Alpha
    /// goes into the top byte of <paramref name="argb"/>.
    /// </summary>
    private static void DecodeAlpha(ReadOnlySpan<byte> a, int w, int h, uint[] argb)
    {
        if (a.Length < 1) throw new InvalidDataException("WebP: empty ALPH chunk");
        int method = a[0] & 3, filter = (a[0] >> 2) & 3, pre = (a[0] >> 4) & 3, reserved = a[0] >> 6;
        if (method > 1 || pre > 1 || reserved != 0) throw new InvalidDataException("WebP: bad ALPH header");
        var plane = new byte[w * h];
        if (method == 0)
        {
            if (a.Length - 1 < plane.Length) throw new InvalidDataException("WebP: short raw ALPH");
            a.Slice(1, plane.Length).CopyTo(plane);
        }
        else
        {
            var g = WebPLossless.DecodeHeaderless(a[1..], w, h);
            for (int i = 0; i < plane.Length; i++) plane[i] = (byte)(g[i] >> 8);
        }
        if (filter != 0)
        {
            for (int y = 0; y < h; y++)
            {
                int r = y * w;
                if (y == 0 || filter == 1)
                {
                    // Horizontal (and every filter's first row): left, with the pixel above (or 0) for the first column.
                    int pred = y == 0 ? 0 : plane[r - w];
                    for (int x = 0; x < w; x++) pred = plane[r + x] = (byte)(pred + plane[r + x]);
                }
                else if (filter == 2)
                {
                    for (int x = 0; x < w; x++) plane[r + x] = (byte)(plane[r - w + x] + plane[r + x]);
                }
                else
                {
                    int top = plane[r - w], topLeft = top, left = top;
                    for (int x = 0; x < w; x++)
                    {
                        top = plane[r - w + x];
                        int g = left + top - topLeft;
                        g = (g & ~0xff) == 0 ? g : g < 0 ? 0 : 255;
                        left = plane[r + x] = (byte)(plane[r + x] + g);
                        topLeft = top;
                    }
                }
            }
        }
        for (int i = 0; i < plane.Length; i++) argb[i] = (argb[i] & 0x00ffffffu) | ((uint)plane[i] << 24);
    }

    private static int Write(uint[] argb, int w, int h, Span<byte> dest, int destWidth, int destHeight, int samples)
    {
        int cw = Math.Min(w, destWidth), ch = Math.Min(h, destHeight);
        for (int y = 0; y < ch; y++)
        {
            int o = y * destWidth * samples;
            for (int x = 0; x < cw; x++)
            {
                uint p = argb[y * w + x];
                int d = o + x * samples;
                switch (samples)
                {
                    case 1: dest[d] = (byte)(p >> 8); break; // grey: GDAL writes R = G = B
                    case 2: dest[d] = (byte)(p >> 8); dest[d + 1] = (byte)(p >> 24); break;
                    default:
                        dest[d] = (byte)(p >> 16); dest[d + 1] = (byte)(p >> 8); dest[d + 2] = (byte)p;
                        if (samples == 4) dest[d + 3] = (byte)(p >> 24);
                        break;
                }
            }
        }
        return Math.Min(dest.Length, ch * destWidth * samples);
    }
}
