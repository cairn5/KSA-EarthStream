using System.Runtime.InteropServices;
using EarthStream.Core;

namespace EarthStream.Params;

/// <summary>
/// The 4 KiB parameter block as raw 32-bit words: slot k, component c is word 4k + c, exactly what gets uploaded.
/// </summary>
/// <remarks>
/// Every value is a genuine float. Small integers (flags, modes, parity, face, bindless handles &lt; 2^24) are stored
/// as exact float values rather than raw bits: small integer bit patterns are denormal floats and a handle of
/// 0xFFFFFFFF is a NaN, and neither should depend on how a driver treats them. Only the magic is a bit pattern,
/// and it is a normal float.
/// </remarks>
public sealed class ParamsBlock
{
    private readonly uint[] _words = new uint[ParamsLayout.SlotCount * 4];

    public ReadOnlySpan<byte> Bytes => MemoryMarshal.AsBytes(_words.AsSpan());

    public void Clear() => Array.Clear(_words);

    public void SetFloat(int slot, int component, float value) => _words[Index(slot, component)] = BitConverter.SingleToUInt32Bits(value);
    public void SetUInt(int slot, int component, uint value) => _words[Index(slot, component)] = value;
    public float GetFloat(int slot, int component) => BitConverter.UInt32BitsToSingle(_words[Index(slot, component)]);
    public uint GetUInt(int slot, int component) => _words[Index(slot, component)];

    public void SetFloat4(int slot, float x, float y, float z, float w)
    {
        SetFloat(slot, 0, x);
        SetFloat(slot, 1, y);
        SetFloat(slot, 2, z);
        SetFloat(slot, 3, w);
    }

    private static int Index(int slot, int component)
    {
        if ((uint)slot >= ParamsLayout.SlotCount || (uint)component >= 4)
            throw new ArgumentOutOfRangeException(nameof(slot), $"slot {slot}.{component} is outside the block");
        return slot * 4 + component;
    }
}

/// <summary>Per-viewport inputs to the block, all in double precision on the CPU (format.md section 5).</summary>
/// <param name="CameraCcf">Camera position relative to the body centre, CCF axes (m).</param>
/// <param name="BodyFromCameraWorld">Body centre relative to the camera, world/ECL axes (m): what the shader sees as inCelestialPosition.</param>
/// <param name="BodyRadius">Mean radius (m): sets the metres-per-uv scale of the checker.</param>
public readonly record struct ViewInputs(Vec3d CameraCcf, Vec3d BodyFromCameraWorld, double BodyRadius);

/// <summary>Mod settings that end up in the block.</summary>
public readonly record struct BlockSettings(bool BodyActive, DebugMode DebugMode, float DebugOpacity);

/// <summary>
/// Fills the block for one viewport. Pure: the Harmony postfix supplies camera and body state.
/// </summary>
public static class ParamsBuilder
{
    /// <summary>
    /// Writes header, anchor and debug slots. With <see cref="BlockSettings.BodyActive"/> false only the header is
    /// meaningful and the shader leaves the draw stock.
    /// </summary>
    public static void Fill(ParamsBlock block, in ViewInputs view, in BlockSettings settings) =>
        Fill(block, view, settings, vt: null);

    /// <summary>
    /// As above, plus the virtual-texture slots from <paramref name="vt"/>. The VT flag is set when the body is active
    /// and the state says it is ready. The shader picks each fragment's face from its direction, so any viewport can
    /// address the tables: on faces whose plane this viewport's anchor faces it uses the anchored uv (per-face anchor
    /// uv in slots 58..63), elsewhere the plain direction capped at <see cref="ParamsLayout.AbsoluteMaxLevel"/>.
    /// </summary>
    public static void Fill(ParamsBlock block, in ViewInputs view, in BlockSettings settings, VtBlockState? vt)
    {
        block.Clear();
        uint flags = settings.BodyActive ? ParamsLayout.FlagBodyActive : 0u;
        block.SetUInt(ParamsLayout.SlotHeader, 0, ParamsLayout.Magic);
        block.SetFloat(ParamsLayout.SlotHeader, 1, flags);
        block.SetFloat(ParamsLayout.SlotHeader, 2, (uint)settings.DebugMode);
        block.SetFloat(ParamsLayout.SlotHeader, 3, ParamsLayout.LayoutVersion);

        // Placeholders the VT integration fills; "none" keeps a half-wired shader from sampling handle 0.
        block.SetFloat4(ParamsLayout.SlotVtHandles, ParamsLayout.NoHandle, ParamsLayout.NoHandle, ParamsLayout.NoHandle, ParamsLayout.NoHandle);

        if (!settings.BodyActive)
            return;

        Vec3d body = view.BodyFromCameraWorld;
        block.SetFloat4(ParamsLayout.SlotBody, (float)body.X, (float)body.Y, (float)body.Z, (float)view.BodyRadius);

        // The anchor is the camera's own nadir direction at the camera's radius, so camToAnchor is exactly zero
        // and the shader's offset is just the camera-relative fragment position. A later VT step may move the
        // anchor (e.g. to a clip-stack centre); the shader already takes a general camToAnchor.
        Anchor anchor = Anchor.At(view.CameraCcf);
        WriteAnchor(block, anchor, camToAnchor: new Vec3d(0, 0, 0));
        WriteFaceAnchors(block, anchor);

        block.SetFloat4(ParamsLayout.SlotDebug, Math.Clamp(settings.DebugOpacity, 0f, 1f), 0, 0, 0);
        double metresPerUv = 2.0 * view.BodyRadius; // gnomonic face spans 2R at its centre
        for (int i = 0; i < ParamsLayout.CheckerCellMetres.Length; i++)
        {
            CheckerPhase phase = CheckerPhase.Of(anchor.U, anchor.V, metresPerUv / ParamsLayout.CheckerCellMetres[i]);
            block.SetFloat4(ParamsLayout.SlotChecker0 + i, phase.FracU, phase.FracV, phase.ParityBits, (float)phase.CellsPerUv);
        }

        if (vt is { Ready: true })
        {
            flags |= ParamsLayout.FlagVtEnabled;
            block.SetFloat(ParamsLayout.SlotHeader, 1, flags);
            WriteVt(block, vt);
            if (vt.Night.Enabled)
            {
                block.SetFloat(ParamsLayout.SlotHeader, 1, flags | ParamsLayout.FlagNightEnabled);
                WriteNight(block, vt.Night);
            }
        }
    }

    /// <summary>
    /// The anchor's uv on every face plane it faces (dot ≥ 0.2), in double then split hi/lo, plus the mask of those
    /// faces. The anchor's own face is always in the mask, and its entry equals <see cref="ParamsLayout.SlotAnchorUv"/>.
    /// </summary>
    public static void WriteFaceAnchors(ParamsBlock block, in Anchor anchor)
    {
        int mask = 0;
        for (int f = 0; f < ParamsLayout.FaceAnchorUvCount; f++)
        {
            bool facing = Vec3d.Dot(anchor.Direction, CubeMap.FaceAxis(f)) >= ParamsLayout.AnchoredFaceMinDot || f == anchor.Face;
            if (facing && CubeMap.DirectionToUvOnFace(anchor.Direction, f, out double u, out double v))
            {
                if (f == anchor.Face)
                {
                    u = anchor.U;
                    v = anchor.V;
                }
                (float uHi, float uLo) = Split(u);
                (float vHi, float vLo) = Split(v);
                block.SetFloat4(ParamsLayout.SlotFaceAnchorUv + f, uHi, vHi, uLo, vLo);
                mask |= 1 << f;
            }
            else
            {
                block.SetFloat4(ParamsLayout.SlotFaceAnchorUv + f, 0, 0, 0, 0);
            }
        }
        block.SetFloat4(ParamsLayout.SlotVtFaceMask, mask, ParamsLayout.AbsoluteMaxLevel, 0, 0);
    }

    private static void WriteVt(ParamsBlock block, VtBlockState vt)
    {
        block.SetFloat4(ParamsLayout.SlotVtHandles, vt.PoolHandle, vt.FacilityHandle, vt.TableHandle, vt.FacilityFade);
        if (vt.FacilityHandle >= 0 && vt.Site is { } site)
        {
            (float xHi, float xLo) = Split(site.Up.X);
            (float yHi, float yLo) = Split(site.Up.Y);
            (float zHi, float zLo) = Split(site.Up.Z);
            block.SetFloat4(ParamsLayout.SlotSiteUpHi, xHi, yHi, zHi, site.Size);
            block.SetFloat4(ParamsLayout.SlotSiteUpLo, xLo, yLo, zLo, site.West);
            block.SetFloat4(ParamsLayout.SlotSiteEast, (float)site.EastAxis.X, (float)site.EastAxis.Y, (float)site.EastAxis.Z, site.North);
            block.SetFloat4(ParamsLayout.SlotSiteNorth, (float)site.NorthAxis.X, (float)site.NorthAxis.Y, (float)site.NorthAxis.Z, 0);
        }
        block.SetFloat4(ParamsLayout.SlotVtParams, VtBlockState.MinLevel, vt.MaxLevel, vt.LevelBias, VtBlockState.TableSize);
        block.SetFloat4(ParamsLayout.SlotVtBlend, vt.DetailFadeStartLevel, vt.DetailFadeEndLevel, vt.ColourMatch, vt.ColourGain);
        block.SetFloat4(ParamsLayout.SlotVtFaces, vt.SlotFaces[0], vt.SlotFaces[1], vt.SlotFaces[2], vt.Opacity);
        block.SetFloat4(ParamsLayout.SlotVtBlend2, vt.BaseMaxLevel, vt.MagnifyFilter, vt.MaterialSuppression, vt.StockMatchMip);
        for (int t = 0; t < ParamsLayout.ClipOriginCount; t++)
        {
            ref readonly VtBlockState.Origin o = ref vt.Origins[t];
            // Page indices stay below 2^18 at L18, so they are exact floats.
            block.SetFloat4(ParamsLayout.SlotClipOrigins + t, o.X, o.Y, o.Valid ? 1f : 0f, o.Level);
        }
    }

    private static void WriteLamps(ParamsBlock block, int slot, in NightBlockState.Lamps w)
    {
        block.SetFloat4(slot, w.Fade > 0 ? w.Handle : ParamsLayout.NoHandle, w.Face, w.Size, w.Fade);
        block.SetFloat4(slot + 1, w.X0, w.Y0, w.Level, 0);
    }

    private static void WriteNight(ParamsBlock block, NightBlockState n)
    {
        block.SetFloat4(ParamsLayout.SlotNight, n.MapHandle, n.Gain, n.Longitude, n.Latitude);
        WriteLamps(block, ParamsLayout.SlotNightStreet, n.Streets);
        WriteLamps(block, ParamsLayout.SlotNightTown, n.Towns);
        WriteLamps(block, ParamsLayout.SlotNightRegion, n.Region);
        for (int i = 0; i < ParamsLayout.NightLevelCount; i++)
            block.SetFloat4(ParamsLayout.SlotNightLevels + i, n.Levels[i].X, n.Levels[i].Y, n.Levels[i].Corner, n.Levels[i].Alpha);
    }

    private static void WriteAnchor(ParamsBlock block, in Anchor a, Vec3d camToAnchor)
    {
        (float dxHi, float dxLo) = Split(a.Direction.X);
        (float dyHi, float dyLo) = Split(a.Direction.Y);
        (float dzHi, float dzLo) = Split(a.Direction.Z);
        (float uHi, float uLo) = Split(a.U);
        (float vHi, float vLo) = Split(a.V);
        block.SetFloat4(ParamsLayout.SlotAnchorDirHi, dxHi, dyHi, dzHi, a.Face);
        block.SetFloat4(ParamsLayout.SlotAnchorDirLo, dxLo, dyLo, dzLo, (float)(1.0 / a.Radius));
        block.SetFloat4(ParamsLayout.SlotAnchorUv, uHi, vHi, uLo, vLo);
        block.SetFloat4(ParamsLayout.SlotCamToAnchor, (float)camToAnchor.X, (float)camToAnchor.Y, (float)camToAnchor.Z, (float)a.Radius);
    }

    /// <summary>A double as an fp32 hi/lo pair: hi + lo carries about 48 bits.</summary>
    public static (float Hi, float Lo) Split(double x)
    {
        float hi = (float)x;
        return (hi, (float)(x - hi));
    }
}

/// <summary>The anchor point in double precision: direction, radius, and its face uv.</summary>
public readonly record struct Anchor(Vec3d Direction, double Radius, int Face, double U, double V)
{
    public static Anchor At(Vec3d pointCcf)
    {
        double radius = pointCcf.Length;
        Vec3d dir = radius > 0 ? pointCcf * (1.0 / radius) : new Vec3d(1, 0, 0);
        int face = CubeMap.DirectionToFaceUv(dir, out double u, out double v);
        return new Anchor(dir, Math.Max(radius, 1.0), face, u, v);
    }
}

/// <summary>
/// The anchor's position in checker cells, reduced to what the shader needs: the fraction inside its cell and
/// the parity of the cell index. The full index (up to ~1.3e7 for 1 m cells) never reaches fp32.
/// </summary>
public readonly record struct CheckerPhase(float FracU, float FracV, uint ParityBits, double CellsPerUv)
{
    public static CheckerPhase Of(double u, double v, double cellsPerUv)
    {
        double cu = u * cellsPerUv, cv = v * cellsPerUv;
        double iu = Math.Floor(cu), iv = Math.Floor(cv);
        uint parity = (uint)((long)iu & 1) | ((uint)((long)iv & 1) << 1);
        return new CheckerPhase((float)(cu - iu), (float)(cv - iv), parity, cellsPerUv);
    }
}

/// <summary>
/// The virtual texture's per-frame state as the parameter block needs it. The runtime fills it on the main thread
/// in the OnPreRender prefix; the UpdateUvOffsets postfix (same thread, later in the frame) copies it into each
/// viewport's block. Pure data, so tools/ShaderCheck can check the block layout offline.
/// </summary>
public sealed class VtBlockState
{
    public const int MinLevel = 5;
    public const int TableSize = 64;

    public struct Origin
    {
        public int X, Y, Level;
        public bool Valid;
    }

    /// <summary>The night lights' part, filled by NightRuntime.</summary>
    public NightBlockState Night { get; } = new();

    /// <summary>GPU resources exist, the first tables are uploaded and the camera is over the streamed body.</summary>
    public bool Ready { get; set; }
    public int FacilityHandle { get; set; } = -1;
    /// <summary>Where the plate of <see cref="FacilityHandle"/> lies.</summary>
    public Core.Sites.SitePlate? Site { get; set; }
    public float FacilityFade { get; set; } = -1;
    public int PoolHandle { get; set; } = -1;
    public int TableHandle { get; set; } = -1;

    /// <summary>The clip stack's primary face (the main camera's nadir face); -1 = none.</summary>
    public int Face { get; set; } = -1;

    /// <summary>Face held by each clip-stack face slot (-1 = none).</summary>
    public int[] SlotFaces { get; } = [-1, -1, -1];

    public int MaxLevel { get; set; } = 18;
    public float LevelBias { get; set; }
    public float DetailFadeStartLevel { get; set; } = 11f;
    public float DetailFadeEndLevel { get; set; } = 14f;
    public float ColourMatch { get; set; }
    public float ColourGain { get; set; } = 1f;
    public float Opacity { get; set; } = 1f;

    /// <summary>Highest level of the base class (layers starting at <see cref="MinLevel"/>); -1 = composite off.</summary>
    public int BaseMaxLevel { get; set; } = -1;
    /// <summary>0 = bilinear magnification, 1 = Catmull-Rom when the imagery is magnified past about 1.2x.</summary>
    public float MagnifyFilter { get; set; } = 1f;
    /// <summary>0..1: how far the stock biome normal, roughness, metal and AO are suppressed under imagery.</summary>
    public float MaterialSuppression { get; set; } = 1f;
    /// <summary>Mip of the stock colour map the shader colour match compares against (2 = about 12 km texels).</summary>
    public float StockMatchMip { get; set; } = 2f;

    public Origin[] Origins { get; } = new Origin[ParamsLayout.ClipOriginCount];
}

/// <summary>The night lights' state for the parameter block (slots 64..76).</summary>
public sealed class NightBlockState
{
    public readonly record struct Level(float X, float Y, int Corner, float Alpha);

    /// <summary>Set each frame there is dark ground in view and a map to light it with.</summary>
    public bool Enabled { get; set; }
    public int MapHandle { get; set; } = -1;
    public float Gain { get; set; } = 1f;
    public float Longitude { get; set; }
    public float Latitude { get; set; }
    public Level[] Levels { get; } = new Level[ParamsLayout.NightLevelCount];

    /// <summary>A window of lamps: its texture, its place on the grid of its level, and how far it has faded in.</summary>
    public readonly record struct Lamps(int Handle, int Face, int Level, int X0, int Y0, int Size, float Fade);
    public Lamps Streets { get; set; }
    public Lamps Towns { get; set; }
    public Lamps Region { get; set; }
}
