namespace EarthStream.Predict;

/// <summary>Aerodynamic force per unit dynamic pressure (m^2), resolved in wind axes.</summary>
/// <param name="CdA">Drag area: force against the air-relative velocity.</param>
/// <param name="ClA">Lift area: force along the banked lift direction.</param>
/// <param name="CyA">Side-force area: force along velocity x lift (to the right of the lift vector).</param>
public readonly record struct AeroCoefficients(double CdA, double ClA, double CyA)
{
    public double LiftToDrag => CdA > 0 ? ClA / CdA : 0;
}

/// <summary>
/// A small Mach-indexed row of wind-axis coefficients for one held flow direction. The mod builds it from the live
/// force probe plus a private surface-flow sweep (research 02 §1.3); here it is just numbers. Linear in Mach between
/// nodes and held constant beyond the ends.
/// </summary>
public sealed class AeroCoefficientRow
{
    private readonly double[] _mach;
    private readonly AeroCoefficients[] _coefficients;
    // Read-only views handed out instead of the arrays, so a caller cannot cast back and mutate a row that a
    // submitted snapshot (and so the worker thread) is already using.
    private readonly IReadOnlyList<double> _machView;
    private readonly IReadOnlyList<AeroCoefficients> _coefficientsView;

    public AeroCoefficientRow(IReadOnlyList<double> mach, IReadOnlyList<AeroCoefficients> coefficients)
    {
        ArgumentNullException.ThrowIfNull(mach);
        ArgumentNullException.ThrowIfNull(coefficients);
        if (mach.Count == 0 || mach.Count != coefficients.Count)
            throw new ArgumentException("Mach and coefficient lists must be non-empty and the same length.");
        _mach = mach.ToArray();
        _coefficients = coefficients.ToArray();
        for (int i = 1; i < _mach.Length; i++)
            if (!(_mach[i] > _mach[i - 1]))
                throw new ArgumentException("Mach nodes must be strictly increasing.", nameof(mach));
        _machView = Array.AsReadOnly(_mach);
        _coefficientsView = Array.AsReadOnly(_coefficients);
        foreach (AeroCoefficients c in _coefficients)
        {
            HasLift |= c.ClA != 0;
            HasSide |= c.CyA != 0;
        }
    }

    /// <summary>A row that is the same at every Mach (e.g. the probe values alone, or a default ballistic coefficient).</summary>
    public static AeroCoefficientRow Constant(double cdA, double clA = 0, double cyA = 0) =>
        new([0.0], [new AeroCoefficients(cdA, clA, cyA)]);

    public IReadOnlyList<double> Mach => _machView;
    public IReadOnlyList<AeroCoefficients> Coefficients => _coefficientsView;

    /// <summary>True when any node has a non-zero lift area.</summary>
    public bool HasLift { get; }

    /// <summary>True when any node has a non-zero side-force area.</summary>
    public bool HasSide { get; }

    public AeroCoefficients Evaluate(double mach)
    {
        double[] m = _mach;
        if (!(mach > m[0]))
            return _coefficients[0]; // also NaN Mach (vacuum) -> first node, harmless because q is 0 there
        int last = m.Length - 1;
        if (mach >= m[last])
            return _coefficients[last];
        // Rows are about 8 nodes long, so a linear scan is as fast as a binary search.
        int hi = 1;
        while (m[hi] < mach) hi++;
        int lo = hi - 1;
        double f = (mach - m[lo]) / (m[hi] - m[lo]);
        AeroCoefficients a = _coefficients[lo], b = _coefficients[hi];
        return new AeroCoefficients(
            a.CdA + (b.CdA - a.CdA) * f,
            a.ClA + (b.ClA - a.ClA) * f,
            a.CyA + (b.CyA - a.CyA) * f);
    }
}

/// <summary>
/// The attitude the predictor assumes the vehicle holds relative to the air. The angle of attack and sideslip (or
/// equivalently the flow direction in the body frame) are baked into the coefficient row the mod supplies; the
/// predictor itself only needs the bank, which orients the lift vector about the velocity.
/// </summary>
/// <param name="Bank">Bank angle, rad. 0 puts lift in the vertical plane, pointing up; positive rotates it to the right.</param>
/// <param name="FlowDirectionBody">Unit flow direction in the body frame (-v_air_body / |v_air|) the row was built for, if known.</param>
/// <param name="AngleOfAttack">Angle of attack the row was built for, rad, if the mod describes the hold that way.</param>
/// <param name="Sideslip">Sideslip the row was built for, rad.</param>
public readonly record struct HeldAttitude(
    double Bank,
    Vec3d? FlowDirectionBody = null,
    double AngleOfAttack = 0,
    double Sideslip = 0)
{
    public static HeldAttitude FromAngles(double angleOfAttack, double sideslip, double bank) =>
        new(bank, null, angleOfAttack, sideslip);

    public static HeldAttitude FromBodyFlow(Vec3d flowDirectionBody, double bank) =>
        new(bank, flowDirectionBody.NormalizedOrZero());

    /// <summary>
    /// True when the hold differs enough that the coefficient row should be rebuilt and a new prediction made
    /// (research 02 §1.2 suggests 5 degrees of flow direction and 10 degrees of bank).
    /// </summary>
    public bool ChangedSignificantly(HeldAttitude other, double flowToleranceRad, double bankToleranceRad)
    {
        if (Math.Abs(AngleMath.WrapPi(Bank - other.Bank)) > bankToleranceRad)
            return true;
        if (FlowDirectionBody is Vec3d a && other.FlowDirectionBody is Vec3d b)
            return Vec3d.AngleBetween(a, b) > flowToleranceRad;
        if (FlowDirectionBody.HasValue != other.FlowDirectionBody.HasValue)
            return true;
        return Math.Abs(AngleOfAttack - other.AngleOfAttack) > flowToleranceRad
            || Math.Abs(Sideslip - other.Sideslip) > flowToleranceRad;
    }
}

/// <summary>
/// Everything the predictor needs about aerodynamics: the coefficient row, the held bank, and scale factors.
/// The scales let the mod absorb the live/private mismatch (k = live CdA / private CdA) and let the dispersion
/// runs perturb drag and lift independently.
/// </summary>
public sealed record AeroModel(
    AeroCoefficientRow Row,
    HeldAttitude Attitude,
    double DragScale = 1.0,
    double LiftScale = 1.0,
    double SideScale = 1.0)
{
    /// <summary>A vehicle with no aerodynamic force at all (pure Kepler in a rotating frame).</summary>
    public static AeroModel None { get; } = new(AeroCoefficientRow.Constant(0), new HeldAttitude(0));

    /// <summary>
    /// True when the model can produce any force across the velocity (lift or side force after scaling). Both the
    /// equations of motion and the dispersion set use this one predicate, so a model whose lift is scaled to zero
    /// neither evaluates the lift frame nor runs lift and bank variants that could not differ from the nominal.
    /// </summary>
    public bool HasLateralForce => (Row.HasLift && LiftScale != 0) || (Row.HasSide && SideScale != 0);

    /// <summary>Scaled coefficients at <paramref name="mach"/>.</summary>
    public AeroCoefficients Evaluate(double mach)
    {
        AeroCoefficients c = Row.Evaluate(mach);
        return new AeroCoefficients(c.CdA * DragScale, c.ClA * LiftScale, c.CyA * SideScale);
    }
}

internal static class AngleMath
{
    /// <summary>Wraps an angle to (-pi, pi].</summary>
    public static double WrapPi(double a)
    {
        a = Math.IEEERemainder(a, 2 * Math.PI);
        return a <= -Math.PI ? a + 2 * Math.PI : a;
    }
}
