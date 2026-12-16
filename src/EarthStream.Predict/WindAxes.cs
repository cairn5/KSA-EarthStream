namespace EarthStream.Predict;

/// <summary>
/// The wind-axis frame at a point: <see cref="Forward"/> along the air-relative velocity, <see cref="Lift"/> the
/// banked lift direction, and <see cref="Side"/> = Forward x Lift.
/// </summary>
public readonly record struct WindAxes(Vec3d Forward, Vec3d Lift, Vec3d Side)
{
    /// <summary>
    /// Builds the frame for a vehicle at CCF <paramref name="position"/> moving through the air at
    /// <paramref name="airVelocity"/> with the given <paramref name="bank"/>. At zero bank, lift lies in the vertical
    /// plane spanned by the radial and the velocity, pointing away from the body. Positive bank rotates it right-handed
    /// about the velocity, i.e. towards Forward x Up, which is to the vehicle's right.
    /// </summary>
    public static WindAxes Build(Vec3d position, Vec3d airVelocity, double bank)
    {
        Vec3d u = airVelocity.NormalizedOrZero();
        if (u == Vec3d.Zero)
            u = position.NormalizedOrZero();
        Vec3d up = UnbankedLift(position, u);
        Vec3d lift = bank == 0 ? up : Vec3d.RotateAbout(up, u, bank);
        return new WindAxes(u, lift, Vec3d.Cross(u, lift));
    }

    /// <summary>
    /// Below this angle between the air-relative velocity and the local vertical, held lift and side force fade out
    /// (see <see cref="VerticalFade"/>).
    /// </summary>
    public const double VerticalFadeAngle = 5 * Math.PI / 180;

    private static readonly double SinVerticalFade = Math.Sin(VerticalFadeAngle);

    /// <summary>
    /// Scale in [0, 1] for lift and side force given the sine of the angle between the air-relative velocity and the
    /// local vertical: 1 above <see cref="VerticalFadeAngle"/>, falling smoothly (smoothstep) to 0 at vertical.
    /// The bank is measured from the vertical plane, which does not exist on a vertical path: without the fade, lift
    /// held against the horizontal motion (bank near 180, a booster or ship on final descent) drives the path through
    /// vertical, the plane flips, the lift flips with it, and the integrator chatters on the discontinuity. Fading to
    /// zero makes the force continuous through vertical, and a straight-down fall lands where a ballistic one would
    /// instead of drifting in an arbitrary direction.
    /// </summary>
    public static double VerticalFade(double sinAngleFromVertical)
    {
        double x = sinAngleFromVertical / SinVerticalFade;
        if (!(x > 0))
            return 0;
        if (x >= 1)
            return 1;
        return x * x * (3 - 2 * x);
    }

    /// <summary>The unbanked lift direction: the radial with its along-velocity part removed.</summary>
    public static Vec3d UnbankedLift(Vec3d position, Vec3d unitVelocity)
    {
        Vec3d radial = position.NormalizedOrZero();
        Vec3d up = radial - unitVelocity * Vec3d.Dot(radial, unitVelocity);
        double len = up.Length;
        // Falling straight down (or up) leaves no vertical plane; any perpendicular will do because the bank is
        // then meaningless, and the predictor fades lateral force out there anyway (VerticalFade).
        return len > 1e-9 ? up / len : Vec3d.AnyPerpendicular(unitVelocity);
    }

    /// <summary>
    /// Bank angle of a measured aerodynamic force: the angle of its part perpendicular to the velocity, measured
    /// about the velocity from the unbanked lift direction. Measuring bank from the actual lift avoids needing a
    /// body "lift axis", which axisymmetric boosters do not have. Returns 0 if there is no perpendicular force.
    /// </summary>
    public static double MeasureBank(Vec3d position, Vec3d airVelocity, Vec3d aeroForce)
    {
        Vec3d u = airVelocity.NormalizedOrZero();
        if (u == Vec3d.Zero)
            return 0;
        Vec3d perp = aeroForce - u * Vec3d.Dot(aeroForce, u);
        if (perp.LengthSquared < 1e-24)
            return 0;
        Vec3d up = UnbankedLift(position, u);
        Vec3d right = Vec3d.Cross(u, up);
        return Math.Atan2(Vec3d.Dot(perp, right), Vec3d.Dot(perp, up));
    }

    /// <summary>
    /// Splits a measured aerodynamic force into wind-axis areas (m^2) at dynamic pressure <paramref name="q"/>, for
    /// the given <paramref name="bank"/>. With bank = <see cref="MeasureBank"/> of the same force, CyA comes out 0.
    /// </summary>
    public static AeroCoefficients Decompose(Vec3d aeroForce, double q, Vec3d position, Vec3d airVelocity, double bank)
    {
        if (!(q > 0))
            return default;
        WindAxes axes = Build(position, airVelocity, bank);
        return new AeroCoefficients(
            -Vec3d.Dot(aeroForce, axes.Forward) / q,
            Vec3d.Dot(aeroForce, axes.Lift) / q,
            Vec3d.Dot(aeroForce, axes.Side) / q);
    }
}
