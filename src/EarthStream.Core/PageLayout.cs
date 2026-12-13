namespace EarthStream.Core;

/// <summary>Page image geometry from docs/format.md §2: 256² texels = 240² payload + 8-texel gutter.</summary>
public static class PageLayout
{
    public const int PageSize = 256;
    public const int Gutter = 8;
    public const int PayloadSize = PageSize - 2 * Gutter; // 240
    public const int BytesPerTexel = 4;                    // RGBA8
    public const int PageBytes = PageSize * PageSize * BytesPerTexel; // 262144

    /// <summary>Deepest level the page key can address (format.md §2: L ≤ 27).</summary>
    public const int MaxLevel = 27;

    /// <summary>
    /// Face coordinate (u or v) of the centre of image column (or row) <paramref name="imageIndex"/> of page
    /// coordinate <paramref name="pageIndex"/> at <paramref name="level"/>. Gutter columns give values outside
    /// the page, and outside [0, 1] at face edges.
    /// </summary>
    public static double TexelCentre(int level, int pageIndex, int imageIndex)
    {
        int payloadIndex = imageIndex - Gutter;
        return (pageIndex + (payloadIndex + 0.5) / PayloadSize) / Math.Pow(2.0, level);
    }

    /// <summary>
    /// Position inside a page's image, normalised to [0, 1] across all 256 texels, for a position inside the
    /// page's payload normalised to [0, 1]. This is the "physical uv" the shader samples the pool with.
    /// </summary>
    public static double PayloadToImage(double payloadFraction) => (Gutter + payloadFraction * PayloadSize) / PageSize;
}
