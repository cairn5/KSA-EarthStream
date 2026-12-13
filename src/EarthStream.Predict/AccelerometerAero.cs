namespace EarthStream.Predict;

/// <summary>
/// One reading of the vehicle's accelerometer, copied out of the game at a snapshot (research 07 §2.3).
/// </summary>
/// <param name="Time">Absolute simulation time, s.</param>
/// <param name="Position">CCF position, m.</param>
/// <param name="Velocity">CCF velocity, m/s (the air-relative velocity: the air co-rotates).</param>
/// <param name="Mass">Vehicle mass, kg.</param>
/// <param name="ProperAcceleration">The game's proper acceleration (every non-gravitational force over mass),
/// already rotated into CCF axes, m/s².</param>
/// <param name="BodyRate">Magnitude of the body angular rate, rad/s.</param>
/// <param name="InPhysics">The vehicle is simulated with forces (not on rails).</param>
/// <param name="Powered">Any engine is producing thrust.</param>
/// <param name="ChuteDeployed">Any parachute is out.</param>
/// <param name="FlowDirectionBody">Unit flow direction in the body frame (-v_air in body axes), if known: the held attitude.</param>
public readonly record struct AccelerometerSample(
    double Time,
    Vec3d Position,
    Vec3d Velocity,
    double Mass,
    Vec3d ProperAcceleration,
    double BodyRate,
    bool InPhysics = true,
    bool Powered = false,
    bool ChuteDeployed = false,
    Vec3d? FlowDirectionBody = null);

/// <summary>Why the last sample was or was not used.</summary>
public enum AccelVerdict
{
    Accepted,
    NotInPhysics,
    LowDynamicPressure,
    LowAcceleration,
    ExcessiveAcceleration,
    NoDrag,
    RailsGravity,
    Powered,
    Chute,
    Tumbling,
    BadInput,
}

/// <summary>The estimator's current aerodynamic description of the vehicle.</summary>
/// <param name="CdA">Drag area, m².</param>
/// <param name="LiftToDrag">Lift over drag along the held bank.</param>
/// <param name="Bank">Bank angle of the measured lift, rad (WindAxes convention).</param>
/// <param name="FromMeasurement">True once at least one sample has been accepted; false = the ballistic fallback or a remembered estimate.</param>
/// <param name="FlowDirectionBody">Flow direction in body axes of the last accepted sample (the held attitude), if known.</param>
public readonly record struct AeroEstimate(double CdA, double LiftToDrag, double Bank, bool FromMeasurement, Vec3d? FlowDirectionBody = null)
{
    public double ClA => CdA * LiftToDrag;

    /// <summary>The predictor's aero model for this estimate: a constant row held at the measured bank.</summary>
    public AeroModel ToAeroModel()
    {
        double clA = Math.Abs(LiftToDrag) > 1e-6 ? ClA : 0;
        var attitude = FlowDirectionBody is Vec3d flow ? HeldAttitude.FromBodyFlow(flow, Bank) : new HeldAttitude(Bank);
        return new AeroModel(AeroCoefficientRow.Constant(Math.Max(0, CdA), clA), attitude);
    }
}

/// <summary>Gates and filter of <see cref="AccelerometerAero"/>.</summary>
public sealed record AccelerometerOptions
{
    /// <summary>Below this dynamic pressure the reading is mostly noise, Pa.</summary>
    public double MinDynamicPressure { get; init; } = 50;
    /// <summary>Below this proper acceleration the reading is mostly noise, m/s².</summary>
    public double MinAcceleration { get; init; } = 0.3;
    /// <summary>Above this it is a crash or contact, m/s² (20 g).</summary>
    public double MaxAcceleration { get; init; } = 20 * 9.80665;
    /// <summary>Above this body rate the attitude is changing too fast to hold, rad/s.</summary>
    public double MaxBodyRate { get; init; } = 0.2;
    /// <summary>A reading within this fraction of local gravity is the rails path writing gravity into the field.</summary>
    public double RailsGravityFraction { get; init; } = 0.05;
    /// <summary>Low-pass time constant on CdA, L/D and bank, simulation seconds.</summary>
    public double TimeConstant { get; init; } = 5;
    /// <summary>Drag coefficient for the ballistic fallback (times the frontal area).</summary>
    public double FallbackCd { get; init; } = 1.0;

    public static AccelerometerOptions Default { get; } = new();
}

/// <summary>
/// Estimates the vehicle's aerodynamics from the game's own accelerometer (the proper acceleration the physics step
/// computes as ForceBody / mass). Every gate in research 07 §2.3 must pass for a sample to count; accepted samples are
/// low-pass filtered (first order, <see cref="AccelerometerOptions.TimeConstant"/>) on CdA, L/D and bank. Before the
/// first accepted sample the estimate is a remembered one or a ballistic CdA = Cd × frontal area, flagged as not
/// measured. Pure: no game types; one instance per vehicle, used from the game thread only.
/// </summary>
public sealed class AccelerometerAero
{
    private readonly AccelerometerOptions _options;
    private AeroEstimate _estimate;
    private double _lastAcceptedTime = double.NaN;
    private double _bankSin, _bankCos;

    /// <param name="fallbackFrontalArea">Frontal area (m²) for the ballistic fallback, e.g. from the bounding box.</param>
    /// <param name="remembered">An earlier estimate for the same craft (this session), used before the first sample.</param>
    /// <param name="options">Gates and filter; null = <see cref="AccelerometerOptions.Default"/>.</param>
    public AccelerometerAero(double fallbackFrontalArea, AeroEstimate? remembered = null, AccelerometerOptions? options = null)
    {
        _options = options ?? AccelerometerOptions.Default;
        double area = double.IsFinite(fallbackFrontalArea) && fallbackFrontalArea > 0 ? fallbackFrontalArea : 1.0;
        _estimate = remembered is { } r && double.IsFinite(r.CdA) && r.CdA > 0
            ? r with { FromMeasurement = false }
            : new AeroEstimate(_options.FallbackCd * area, 0, 0, false);
        _bankSin = Math.Sin(_estimate.Bank);
        _bankCos = Math.Cos(_estimate.Bank);
    }

    public AeroEstimate Estimate => _estimate;

    /// <summary>The verdict on the last sample offered.</summary>
    public AccelVerdict LastVerdict { get; private set; } = AccelVerdict.BadInput;

    public int AcceptedCount { get; private set; }
    public int RejectedCount { get; private set; }

    /// <summary>The raw (unfiltered) coefficients of the last accepted sample.</summary>
    public AeroCoefficients LastRaw { get; private set; }

    /// <summary>Dynamic pressure of the last sample offered, Pa.</summary>
    public double LastDynamicPressure { get; private set; }

    /// <summary>
    /// Offers one reading. <paramref name="body"/> supplies Mu (the rails test) and the atmosphere (q); the density
    /// is read from its table at the sample's altitude.
    /// </summary>
    /// <returns>The verdict; the estimate changes only on <see cref="AccelVerdict.Accepted"/>.</returns>
    public AccelVerdict Offer(in AccelerometerSample s, BodyModel body)
    {
        AccelVerdict v = Judge(s, body, out double q, out Vec3d force);
        LastVerdict = v;
        LastDynamicPressure = q;
        if (v != AccelVerdict.Accepted)
        {
            RejectedCount++;
            return v;
        }

        double bank = WindAxes.MeasureBank(s.Position, s.Velocity, force);
        AeroCoefficients c = WindAxes.Decompose(force, q, s.Position, s.Velocity, bank);
        LastRaw = c;
        double ld = c.CdA > 0 ? c.ClA / c.CdA : 0;

        if (!_estimate.FromMeasurement || !double.IsFinite(_lastAcceptedTime))
        {
            _estimate = new AeroEstimate(c.CdA, ld, bank, true, s.FlowDirectionBody);
            _bankSin = Math.Sin(bank);
            _bankCos = Math.Cos(bank);
        }
        else
        {
            double dt = Math.Max(0, s.Time - _lastAcceptedTime);
            double alpha = _options.TimeConstant > 0 ? 1 - Math.Exp(-dt / _options.TimeConstant) : 1;
            // The bank is filtered on the circle, so a wrap at ±π does not swing it through zero.
            _bankSin += alpha * (Math.Sin(bank) - _bankSin);
            _bankCos += alpha * (Math.Cos(bank) - _bankCos);
            _estimate = new AeroEstimate(
                _estimate.CdA + alpha * (c.CdA - _estimate.CdA),
                _estimate.LiftToDrag + alpha * (ld - _estimate.LiftToDrag),
                Math.Atan2(_bankSin, _bankCos),
                true,
                s.FlowDirectionBody ?? _estimate.FlowDirectionBody);
        }
        _lastAcceptedTime = s.Time;
        AcceptedCount++;
        return v;
    }

    private AccelVerdict Judge(in AccelerometerSample s, BodyModel body, out double q, out Vec3d force)
    {
        q = 0;
        force = Vec3d.Zero;
        if (!s.Position.IsFinite || !s.Velocity.IsFinite || !s.ProperAcceleration.IsFinite || !(s.Mass > 0) || !double.IsFinite(s.Time))
            return AccelVerdict.BadInput;
        if (!s.InPhysics) return AccelVerdict.NotInPhysics;

        double r = s.Position.Length;
        double altitude = r - body.MeanRadius;
        double rho = body.Atmosphere?.Sample(altitude).Density ?? 0;
        double speed = s.Velocity.Length;
        q = 0.5 * rho * speed * speed;

        Vec3d a = s.ProperAcceleration;
        double accel = a.Length;
        // The rails path writes gravity (pointing down) into the accelerometer field. Only that sign is tested: a
        // steady fall at terminal velocity reads drag = weight pointing up, -g, which is a perfectly good sample.
        if (r > 0 && body.Mu > 0)
        {
            Vec3d g = s.Position * (-body.Mu / (r * r * r));
            double gl = g.Length;
            if (gl > 0 && (a - g).Length < _options.RailsGravityFraction * gl)
                return AccelVerdict.RailsGravity;
        }
        if (s.Powered) return AccelVerdict.Powered;
        if (s.ChuteDeployed) return AccelVerdict.Chute;
        if (!(s.BodyRate < _options.MaxBodyRate)) return AccelVerdict.Tumbling;
        if (!(q > _options.MinDynamicPressure)) return AccelVerdict.LowDynamicPressure;
        if (!(accel > _options.MinAcceleration)) return AccelVerdict.LowAcceleration;
        if (!(accel < _options.MaxAcceleration)) return AccelVerdict.ExcessiveAcceleration;
        Vec3d u = s.Velocity / speed;
        if (!(-Vec3d.Dot(a, u) > 0)) return AccelVerdict.NoDrag;

        force = a * s.Mass;
        return AccelVerdict.Accepted;
    }
}

/// <summary>Whether a path can reach the ground (research 07 §2.1): cheap two-body test, no game objects.</summary>
public static class Suborbital
{
    /// <summary>
    /// Periapsis radius of the osculating two-body orbit, m. The CCF velocity is made inertial by adding ω × r.
    /// Returns +inf for a radial escape and NaN for bad input.
    /// </summary>
    public static double PeriapsisRadius(Vec3d positionCcf, Vec3d velocityCcf, Vec3d angularVelocity, double mu)
    {
        if (!positionCcf.IsFinite || !velocityCcf.IsFinite || !(mu > 0)) return double.NaN;
        double r = positionCcf.Length;
        if (!(r > 0)) return double.NaN;
        Vec3d v = velocityCcf + Vec3d.Cross(angularVelocity, positionCcf);
        Vec3d h = Vec3d.Cross(positionCcf, v);
        double h2 = h.LengthSquared;
        // e = ((v² - μ/r) r - (r·v) v) / μ
        Vec3d e = (positionCcf * (v.LengthSquared - mu / r) - v * Vec3d.Dot(positionCcf, v)) / mu;
        double ecc = e.Length;
        // r_p = h² / (μ (1 + e)) holds for every conic.
        return h2 / (mu * (1 + ecc));
    }

    /// <summary>
    /// True if the vehicle can come down to the surface: it is inside the atmosphere top already, or its
    /// periapsis is below it and it is not leaving on an escape path.
    /// </summary>
    public static bool CanReachGround(Vec3d positionCcf, Vec3d velocityCcf, BodyModel body)
    {
        double top = body.MeanRadius + Math.Max(body.Atmosphere?.Height ?? 0, body.SurfaceCeiling);
        double r = positionCcf.Length;
        if (!double.IsFinite(r)) return false;
        if (r < top) return true;
        double rp = PeriapsisRadius(positionCcf, velocityCcf, body.AngularVelocity, body.Mu);
        if (!(rp < top)) return false;
        // On an escape conic the periapsis is behind us once r·v > 0.
        Vec3d v = velocityCcf + Vec3d.Cross(body.AngularVelocity, positionCcf);
        double energy = 0.5 * v.LengthSquared - body.Mu / r;
        return energy < 0 || Vec3d.Dot(positionCcf, v) < 0;
    }
}
