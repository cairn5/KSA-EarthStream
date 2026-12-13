using EarthStream.Core.Packs;

namespace EarthStream.Core.Tests;

public static class BlendTests
{
    private static double Decode(int b)
    {
        double c = b / 255.0;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    /// <summary>LinearBlend.Over against a double-precision reference: colour within 1 LSB, alpha exact to rounding.</summary>
    [Test]
    public static void LinearOverMatchesFloatReference()
    {
        var rng = new Random(7);
        int worst = 0;
        Span<byte> top = stackalloc byte[4];
        for (int i = 0; i < 200_000; i++)
        {
            byte r = (byte)rng.Next(256), g = (byte)rng.Next(256), b = (byte)rng.Next(256), a = (byte)rng.Next(255);
            byte ur = (byte)rng.Next(256), ug = (byte)rng.Next(256), ub = (byte)rng.Next(256), ua = (byte)rng.Next(1, 256);
            top[0] = r; top[1] = g; top[2] = b; top[3] = a;
            LinearBlend.Over(top, ur, ug, ub, ua);
            double aT = a / 255.0, aU = ua / 255.0 * (1 - aT), sum = aT + aU;
            byte[] src = [r, g, b], und = [ur, ug, ub];
            for (int c = 0; c < 3; c++)
            {
                double lin = (Decode(src[c]) * aT + Decode(und[c]) * aU) / sum;
                int expected = (int)Math.Round(255 * LinearBlend.ExactEncode(lin));
                worst = Math.Max(worst, Math.Abs(expected - top[c]));
            }
            Assert.True(Math.Abs(top[3] - sum * 255) <= 0.5 + 1e-6, $"alpha {top[3]} vs {sum * 255:F3}");
        }
        Assert.AtMost(1, worst, "worst colour error (LSB)");
    }

    /// <summary>A 50/50 blend of black and white is mid-grey in linear light (sRGB 188), not byte-average 128.</summary>
    [Test]
    public static void HalfBlendIsLinear()
    {
        Span<byte> top = [0, 0, 0, 128];
        LinearBlend.Over(top, 255, 255, 255, 255);
        Assert.True(top[0] is >= 186 and <= 189, $"got {top[0]}");
        Assert.Equal((byte)255, top[3]);
    }

    /// <summary>Opaque top and transparent under leave the texel unchanged.</summary>
    [Test]
    public static void OverIdentities()
    {
        Span<byte> top = [10, 20, 30, 255];
        LinearBlend.Over(top, 200, 200, 200, 255);
        Assert.True(top[0] == 10 && top[1] == 20 && top[2] == 30 && top[3] == 255);
        Span<byte> t2 = [10, 20, 30, 77];
        LinearBlend.Over(t2, 200, 200, 200, 0);
        Assert.True(t2[0] == 10 && t2[1] == 20 && t2[2] == 30 && t2[3] == 77);
    }

    /// <summary>LayerStack composites under in linear light.</summary>
    [Test]
    public static void LayerStackCompositeIsLinear()
    {
        var top = new byte[PageLayout.PageBytes];
        var bottom = new byte[PageLayout.PageBytes];
        for (int i = 0; i < PageLayout.PageBytes; i += 4)
        {
            top[i + 3] = 128;
            bottom[i] = bottom[i + 1] = bottom[i + 2] = 255;
            bottom[i + 3] = 255;
        }
        LayerStack.CompositeUnder(top, bottom);
        Assert.True(top[0] is >= 186 and <= 189 && top[3] == 255, $"got {top[0]}, a {top[3]}");
    }
}
