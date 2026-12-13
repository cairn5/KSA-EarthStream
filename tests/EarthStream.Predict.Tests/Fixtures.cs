using EarthStream.Predict;

namespace EarthStream.Predict.Tests;

/// <summary>Shared test bodies, atmospheres and states (Earth-like numbers; not read from the game).</summary>
internal static class Fixtures
{
    public const double EarthMu = 3.986004418e14;
    public const double EarthRadius = 6_371_000;
    public const double EarthOmega = 7.2921159e-5;
    public const double Deg = Math.PI / 180;

    /// <summary>Isothermal exponential atmosphere: rho0 exp(-h / H), 250 K, gamma 1.4, top at 140 km.</summary>
    public static AtmosphereSample ExponentialAir(double altitude)
    {
        const double rho0 = 1.225, scaleHeight = 7200, temperature = 250, gamma = 1.4, gasConstant = 287.05;
        return new AtmosphereSample(rho0 * Math.Exp(-altitude / scaleHeight), temperature,
            Math.Sqrt(gamma * gasConstant * temperature), gamma);
    }

    public static AtmosphereTable ExponentialTable { get; } = AtmosphereTable.Build(ExponentialAir, 140_000);

    public static BodyModel VacuumEarth(bool rotating) =>
        new(EarthMu, EarthRadius, rotating ? new Vec3d(0, 0, EarthOmega) : Vec3d.Zero);

    public static BodyModel AirEarth(bool rotating) =>
        new(EarthMu, EarthRadius, rotating ? new Vec3d(0, 0, EarthOmega) : Vec3d.Zero, SeaLevel: 0,
            Atmosphere: ExponentialTable);

    /// <summary>
    /// An entry state at <paramref name="altitude"/> over (lat 0, lon 0) heading due east with flight-path angle
    /// <paramref name="gammaDeg"/> (negative is descending).
    /// </summary>
    public static VehicleState EntryState(double altitude, double speed, double gammaDeg, double mass = 10_000, double time = 1000)
    {
        double r = EarthRadius + altitude;
        double g = gammaDeg * Deg;
        return new VehicleState(time, new Vec3d(r, 0, 0), new Vec3d(speed * Math.Sin(g), speed * Math.Cos(g), 0), mass);
    }

    public static AeroModel Ballistic(double cdA) => new(AeroCoefficientRow.Constant(cdA), new HeldAttitude(0));

    public static AeroModel Lifting(double cdA, double liftToDrag, double bankDeg = 0) =>
        new(AeroCoefficientRow.Constant(cdA, liftToDrag * cdA), new HeldAttitude(bankDeg * Deg));

    /// <summary>A capsule-like Mach row: drag rises through transonic, mild L/D.</summary>
    public static AeroModel CapsuleRow(double bankDeg) => new(
        new AeroCoefficientRow(
            [0.5, 0.9, 1.3, 2, 3, 5, 8, 12, 18, 25],
            [
                new(8.0, 1.6, 0), new(10.0, 2.0, 0), new(12.0, 3.0, 0), new(11.5, 3.3, 0), new(11.0, 3.4, 0),
                new(10.8, 3.5, 0), new(10.7, 3.5, 0), new(10.6, 3.5, 0), new(10.6, 3.5, 0), new(10.6, 3.5, 0),
            ]),
        new HeldAttitude(bankDeg * Deg));
}
