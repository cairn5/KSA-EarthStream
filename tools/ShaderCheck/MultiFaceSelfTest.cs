using EarthStream.Core;
using EarthStream.Core.Residency;
using EarthStream.Params;
using EarthStream.Streaming;

namespace EarthStream.ShaderCheck;

/// <summary>
/// Research 07 §7.1, multi-face: the shader's per-fragment face addressing replayed in fp32 statement by statement
/// (EsFragmentFace, EsDirectionToFaceUv, CubemapUvDelta, EsTableEntry's page split and edge snap) against exact double
/// answers near cube edges and corners, and the clip stack's face slots, gate and whole-face tables.
/// </summary>
internal static class MultiFaceSelfTest
{
    private const double R = 6_371_000.0;
    private const double PixelAngle = 1.3e-3; // 70° over 1080 px

    public static void Run(Action<bool, string> check)
    {
        Addressing(check);
        EdgeAdjacency(check);
        SlotAssignment(check);
        SecondaryGate(check);
        WholeFaceTables(check);
        LookupMatchesResolveNearACorner(check);
    }

    // ---- fp32 replay ----

    /// <summary>The block's anchor as the shader reads it.</summary>
    private readonly record struct ShaderAnchor(float Ax, float Ay, float Az, float InvRadius, int Mask, int AbsMax, float[] FaceUv);

    private static ShaderAnchor ReadAnchor(Vec3d cameraCcf)
    {
        var block = new ParamsBlock();
        ParamsBuilder.Fill(block, new ViewInputs(cameraCcf, -cameraCcf, R), new BlockSettings(true, DebugMode.Off, 0f));
        var faceUv = new float[24];
        for (int f = 0; f < 6; f++)
            for (int c = 0; c < 4; c++)
                faceUv[f * 4 + c] = block.GetFloat(ParamsLayout.SlotFaceAnchorUv + f, c);
        return new ShaderAnchor(block.GetFloat(ParamsLayout.SlotAnchorDirHi, 0), block.GetFloat(ParamsLayout.SlotAnchorDirHi, 1),
            block.GetFloat(ParamsLayout.SlotAnchorDirHi, 2), block.GetFloat(ParamsLayout.SlotAnchorDirLo, 3),
            (int)(block.GetFloat(ParamsLayout.SlotVtFaceMask, 0) + 0.5f), (int)(block.GetFloat(ParamsLayout.SlotVtFaceMask, 1) + 0.5f), faceUv);
    }

    /// <summary>EsAnchoredDelta in fp32 (camToAnchor is zero for the camera-nadir anchor).</summary>
    private static (float X, float Y, float Z) Delta(in ShaderAnchor a, Vec3d fromCamera)
    {
        float ox = (float)fromCamera.X * a.InvRadius, oy = (float)fromCamera.Y * a.InvRadius, oz = (float)fromCamera.Z * a.InvRadius;
        float m = 2f * (a.Ax * ox + a.Ay * oy + a.Az * oz) + (ox * ox + oy * oy + oz * oz);
        float s = MathF.Sqrt(1f + m);
        float k = m / (1f + s);
        return ((ox - a.Ax * k) / s, (oy - a.Ay * k) / s, (oz - a.Az * k) / s);
    }

    /// <summary>EsDirectionToFaceUv in fp32.</summary>
    private static int FaceOf(float x, float y, float z, out float u, out float v)
    {
        float ax = MathF.Abs(x), ay = MathF.Abs(y), az = MathF.Abs(z);
        float px, py, q;
        int face;
        if (ax >= ay && ax >= az) { q = ax; if (x > 0f) { face = 0; px = -z; py = -y; } else { face = 1; px = z; py = -y; } }
        else if (ay >= ax && ay >= az) { q = ay; if (y > 0f) { face = 2; px = x; py = z; } else { face = 3; px = x; py = -z; } }
        else { q = az; if (z > 0f) { face = 4; px = x; py = -y; } else { face = 5; px = -x; py = -y; } }
        u = (px / q) * 0.5f + 0.5f;
        v = (py / q) * 0.5f + 0.5f;
        return face;
    }

    /// <summary>Core CubemapUvDelta in fp32.</summary>
    private static (float U, float V) UvDelta(float ax, float ay, float az, float dx, float dy, float dz, int face)
    {
        float q, dq, px, py, dpx, dpy;
        switch (face)
        {
            case 0: q = ax; dq = dx; px = -az; py = -ay; dpx = -dz; dpy = -dy; break;
            case 1: q = -ax; dq = -dx; px = az; py = -ay; dpx = dz; dpy = -dy; break;
            case 2: q = ay; dq = dy; px = ax; py = az; dpx = dx; dpy = dz; break;
            case 3: q = -ay; dq = -dy; px = ax; py = -az; dpx = dx; dpy = -dz; break;
            case 4: q = az; dq = dz; px = ax; py = -ay; dpx = dx; dpy = -dy; break;
            default: q = -az; dq = -dz; px = -ax; py = -ay; dpx = -dx; dpy = -dy; break;
        }
        float den = q + dq;
        return (0.5f * (dpx - (px / q) * dq) / den, 0.5f * (dpy - (py / q) * dq) / den);
    }

    private readonly record struct FragCoord(int Face, bool Anchored, float UHi, float VHi, float ULo, float VLo, float Du, float Dv, int MaxLevel,
        float DirX, float DirY, float DirZ);

    /// <summary>EsFragmentFace in fp32 (without the derivatives).</summary>
    private static FragCoord Fragment(in ShaderAnchor a, Vec3d fromCamera)
    {
        var (dx, dy, dz) = Delta(a, fromCamera);
        float x = a.Ax + dx, y = a.Ay + dy, z = a.Az + dz;
        int face = FaceOf(x, y, z, out float pu, out float pv);
        bool anchored = ((a.Mask >> face) & 1) != 0;
        if (!anchored)
            return new FragCoord(face, false, pu, pv, 0, 0, 0, 0, a.AbsMax > 0 ? a.AbsMax : 12, x, y, z);
        var (du, dv) = UvDelta(a.Ax, a.Ay, a.Az, dx, dy, dz, face);
        return new FragCoord(face, true, a.FaceUv[face * 4], a.FaceUv[face * 4 + 1], a.FaceUv[face * 4 + 2], a.FaceUv[face * 4 + 3], du, dv, 18, x, y, z);
    }

    /// <summary>EsTableEntry's page split for one axis, with the edge snap. Page -2 means "outside" (an error).</summary>
    private static (int Page, float Local) Page(float hi, float lo, float delta, int level)
    {
        float n = MathF.Pow(2f, level);
        float scaledHi = hi * n;
        float wholeHi = MathF.Floor(scaledHi);
        float f = (scaledHi - wholeHi) + (lo + delta) * n;
        float whole = MathF.Floor(f);
        float pageF = wholeHi + whole;
        float local = f - whole;
        if (pageF < -1f || pageF > n) return (-2, 0);
        if (pageF < 0f) { pageF = 0f; local = 0f; }
        if (pageF > n - 1f) { pageF = n - 1f; local = 1f; }
        return ((int)pageF, local);
    }

    private static void Addressing(Action<bool, string> check)
    {
        // Anchors: a face centre, 1 km from the face 3/4 edge, at the 0/3/4 corner, 3000 km from the 3/4 edge.
        var anchors = new (string Name, Vec3d Dir)[]
        {
            ("face 3 centre", new Vec3d(0, -1, 0)),
            ("1 km from the 3/4 edge", Towards(CubeMap.FaceUvToDirection(3, 0.5, 0.0), new Vec3d(0, -1, 0), 1_000)),
            ("0/3/4 corner", Towards(CubeMap.FaceUvToDirection(3, 1.0, 0.0), new Vec3d(0, -1, 0), 1_000)),
            ("3000 km from the 3/4 edge", Towards(CubeMap.FaceUvToDirection(3, 0.5, 0.0), new Vec3d(0, -1, 0), 3_000_000)),
        };
        var rng = new Random(7);
        int samples = 0, wrongPages = 0, wrongFaces = 0, edgeAmbiguous = 0, outside = 0, plainOverCap = 0, plainSamples = 0;
        double worstAnchored = 0, worstPlain = 0, worstDerivative = 0;
        int derivativeSamples = 0, nonFinite = 0;
        foreach (var (name, anchorDir) in anchors)
        foreach (double altitude in new[] { 2_000.0, 50_000.0, 300_000.0, 2_000_000.0 })
        {
            Vec3d camera = anchorDir.Normalized() * (R + altitude);
            ShaderAnchor a = ReadAnchor(camera);
            for (int i = 0; i < 640; i++)
            {
                // Within 0-500 km of the 3/4 edge or the 0/3/4 corner, on face 3's extended plane (so both sides).
                bool corner = (i & 3) == 0;
                double across = (rng.NextDouble() * 2 - 1) * 0.08;
                double u = corner ? 1 + (rng.NextDouble() * 2 - 1) * 0.08 : rng.NextDouble();
                double v = across;
                Vec3d ground = CubeMap.FaceUvToCubePoint(3, u, v).Normalized() * R;
                double distance = (ground - camera).Length;
                FragCoord fc = Fragment(a, ground - camera);
                int exactFace = CubeMap.DirectionToFaceUv(ground, out double eu, out double ev);
                if (fc.Face != exactFace)
                {
                    CubeMap.DirectionToUvOnFace(ground, fc.Face, out double fu, out double fv);
                    double offFace = Math.Max(Math.Max(-fu, fu - 1), Math.Max(-fv, fv - 1));
                    double toEdge = Math.Min(Math.Min(eu, 1 - eu), Math.Min(ev, 1 - ev));
                    if (toEdge < 1e-6 && offFace < 1e-6) { edgeAmbiguous++; eu = fu; ev = fv; }
                    else { wrongFaces++; continue; }
                }
                // The finest level this fragment could want (a 4:1 anisotropic footprint at 1080p), capped like the shader.
                int wanted = CubeMap.LevelForTexelSize(distance * PixelAngle / 4, eu, ev, 7, 18);
                int level = Math.Min(wanted, fc.MaxLevel);
                if (!fc.Anchored)
                {
                    plainSamples++;
                    if (level > 12) plainOverCap++;
                }
                var (pu, lu) = Page(fc.UHi, fc.ULo, fc.Du, level);
                var (pv, lv) = Page(fc.VHi, fc.VLo, fc.Dv, level);
                if (pu == -2 || pv == -2) { outside++; continue; }
                double n = Math.Pow(2, level);
                double exU = Math.Clamp(eu, 0, 1 - 1e-15) * n, exV = Math.Clamp(ev, 0, 1 - 1e-15) * n;
                double err = Math.Max(Math.Abs(pu + (double)lu - exU), Math.Abs(pv + (double)lv - exV)) * PageLayout.PayloadSize;
                if (fc.Anchored) worstAnchored = Math.Max(worstAnchored, err);
                else worstPlain = Math.Max(worstPlain, err * Math.Pow(2, 12 - level));
                bool nearBorderU = Math.Abs(exU - Math.Round(exU)) * PageLayout.PayloadSize < 0.25;
                bool nearBorderV = Math.Abs(exV - Math.Round(exV)) * PageLayout.PayloadSize < 0.25;
                if ((pu != (int)Math.Floor(exU) && !nearBorderU) || (pv != (int)Math.Floor(exV) && !nearBorderV)) wrongPages++;
                samples++;

                // Derivatives: a one-pixel step through the face's Jacobian vs the exact uv difference on that face.
                Vec3d up = ground.Normalized();
                Vec3d t = Vec3d.Cross(up, new Vec3d(rng.NextDouble() - 0.5, rng.NextDouble() - 0.5, rng.NextDouble() - 0.5)).Normalized();
                Vec3d ground2 = (ground + t * (distance * PixelAngle)).Normalized() * R;
                var d1 = Delta(a, ground - camera);
                var d2 = Delta(a, ground2 - camera);
                var (ju, jv) = UvDelta(fc.DirX, fc.DirY, fc.DirZ, d2.X - d1.X, d2.Y - d1.Y, d2.Z - d1.Z, fc.Face);
                if (!float.IsFinite(ju) || !float.IsFinite(jv)) { nonFinite++; continue; }
                CubeMap.DirectionToUvOnFace(ground, fc.Face, out double gu1, out double gv1);
                CubeMap.DirectionToUvOnFace(ground2, fc.Face, out double gu2, out double gv2);
                double edgeDist = Math.Min(Math.Min(gu1, 1 - gu1), Math.Min(gv1, 1 - gv1));
                if (edgeDist > 1e-3)
                {
                    double exact = Math.Sqrt((gu2 - gu1) * (gu2 - gu1) + (gv2 - gv1) * (gv2 - gv1));
                    double diff = Math.Sqrt((ju - (gu2 - gu1)) * (ju - (gu2 - gu1)) + (jv - (gv2 - gv1)) * (jv - (gv2 - gv1)));
                    worstDerivative = Math.Max(worstDerivative, diff / exact);
                    derivativeSamples++;
                }
            }
        }
        check(wrongFaces == 0 && wrongPages == 0 && outside == 0 && worstAnchored < 0.25 && worstPlain < 0.25 && plainOverCap == 0,
            $"multi-face fp32 addressing near the 3/4 edge and 0/3/4 corner ({samples} fragments, 4 anchors x 4 altitudes): "
            + $"{wrongFaces} wrong faces ({edgeAmbiguous} on-edge either way), {wrongPages} wrong pages, {outside} off-face; "
            + $"worst anchored {worstAnchored:F3} texels at the wanted level (< 0.25), plain {worstPlain:F3} L12 texels (< 0.25; fp32 camera-relative positions alone give ~0.05); "
            + $"{plainSamples} plain-path fragments, {plainOverCap} above L12");
        check(nonFinite == 0 && worstDerivative < 0.01 && derivativeSamples > 1000,
            $"per-face uv derivatives through the Jacobian vs exact one-pixel differences ({derivativeSamples} away from edges): "
            + $"worst {worstDerivative * 100:F3}% (< 1%), {nonFinite} non-finite");
    }

    /// <summary>A point <paramref name="metres"/> from <paramref name="from"/> along the great circle towards <paramref name="to"/>.</summary>
    private static Vec3d Towards(Vec3d from, Vec3d to, double metres)
    {
        Vec3d a = from.Normalized(), b = to.Normalized();
        Vec3d t = (b - a * Vec3d.Dot(a, b)).Normalized();
        double angle = metres / R;
        return a * Math.Cos(angle) + t * Math.Sin(angle);
    }

    // ---- clip stack ----

    private static void EdgeAdjacency(Action<bool, string> check)
    {
        bool ok = true;
        for (int f = 0; f < 6; f++)
        for (int e = 0; e < 4; e++)
        {
            int nb = CubeMap.EdgeNeighbour(f, (CubeMap.Edge)e);
            int back = 0;
            for (int e2 = 0; e2 < 4; e2++) if (CubeMap.EdgeNeighbour(nb, (CubeMap.Edge)e2) == f) back++;
            ok &= nb != f && nb != (f ^ 1) && back == 1;
        }
        // Each face's four neighbours are the four faces that are neither itself nor its opposite.
        for (int f = 0; f < 6; f++)
        {
            var set = new HashSet<int>();
            for (int e = 0; e < 4; e++) set.Add(CubeMap.EdgeNeighbour(f, (CubeMap.Edge)e));
            ok &= set.Count == 4;
        }
        check(ok, "cube edge table: every edge has one neighbour, adjacency is symmetric, never self or opposite");
    }

    private static void SlotAssignment(Action<bool, string> check)
    {
        var pool = new PagePool(256);
        var clip = new ClipStack();
        clip.Update(pool, 3, 0.02, 0.97, frame: 1, fadeFrames: 0);
        int nu = CubeMap.EdgeNeighbour(3, CubeMap.Edge.U0), nv = CubeMap.EdgeNeighbour(3, CubeMap.Edge.V1);
        bool slots = clip.SlotOf(3) >= 0 && clip.SlotOf(nu) >= 0 && clip.SlotOf(nv) >= 0;
        int slotOf3 = clip.SlotOf(3), slotOfNv = clip.SlotOf(nv), changes = clip.SlotChanges;

        // Cross the v = 1 edge onto the neighbour near the same corner: the two faces keep their slots.
        Vec3d across = CubeMap.FaceUvToCubePoint(3, 0.02, 1.0005);
        int face = CubeMap.DirectionToFaceUv(across, out double u, out double v);
        clip.Update(pool, face, u, v, frame: 2, fadeFrames: 0);
        bool sticky = face == nv && clip.SlotOf(3) == slotOf3 && clip.SlotOf(nv) == slotOfNv && clip.SlotChanges - changes <= 1;

        // Back to the middle of face 3: one neighbour is replaced at most... and the window of a secondary slot hugs the edge.
        clip.Update(pool, 3, 0.02, 0.5, frame: 3, fadeFrames: 0);
        int s = clip.SlotOf(nu);
        PageTableWindow w = clip.Window(ClipStack.TableIndex(18, s));
        ClipStack.EdgeCentre(3, 0.02, 0.5, nu, out double cu, out double cv);
        bool hugs = w.Face == nu && (cu < 1e-6 || cu > 1 - 1e-6 || cv < 1e-6 || cv > 1 - 1e-6);
        check(slots && sticky && hugs,
            $"face slots: nadir near the corner holds faces 3, {nu}, {nv}; crossing onto {face} keeps both faces' slots "
            + $"({clip.SlotChanges - changes} slot change(s)); a secondary window hugs the shared edge");
    }

    private static void SecondaryGate(Action<bool, string> check)
    {
        var pool = new PagePool(256);
        var clip = new ClipStack();
        // Low over the middle of face 3, nothing wanted elsewhere: secondary slots cost nothing.
        Vec3d mid = CubeMap.FaceUvToDirection(3, 0.5, 0.5);
        int[] finest = [-1, -1, -1, 18, -1, -1];
        clip.SetWantedFinest(finest);
        clip.Update(pool, new ClipFrame(3, 0.5, 0.5, mid, PageSelector.HorizonAngle(R + 1000, R, 9000)), 1, 0);
        int away = clip.LastSecondaryValid;

        // 2000 km up over the 3/4 edge, face 4 wanted to L12: face 4's slot is valid at L7..L12 only.
        Vec3d edge = CubeMap.FaceUvToDirection(3, 0.5, 0.0);
        int f = CubeMap.DirectionToFaceUv(Towards(edge, mid, 10_000), out double u, out double v);
        finest = [-1, -1, -1, 14, 12, -1];
        clip.SetWantedFinest(finest);
        clip.Update(pool, new ClipFrame(f, u, v, edge, PageSelector.HorizonAngle(R + 2_000_000, R, 9000)), 2, 0);
        int s4 = clip.SlotOf(4);
        bool levels = s4 >= 0;
        for (int level = 7; level <= 18 && levels; level++)
            levels &= clip.IsValid(ClipStack.TableIndex(level, s4)) == (level <= 12);
        check(f == 3 && away == 0 && levels,
            $"slot gate: 0 secondary tables away from edges (got {away}); over the edge face 4 is valid exactly at L7..L12");
    }

    private static void WholeFaceTables(Action<bool, string> check)
    {
        var pool = new PagePool(2048);
        var rng = new Random(11);
        for (int i = 0; i < 400; i++)
        {
            var key = new PageKey(rng.Next(6), rng.Next(0, 7), 0, 0);
            key = new PageKey(key.Face, key.Level, rng.Next(1 << key.Level), rng.Next(1 << key.Level));
            if (!pool.IsResident(key)) pool.Allocate(key, 1, false, out _);
        }
        var clip = new ClipStack();
        clip.Update(pool, 3, 0.4, 0.3, 5, 0);
        int mismatches = 0, compared = 0;
        for (int i = 0; i < 6000; i++)
        {
            int face = rng.Next(6), level = rng.Next(5, 7);
            double u = rng.NextDouble(), v = rng.NextDouble();
            if (clip.Lookup(face, level, u, v) is not { } e) { mismatches++; continue; }
            compared++;
            if (e != PageTableBuilder.Resolve(pool, PageKey.FromFaceUv(face, u, v, level))) mismatches++;
        }
        check(mismatches == 0,
            $"whole-face L5/L6 tables on all 6 faces equal a from-scratch resolve ({compared} lookups, {mismatches} mismatches or holes)");
    }

    private static void LookupMatchesResolveNearACorner(Action<bool, string> check)
    {
        // Ragged residency around the 0/3/4 corner, on all three faces.
        Vec3d corner = CubeMap.FaceUvToDirection(3, 1.0, 0.0);
        var pool = new PagePool(4096);
        var rng = new Random(5);
        for (int i = 0; i < 600; i++)
        {
            Vec3d p = (corner + new Vec3d(rng.NextDouble() - 0.5, rng.NextDouble() - 0.5, rng.NextDouble() - 0.5) * 2e-3).Normalized();
            int finest = rng.Next(7, 19);
            for (int level = 0; level <= finest; level++)
            {
                PageKey key = PageKey.FromDirection(p, level);
                if (!pool.IsResident(key) && rng.NextDouble() < 0.9) pool.Allocate(key, 1, false, out _);
            }
        }
        var clip = new ClipStack();
        Vec3d nadir = Towards(corner, new Vec3d(0, -1, 0), 200);
        int face = CubeMap.DirectionToFaceUv(nadir, out double nu, out double nv);
        clip.Update(pool, face, nu, nv, 9, 0);
        int mismatches = 0, compared = 0;
        var perFace = new int[6];
        for (int i = 0; i < 6000; i++)
        {
            Vec3d p = (corner + new Vec3d(rng.NextDouble() - 0.5, rng.NextDouble() - 0.5, rng.NextDouble() - 0.5) * 6e-4).Normalized();
            int f = CubeMap.DirectionToFaceUv(p, out double u, out double v);
            int level = rng.Next(5, 19);
            if (clip.Lookup(f, level, u, v) is not { } e) continue;
            compared++;
            perFace[f]++;
            if (e != PageTableBuilder.Resolve(pool, PageKey.FromFaceUv(f, u, v, level))) mismatches++;
        }
        bool allFaces = perFace[0] > 500 && perFace[3] > 500 && perFace[4] > 500;
        check(mismatches == 0 && allFaces,
            $"clip lookups within 4 km of the 0/3/4 corner equal a from-scratch resolve on all three faces "
            + $"({compared} lookups: f0 {perFace[0]}, f3 {perFace[3]}, f4 {perFace[4]}; {mismatches} mismatches)");
    }
}
