namespace EarthStream.Predict;

/// <summary>Air properties at one altitude. All zero means vacuum.</summary>
public readonly record struct AtmosphereSample(double Density, double Temperature, double SpeedOfSound, double Gamma)
{
    public static readonly AtmosphereSample Vacuum = new(0, 0, 0, 0);

    public bool IsVacuum => !(Density > MinMeaningfulDensity);

    // Anything this thin gives no force at any speed we model; also treats the table's log floor as vacuum.
    private const double MinMeaningfulDensity = 1e-25;
}

/// <summary>
/// An immutable altitude -> air table, sampled once from a delegate (in the mod: the body's
/// <c>PhysicalAtmosphere.ComputeConditionsAtAltitude</c> plus the mixture's speed of sound and gamma) so the worker
/// thread never touches game objects. Nodes are log-spaced in altitude, which puts most of them low down where the
/// density scale height matters, and the caller may add exact breakpoints (temperature-profile corners).
/// </summary>
public sealed class AtmosphereTable
{
    // Offset that lets a log spacing include altitude 0: nodes are uniform in log(alt + LogOffset).
    private const double LogOffset = 50.0;

    private readonly double[] _altitude;
    private readonly double[] _logDensity;   // ln(rho); density is interpolated log-linearly (it is near-exponential)
    private readonly double[] _temperature;
    private readonly double[] _speedOfSound;
    private readonly double[] _gamma;

    /// <summary>Altitude (above mean radius) at and above which the air is vacuum, as in the game's atmosphere.</summary>
    public double Height { get; }

    public int NodeCount => _altitude.Length;

    private AtmosphereTable(double height, double[] alt, double[] logRho, double[] t, double[] a, double[] g)
    {
        Height = height;
        _altitude = alt;
        _logDensity = logRho;
        _temperature = t;
        _speedOfSound = a;
        _gamma = g;
    }

    /// <summary>
    /// Samples <paramref name="sampler"/> at <paramref name="nodeCount"/> log-spaced altitudes from 0 to
    /// <paramref name="height"/>, plus any <paramref name="breakpoints"/> inside that range. Bad samples are repaired
    /// rather than kept (see <see cref="Sanitise"/>), so one NaN from the game cannot poison every prediction.
    /// Throws on a non-positive or non-finite height, a bad node count, or whatever the sampler throws: the mod
    /// should call <see cref="TryBuild"/> (or wrap this) on the main thread and fall back to no atmosphere.
    /// </summary>
    public static AtmosphereTable Build(Func<double, AtmosphereSample> sampler, double height, int nodeCount = 384,
        IEnumerable<double>? breakpoints = null)
    {
        ArgumentNullException.ThrowIfNull(sampler);
        if (!(height > 0) || !double.IsFinite(height))
            throw new ArgumentOutOfRangeException(nameof(height), "Atmosphere height must be positive and finite.");
        if (nodeCount < 2)
            throw new ArgumentOutOfRangeException(nameof(nodeCount));

        var altitudes = new SortedSet<double>();
        double logMin = Math.Log(LogOffset), logMax = Math.Log(height + LogOffset);
        for (int i = 0; i < nodeCount; i++)
        {
            double f = (double)i / (nodeCount - 1);
            altitudes.Add(Math.Max(0, Math.Exp(logMin + f * (logMax - logMin)) - LogOffset));
        }
        if (breakpoints != null)
            foreach (double b in breakpoints)
                if (b > 0 && b < height && double.IsFinite(b))
                    altitudes.Add(b);

        int n = altitudes.Count;
        var alt = new double[n];
        var logRho = new double[n];
        var t = new double[n];
        var a = new double[n];
        var g = new double[n];
        var rho = new double[n];
        int k = 0;
        foreach (double h in altitudes)
        {
            AtmosphereSample s = sampler(h);
            alt[k] = h;
            rho[k] = s.Density;
            t[k] = s.Temperature;
            a[k] = s.SpeedOfSound;
            g[k] = s.Gamma;
            k++;
        }
        Sanitise(rho, t, a, g);
        for (int i = 0; i < n; i++)
            logRho[i] = Math.Log(Math.Max(rho[i], MinDensity));
        return new AtmosphereTable(height, alt, logRho, t, a, g);
    }

    /// <summary>
    /// <see cref="Build"/> that never throws: returns false (and the exception) on a bad height or a sampler that
    /// throws, so a snapshot hook can carry on with an airless body instead of failing.
    /// </summary>
    public static bool TryBuild(Func<double, AtmosphereSample> sampler, double height, out AtmosphereTable? table,
        out Exception? error, int nodeCount = 384, IEnumerable<double>? breakpoints = null)
    {
        try
        {
            table = Build(sampler, height, nodeCount, breakpoints);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            table = null;
            error = ex;
            return false;
        }
    }

    // A zero density node (the very top of some profiles) would make the log -inf; floor it far below anything that
    // produces a measurable force, which Sample then treats as vacuum.
    private const double MinDensity = 1e-30;

    /// <summary>
    /// Repairs bad samples in place. A non-finite or negative density becomes vacuum (0). A non-finite or
    /// non-positive temperature, speed of sound or gamma takes the nearest good value below it (or above it, for the
    /// bottom nodes); a column with no good value at all becomes 0, which the predictor reads as Mach 0.
    /// </summary>
    internal static void Sanitise(double[] density, double[] temperature, double[] speedOfSound, double[] gamma)
    {
        for (int i = 0; i < density.Length; i++)
            if (!double.IsFinite(density[i]) || density[i] < 0)
                density[i] = 0;
        FillFromNeighbours(temperature);
        FillFromNeighbours(speedOfSound);
        FillFromNeighbours(gamma);
    }

    private static void FillFromNeighbours(double[] values)
    {
        static bool Good(double x) => double.IsFinite(x) && x > 0;
        int firstGood = Array.FindIndex(values, Good);
        if (firstGood < 0)
        {
            Array.Clear(values);
            return;
        }
        for (int i = 0; i < firstGood; i++)
            values[i] = values[firstGood];
        for (int i = firstGood + 1; i < values.Length; i++)
            if (!Good(values[i]))
                values[i] = values[i - 1];
    }

    /// <summary>
    /// Air at <paramref name="altitude"/> above mean radius. Below 0 the bottom node is used (the game clamps
    /// altitude at 0 too); at or above <see cref="Height"/> it is vacuum.
    /// </summary>
    public AtmosphereSample Sample(double altitude)
    {
        if (!(altitude < Height))
            return AtmosphereSample.Vacuum; // also catches NaN
        double[] alt = _altitude;
        if (altitude <= alt[0])
            return Node(0);
        int last = alt.Length - 1;
        if (altitude >= alt[last])
            return Node(last);

        int i = Array.BinarySearch(alt, altitude);
        if (i >= 0)
            return Node(i);
        int hi = ~i, lo = hi - 1;
        double f = (altitude - alt[lo]) / (alt[hi] - alt[lo]);
        return new AtmosphereSample(
            Math.Exp(Lerp(_logDensity[lo], _logDensity[hi], f)),
            Lerp(_temperature[lo], _temperature[hi], f),
            Lerp(_speedOfSound[lo], _speedOfSound[hi], f),
            Lerp(_gamma[lo], _gamma[hi], f));
    }

    private AtmosphereSample Node(int i) =>
        new(Math.Exp(_logDensity[i]), _temperature[i], _speedOfSound[i], _gamma[i]);

    private static double Lerp(double a, double b, double f) => a + (b - a) * f;
}
