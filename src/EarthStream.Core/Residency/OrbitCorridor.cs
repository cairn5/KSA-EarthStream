namespace EarthStream.Core.Residency;

/// <summary>Where a craft is and how it moves, in the body-fixed frame (CCF): metres, metres a second.</summary>
/// <param name="Mu">Gravitational parameter of the body, m3/s2.</param>
/// <param name="Omega">The body's turn rate about +Z, rad/s.</param>
/// <param name="SimSpeed">Time warp: game seconds a real second.</param>
public readonly record struct CraftMotion(Vec3d Position, Vec3d Velocity, double Mu, double Omega, double BodyRadius, double SimSpeed)
{
    public double Altitude => Position.Length - BodyRadius;
}

/// <summary>
/// The ground a craft is going to see: pages along its path over the turning Earth, ahead and a little behind, out towards
/// the horizon on both sides, coarse ones widest and furthest (plan of 15 Dec, part A). For baking to disk before the
/// camera asks; nothing here takes room on the GPU.
/// </summary>
public static class OrbitCorridor
{
    /// <summary>One level's share: half its width, and how far ahead and behind, in real seconds of flight at no warp.</summary>
    public readonly record struct Band(int Level, double HalfWidthM, double AheadSeconds, double BehindSeconds);

    /// <summary>Below this height or speed the camera and the impact predictor do the work.</summary>
    public const double MinAltitudeM = 12_000, MinSpeed = 1_000;

    /// <summary>
    /// The bands for a height. Widths follow what can be seen: a level is worth having where its texel is at most a few
    /// pixels, and nothing is past the horizon. The amounts fit a line of about 5 MB/s at 7.5 km/s (measured: 9 pages/s).
    /// </summary>
    public static List<Band> Bands(double altitudeM, double bodyRadius, double simSpeed)
    {
        double horizon = bodyRadius * Math.Acos(bodyRadius / (bodyRadius + Math.Max(altitudeM, 1000)));
        double seen = Math.Min(horizon, 2_500_000);
        var bands = new List<Band>
        {
            new(5, seen, 1800, 600),
            new(6, seen, 1200, 400),
        };
        // Warp leaves less real time per kilometre: the fine levels would only ever be late.
        if (simSpeed <= 50 && altitudeM < 2_000_000) bands.Add(new(7, Math.Min(seen, 800_000), 480, 150));
        if (simSpeed <= 10 && altitudeM < 800_000) bands.Add(new(8, Math.Min(seen, 350_000), 300, 60));
        if (simSpeed <= 4 && altitudeM < 300_000) bands.Add(new(9, Math.Min(seen, 110_000), 150, 0));
        if (simSpeed <= 2 && altitudeM < 130_000) bands.Add(new(10, Math.Min(seen, 35_000), 90, 0));
        return bands;
    }

    /// <summary>
    /// The pages of <paramref name="bands"/> with the real seconds until each comes into view (0: now), each page once.
    /// Empty when the craft is too low or slow (<see cref="MinAltitudeM"/>), or its numbers are not usable.
    /// </summary>
    public static List<(PageKey Key, double NeedSeconds)> Plan(CraftMotion craft, IReadOnlyList<Band> bands)
    {
        var pages = new List<(PageKey, double)>();
        double speed = craft.Velocity.Length, altitude = craft.Altitude;
        if (!double.IsFinite(speed) || !double.IsFinite(altitude) || altitude < MinAltitudeM || speed < MinSpeed || !(craft.Mu > 0)) return pages;
        double warp = Math.Max(craft.SimSpeed, 1e-3);
        double horizon = craft.BodyRadius * Math.Acos(craft.BodyRadius / craft.Position.Length);
        var best = new Dictionary<ulong, double>();
        foreach (Band band in bands)
        {
            double page = CubeMap.TexelSizeAtFaceCentre(band.Level, craft.BodyRadius) * PageLayout.PayloadSize;
            double step = 0.45 * page, dt = step / speed * (craft.Position.Length / craft.BodyRadius);
            int side = (int)Math.Ceiling(band.HalfWidthM / step);
            double sight = Math.Min(horizon, 3 * band.HalfWidthM) / speed; // a page ahead is seen this long before it is passed
            Walk(band.AheadSeconds, +1);
            Walk(band.BehindSeconds, -1);

            void Walk(double seconds, int sign)
            {
                int steps = (int)Math.Ceiling(seconds / dt);
                Vec3d r = craft.Position, v = Inertial(craft);
                for (int i = 0; i <= steps; i++)
                {
                    double t = i * dt * sign;
                    if (i > 0)
                    {
                        (r, v) = Kepler(r, v, craft.Mu, dt * sign);
                        if (r.Length < craft.BodyRadius + 5_000) return; // down: the impact predictor knows better
                    }
                    // Back to the turning ground, where this moment finds it.
                    Vec3d up = Turn(r, -craft.Omega * t).Normalized();
                    Vec3d along = Turn(v, -craft.Omega * t) - Vec3d.Cross(new Vec3d(0, 0, craft.Omega), Turn(r, -craft.Omega * t));
                    Vec3d across = Vec3d.Cross(up, along).Normalized();
                    double need = sign > 0 ? Math.Max(0, (t - sight) / warp) : 2 + i * dt / warp; // behind: after what is in view ahead
                    for (int s = -side; s <= side; s++)
                    {
                        double a = s * step / craft.BodyRadius;
                        Vec3d d = up * Math.Cos(a) + across * Math.Sin(a);
                        int face = CubeMap.DirectionToFaceUv(d, out double fu, out double fv);
                        ulong key = PageKey.FromFaceUv(face, fu, fv, band.Level).Value;
                        double n = need + Math.Abs(s) * 0.01; // the middle of the track first
                        if (!best.TryGetValue(key, out double old) || n < old) best[key] = n;
                    }
                }
            }
        }
        foreach (var (key, need) in best) pages.Add((PageKey.FromValue(key), need));
        pages.Sort((a, b) => a.Item2.CompareTo(b.Item2));
        return pages;
    }

    private static Vec3d Inertial(CraftMotion c) => c.Velocity + Vec3d.Cross(new Vec3d(0, 0, c.Omega), c.Position);

    /// <summary>One step of two-body motion (velocity Verlet: a step is a small part of an orbit).</summary>
    private static (Vec3d R, Vec3d V) Kepler(Vec3d r, Vec3d v, double mu, double dt)
    {
        Vec3d a = r * (-mu / (r.Length * r.Length * r.Length));
        Vec3d r2 = r + v * dt + a * (0.5 * dt * dt);
        Vec3d a2 = r2 * (-mu / (r2.Length * r2.Length * r2.Length));
        return (r2, v + (a + a2) * (0.5 * dt));
    }

    private static Vec3d Turn(Vec3d p, double angle)
    {
        var (s, c) = Math.SinCos(angle);
        return new Vec3d(c * p.X - s * p.Y, s * p.X + c * p.Y, p.Z);
    }
}
