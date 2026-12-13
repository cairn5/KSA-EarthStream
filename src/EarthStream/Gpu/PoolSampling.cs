namespace EarthStream.Gpu;

/// <summary>
/// How the shader reads the page pool, as constants shared by <see cref="VtGpu"/>, mod/Shaders/EarthStream.glsl
/// (ES_POOL_*) and tools/ShaderCheck, which compares the two and replays the sampling maths. No game types here.
/// </summary>
/// <remarks>
/// The pool is read through the planet's linear REPEAT sampler: the bindless sampler table holds no linear
/// clamp-to-edge sampler and EarthStream does not register one. A filter footprint that reaches past the edge of a
/// 256² page image would therefore wrap round to the opposite edge, which belongs to a different part of the
/// planet. The shader prevents that itself: it picks the mip explicitly, never coarser than <see cref="MaxLod"/>,
/// spreads anisotropy over at most <see cref="MaxAnisoTaps"/> explicit-LOD taps along the footprint's long axis,
/// and clamps each tap so its bilinear footprint on both mips it blends stays inside the image.
/// </remarks>
public static class PoolSampling
{
    /// <summary>Mip levels in the pool (256, 128, 64, 32).</summary>
    public const int Mips = 4;

    /// <summary>
    /// Coarsest mip the shader reads. The 8-texel gutter halves per mip, so at mip 3 one gutter texel is left,
    /// which still covers the half-texel reach of a bilinear tap centred anywhere on the payload.
    /// </summary>
    public const int MaxLod = Mips - 1;

    /// <summary>Most explicit-LOD taps one anisotropic pool sample takes (also the ratio the wanted level assumes).</summary>
    public const int MaxAnisoTaps = 4;

    /// <summary>Gutter width in texels of mip <paramref name="mip"/>.</summary>
    public static int GutterAtMip(int mip) => EarthStream.Core.PageLayout.Gutter >> mip;
}
