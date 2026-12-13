namespace EarthStream.Predict;

/// <summary>Integration settings. The defaults aim at page-level accuracy (metres), not navigation accuracy.</summary>
public sealed record PredictorOptions
{
    /// <summary>Longest time of flight to integrate, s.</summary>
    public double Horizon { get; init; } = 3600;

    /// <summary>Allowed local position error per step, m.</summary>
    public double PositionTolerance { get; init; } = 0.5;

    /// <summary>Allowed local velocity error per step, m/s.</summary>
    public double VelocityTolerance { get; init; } = 5e-3;

    /// <summary>Smallest step, s. A step this short is accepted whatever its error so the run always progresses.</summary>
    public double MinStep { get; init; } = 1e-3;

    /// <summary>Longest step outside the atmosphere, s. Bounds the gap between path samples for the planner.</summary>
    public double MaxStepVacuum { get; init; } = 30;

    /// <summary>Longest step in air, s.</summary>
    public double MaxStepAtmosphere { get; init; } = 4;

    /// <summary>
    /// The step is also capped at this fraction of (altitude / speed), so samples get denser as the ground nears,
    /// which is where the planner needs them.
    /// </summary>
    public double AltitudeStepFraction { get; init; } = 0.25;

    /// <summary>Altitude floor for that cap, m, so steps near the ground still travel ~fraction x floor metres.</summary>
    public double AltitudeStepFloor { get; init; } = 1000;

    /// <summary>
    /// Distance travelled between terrain lookups once near the surface, m. Research 02 §1.4 gives the stock rule of
    /// one check per 100 m of travel so ridges and dunes are not tunnelled; a ridge at least this wide along the track
    /// is always seen.
    /// </summary>
    public double TerrainCheckSpacing { get; init; } = 100;

    /// <summary>
    /// Terrain is looked up only below the body's highest terrain (<see cref="BodyModel.MaxTerrainHeight"/>) plus this
    /// margin, m. Both ends of every step above that are assumed clear, so the bound must be conservative.
    /// </summary>
    public double TerrainMargin { get; init; } = 500;

    /// <summary>The impact time is refined by bisection to this tolerance, s.</summary>
    public double ImpactTimeTolerance { get; init; } = 1e-4;

    /// <summary>Hard cap on accepted plus rejected steps.</summary>
    public int MaxSteps { get; init; } = 50_000;

    public static PredictorOptions Default { get; } = new();
}

/// <summary>
/// 3-DOF point-mass trajectory predictor in the body-fixed (CCF) frame: point-mass gravity, Coriolis and
/// centrifugal terms, and wind-axis aerodynamics from a Mach-indexed coefficient row with a held bank. Integrated
/// with the Dormand-Prince 5(4) embedded Runge-Kutta pair under an error tolerance, with the step further capped by
/// altitude and air, and terminated on the surface with bisection on a cubic Hermite interpolant of the last step.
/// The class is stateless and thread-safe; every call allocates only its own sample list.
/// </summary>
public static class TrajectoryPredictor
{
    // Dormand & Prince (1980) RK5(4)7M coefficients: nodes, the stage matrix, and the 5th-order weights (the 7th
    // stage is evaluated at the solution, so it doubles as the next step's first stage).
    private const double C2 = 1.0 / 5, C3 = 3.0 / 10, C4 = 4.0 / 5, C5 = 8.0 / 9;
    private const double A21 = 1.0 / 5;
    private const double A31 = 3.0 / 40, A32 = 9.0 / 40;
    private const double A41 = 44.0 / 45, A42 = -56.0 / 15, A43 = 32.0 / 9;
    private const double A51 = 19372.0 / 6561, A52 = -25360.0 / 2187, A53 = 64448.0 / 6561, A54 = -212.0 / 729;
    private const double A61 = 9017.0 / 3168, A62 = -355.0 / 33, A63 = 46732.0 / 5247, A64 = 49.0 / 176, A65 = -5103.0 / 18656;
    private const double B1 = 35.0 / 384, B3 = 500.0 / 1113, B4 = 125.0 / 192, B5 = -2187.0 / 6784, B6 = 11.0 / 84;
    // Error weights: 5th-order minus 4th-order solution weights.
    private const double E1 = 71.0 / 57600, E3 = -71.0 / 16695, E4 = 71.0 / 1920, E5 = -17253.0 / 339200, E6 = 22.0 / 525, E7 = -1.0 / 40;

    /// <summary>Predicts the path from <paramref name="start"/> until impact, the horizon, or cancellation.</summary>
    public static TrajectoryResult Predict(in VehicleState start, BodyModel body, AeroModel aero,
        PredictorOptions? options = null, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(aero);
        options ??= PredictorOptions.Default;

        if (!start.Position.IsFinite || !start.Velocity.IsFinite || !double.IsFinite(start.Time)
            || !(start.Mass > 0) || !(start.Position.LengthSquared > 0))
            return new TrajectoryResult(TrajectoryOutcome.InvalidInput, start.Time, [], null, 0, 0);

        var dyn = new Dynamics(body, aero, start.Mass);
        var samples = new List<PathSample>(256);
        double t0 = start.Time;

        Vec3d r = start.Position, v = start.Velocity;
        Eval k1 = dyn.Evaluate(r, v);
        samples.Add(new PathSample(t0, r, v, k1.Altitude, k1.Mach, k1.Q));

        // Already on or under the surface (landed, or a snapshot taken mid-contact): the impact is right here.
        double g0 = SurfaceClearance(body, r);
        if (g0 <= 0)
            return new TrajectoryResult(TrajectoryOutcome.Impact, t0, samples.ToArray(), MakeImpact(body, t0, r, v), 0, 0);

        double t = 0;
        double h = Math.Min(1.0, StepCap(options, body, r, v, k1));
        int accepted = 0, rejected = 0;
        TrajectoryOutcome outcome = TrajectoryOutcome.Horizon;
        ImpactPoint? impact = null;

        while (t < options.Horizon)
        {
            if (cancellation.IsCancellationRequested) { outcome = TrajectoryOutcome.Cancelled; break; }
            if (accepted + rejected >= options.MaxSteps) { outcome = TrajectoryOutcome.StepLimit; break; }

            h = Math.Min(h, StepCap(options, body, r, v, k1));
            h = Math.Max(Math.Min(h, options.Horizon - t), Math.Min(options.MinStep, options.Horizon - t));

            // Stages. The position derivative of each stage is that stage's velocity.
            Vec3d r2 = r + h * (A21 * v);
            Vec3d v2 = v + h * (A21 * k1.Accel);
            Eval k2 = dyn.Evaluate(r2, v2);

            Vec3d r3 = r + h * (A31 * v + A32 * v2);
            Vec3d v3 = v + h * (A31 * k1.Accel + A32 * k2.Accel);
            Eval k3 = dyn.Evaluate(r3, v3);

            Vec3d r4 = r + h * (A41 * v + A42 * v2 + A43 * v3);
            Vec3d v4 = v + h * (A41 * k1.Accel + A42 * k2.Accel + A43 * k3.Accel);
            Eval k4 = dyn.Evaluate(r4, v4);

            Vec3d r5 = r + h * (A51 * v + A52 * v2 + A53 * v3 + A54 * v4);
            Vec3d v5 = v + h * (A51 * k1.Accel + A52 * k2.Accel + A53 * k3.Accel + A54 * k4.Accel);
            Eval k5 = dyn.Evaluate(r5, v5);

            Vec3d r6 = r + h * (A61 * v + A62 * v2 + A63 * v3 + A64 * v4 + A65 * v5);
            Vec3d v6 = v + h * (A61 * k1.Accel + A62 * k2.Accel + A63 * k3.Accel + A64 * k4.Accel + A65 * k5.Accel);
            Eval k6 = dyn.Evaluate(r6, v6);

            Vec3d rNew = r + h * (B1 * v + B3 * v3 + B4 * v4 + B5 * v5 + B6 * v6);
            Vec3d vNew = v + h * (B1 * k1.Accel + B3 * k3.Accel + B4 * k4.Accel + B5 * k5.Accel + B6 * k6.Accel);
            Eval k7 = dyn.Evaluate(rNew, vNew);

            Vec3d errR = h * (E1 * v + E3 * v3 + E4 * v4 + E5 * v5 + E6 * v6 + E7 * vNew);
            Vec3d errV = h * (E1 * k1.Accel + E3 * k3.Accel + E4 * k4.Accel + E5 * k5.Accel + E6 * k6.Accel + E7 * k7.Accel);
            double err = Math.Max(errR.Length / options.PositionTolerance, errV.Length / options.VelocityTolerance);

            if (!double.IsFinite(err))
            {
                // A non-finite stage (e.g. passing through the body's centre, or a bad air table); shrink hard and
                // retry. If even the smallest step is non-finite, the equations themselves are broken here: say so
                // rather than reporting an ordinary step-limit.
                rejected++;
                if (h <= options.MinStep) { outcome = TrajectoryOutcome.NonFinite; break; }
                h = Math.Max(h * 0.1, options.MinStep);
                continue;
            }

            if (err > 1 && h > options.MinStep)
            {
                rejected++;
                h = Math.Max(h * Math.Max(0.2, 0.9 * Math.Pow(err, -0.25)), options.MinStep);
                continue;
            }

            accepted++;
            if (TryFindSurfaceCrossing(options, body, r, v, k1.Accel, rNew, vNew, k7.Accel, h, out double s, out Vec3d rHit, out Vec3d vHit))
            {
                double tHit = t0 + t + s * h;
                Eval atHit = dyn.Evaluate(rHit, vHit);
                samples.Add(new PathSample(tHit, rHit, vHit, atHit.Altitude, atHit.Mach, atHit.Q));
                impact = MakeImpact(body, tHit, rHit, vHit);
                outcome = TrajectoryOutcome.Impact;
                break;
            }

            t += h;
            r = rNew;
            v = vNew;
            k1 = k7;
            samples.Add(new PathSample(t0 + t, r, v, k7.Altitude, k7.Mach, k7.Q));

            // Standard step-size controller with a safety factor, limited growth and shrink.
            double factor = err > 0 ? 0.9 * Math.Pow(err, -0.2) : 5;
            h *= Math.Clamp(factor, 0.2, 5);
        }

        return new TrajectoryResult(outcome, t0, samples.ToArray(), impact, accepted, rejected);
    }

    /// <summary>Height above the surface below the point (negative when under it).</summary>
    private static double SurfaceClearance(BodyModel body, Vec3d r)
    {
        double len = r.Length;
        return len - body.MeanRadius - body.SurfaceHeight(r / len);
    }

    private static ImpactPoint MakeImpact(BodyModel body, double time, Vec3d r, Vec3d v)
    {
        Vec3d dir = r.NormalizedOrZero();
        double surface = body.SurfaceHeight(dir);
        return new ImpactPoint(time, dir * (body.MeanRadius + surface), dir, v, surface);
    }

    private static double StepCap(PredictorOptions o, BodyModel body, Vec3d r, Vec3d v, in Eval at)
    {
        double regimeCap = at.Q > 0 ? o.MaxStepAtmosphere : o.MaxStepVacuum;
        // Height above the sea / mean sphere, floored so the cap does not collapse in the last few hundred metres:
        // terrain tunnelling is handled by the surface march, not by tiny steps.
        double height = Math.Max(at.Altitude - (body.SeaLevel ?? 0), o.AltitudeStepFloor);
        double altitudeCap = o.AltitudeStepFraction * height / Math.Max(v.Length, 1);
        return Math.Max(o.MinStep, Math.Min(regimeCap, altitudeCap));
    }

    /// <summary>
    /// Looks for the first surface crossing inside one accepted step. Far above the highest terrain nothing is looked
    /// up. Near the surface the step is marched on its Hermite interpolant every <see cref="PredictorOptions.TerrainCheckSpacing"/>
    /// metres of travel (so a ridge shorter than a step is not tunnelled), and the first sign change is bisected.
    /// </summary>
    private static bool TryFindSurfaceCrossing(PredictorOptions o, BodyModel body,
        Vec3d r0, Vec3d v0, Vec3d a0, Vec3d r1, Vec3d v1, Vec3d a1, double h,
        out double s, out Vec3d rHit, out Vec3d vHit)
    {
        s = 0; rHit = default; vHit = default;
        double ceiling = body.MeanRadius + body.SurfaceCeiling + o.TerrainMargin;
        // The radius inside a step dips below both ends by at most the chord's sagitta, a tiny fraction of the
        // margin with the altitude-proportional step cap, so checking the ends is enough up here.
        if (r0.Length > ceiling && r1.Length > ceiling)
            return false;

        double chord = (r1 - r0).Length;
        int n = (int)Math.Clamp(Math.Ceiling(chord / o.TerrainCheckSpacing), 1, 256);
        double sPrev = 0;
        for (int i = 1; i <= n; i++)
        {
            double si = (double)i / n;
            Vec3d p = Hermite.Position(r0, v0, r1, v1, h, si);
            if (SurfaceClearance(body, p) > 0)
            {
                sPrev = si;
                continue;
            }

            // Bisect on the clearance between the last clear point and this one.
            double lo = sPrev, hi = si;
            double tol = o.ImpactTimeTolerance / h;
            for (int iter = 0; iter < 60 && hi - lo > tol; iter++)
            {
                double mid = 0.5 * (lo + hi);
                if (SurfaceClearance(body, Hermite.Position(r0, v0, r1, v1, h, mid)) > 0) lo = mid; else hi = mid;
            }
            s = hi;
            rHit = Hermite.Position(r0, v0, r1, v1, h, s);
            vHit = Hermite.Position(v0, a0, v1, a1, h, s);
            return true;
        }
        return false;
    }

    /// <summary>Acceleration plus the air values at the evaluated point (kept for the path samples).</summary>
    private readonly struct Eval(Vec3d accel, double altitude, double mach, double q)
    {
        public readonly Vec3d Accel = accel;
        public readonly double Altitude = altitude;
        public readonly double Mach = mach;
        public readonly double Q = q;
    }

    /// <summary>The equation of motion, with the per-run constants hoisted out of the inner loop.</summary>
    private sealed class Dynamics
    {
        private readonly double _mu, _radius, _invMass;
        private readonly Vec3d _omega;
        private readonly bool _rotating;
        private readonly AtmosphereTable? _air;
        private readonly AeroModel _aero;
        private readonly bool _hasLateral;
        private readonly double _cosBank, _sinBank;

        public Dynamics(BodyModel body, AeroModel aero, double mass)
        {
            _mu = body.Mu;
            _radius = body.MeanRadius;
            _omega = body.AngularVelocity;
            _rotating = _omega.LengthSquared > 0;
            _air = body.Atmosphere;
            _aero = aero;
            _invMass = 1.0 / mass;
            _cosBank = Math.Cos(aero.Attitude.Bank);
            _sinBank = Math.Sin(aero.Attitude.Bank);
            _hasLateral = aero.HasLateralForce;
        }

        public Eval Evaluate(Vec3d r, Vec3d v)
        {
            double r2 = r.LengthSquared;
            double len = Math.Sqrt(r2);
            Vec3d a = r * (-_mu / (r2 * len));

            if (_rotating)
            {
                // Body-fixed frame: Coriolis -2 w x v and centrifugal -w x (w x r).
                a -= 2 * Vec3d.Cross(_omega, v) + Vec3d.Cross(_omega, Vec3d.Cross(_omega, r));
            }

            double altitude = len - _radius;
            if (_air == null)
                return new Eval(a, altitude, 0, 0);

            // The game clamps altitude at 0 for air lookups, so do the same.
            AtmosphereSample air = _air.Sample(Math.Max(altitude, 0));
            double speed2 = v.LengthSquared;
            if (air.IsVacuum || speed2 <= 0)
                return new Eval(a, altitude, 0, 0);

            double speed = Math.Sqrt(speed2);
            double q = 0.5 * air.Density * speed2;
            double mach = air.SpeedOfSound > 0 ? speed / air.SpeedOfSound : 0;
            AeroCoefficients c = _aero.Evaluate(mach);
            Vec3d u = v / speed;
            Vec3d force = u * (-c.CdA);
            if (_hasLateral)
            {
                // Unbanked lift: the radial with its along-velocity part removed. Its length is the sine of the angle
                // from vertical, which also drives the fade that keeps the force continuous through vertical.
                Vec3d radial = r / len;
                Vec3d upRaw = radial - u * Vec3d.Dot(radial, u);
                double sinFromVertical = upRaw.Length;
                double fade = WindAxes.VerticalFade(sinFromVertical);
                if (fade > 0)
                {
                    Vec3d up = upRaw / sinFromVertical;
                    Vec3d right = Vec3d.Cross(u, up);
                    Vec3d lift = up * _cosBank + right * _sinBank;
                    Vec3d side = Vec3d.Cross(u, lift);
                    force += (lift * c.ClA + side * c.CyA) * fade;
                }
            }
            a += force * (q * _invMass);
            return new Eval(a, altitude, mach, q);
        }
    }
}
