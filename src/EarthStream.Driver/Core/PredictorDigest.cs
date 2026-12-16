using System.Globalization;
using System.Text.Json;

namespace EarthStream.Driver.Core;

/// <summary>
/// Reads the EarthStream predictor's telemetry lines (research 07 §6: snap, plan, res, frame, nadir, impact) as the
/// flight goes, keeps the latest of each and returns the few lines worth putting in the driver log (the first record
/// of each kind, verdict and outcome changes, the impact). The summary line goes into the periodic flight status, so
/// a failed run can be read from the driver log alone without the analyser.
/// </summary>
public sealed class PredictorDigest
{
    /// <summary>Verdict changes logged before the digest goes quiet about them (they can flip every snapshot).</summary>
    public const int MaxVerdictLines = 40;

    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private int _verdictLines;
    private string? _lastSnapVerdict;
    private string? _lastPlanOutcome;

    public int Lines { get; private set; }
    public int BadLines { get; private set; }
    public int ResidencyUp { get; private set; }
    public int ResidencyEvicted { get; private set; }
    public int ResidencyUpPlanned { get; private set; }

    public SnapRecord? LastSnap { get; private set; }
    public PlanRecord? LastPlan { get; private set; }
    public PlanRecord? FirstPlan { get; private set; }
    public FrameRecord? LastFrame { get; private set; }
    public string? LastNadirClass { get; private set; }
    public string? ImpactLine { get; private set; }

    public IReadOnlyDictionary<string, int> Counts => _counts;

    public sealed record SnapRecord(double Sim, string Vehicle, double Mass, double Q, string Verdict, double CdA, bool Measured, double SimSpeed);

    public sealed record PlanRecord(double Sim, int Seq, string Outcome, double ImpactLat, double ImpactLon, double ImpactTime, double EllipseA,
        double EllipseB, bool LowConf, int Pages, int LandingPages, int LandingResident, double CdA, int Accepted, string Verdict, double Alt,
        double Speed, double ComputeMs);

    public sealed record FrameRecord(double Sim, int Wanted, int OverCapacity, int Deferred, int Outstanding, int PrefetchOutstanding, int CameraBudget,
        int Floor, double TickMs, int NadirLevel);

    /// <summary>Takes new telemetry lines; returns the ones to log now (already formatted).</summary>
    public List<string> Add(IEnumerable<string> lines)
    {
        var notable = new List<string>();
        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            Lines++;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(line);
                Take(doc.RootElement, line, notable);
            }
            catch (JsonException)
            {
                if (BadLines++ == 0)
                    notable.Add($"predictor telemetry: unreadable line (logged once): {Clip(line)}");
            }
        }
        return notable;
    }

    private void Take(JsonElement e, string raw, List<string> notable)
    {
        string kind = Str(e, "event") ?? "?";
        _counts.TryGetValue(kind, out int seen);
        _counts[kind] = seen + 1;
        bool first = seen == 0;
        switch (kind)
        {
            case "session":
                notable.Add($"predictor telemetry: session started {Str(e, "wall")}");
                break;
            case "snap":
            {
                var s = new SnapRecord(Num(e, "sim"), Str(e, "vehicle") ?? "", Num(e, "mass"), Num(e, "q"), Str(e, "verdict") ?? "",
                    Num(e, "cda"), Bool(e, "measured"), Num(e, "sim_speed"));
                LastSnap = s;
                if (first)
                    notable.Add(Invariant($"predictor: first snapshot at sim {s.Sim:F1} s, vehicle '{s.Vehicle}', mass {s.Mass:F0} kg, verdict {s.Verdict}"));
                if (s.Verdict != _lastSnapVerdict)
                {
                    if (!first && _verdictLines < MaxVerdictLines)
                        notable.Add(Invariant($"predictor: accelerometer verdict {_lastSnapVerdict} -> {s.Verdict} at sim {s.Sim:F1} s (q {s.Q:F0} Pa, CdA {s.CdA:F2} m2{(s.Measured ? " measured" : " guess")})"));
                    else if (!first && _verdictLines == MaxVerdictLines)
                        notable.Add("predictor: further verdict changes are not logged");
                    if (!first)
                        _verdictLines++;
                    _lastSnapVerdict = s.Verdict;
                }
                break;
            }
            case "plan":
            {
                var p = new PlanRecord(Num(e, "sim"), (int)Num(e, "seq", -1), Str(e, "outcome") ?? "", Num(e, "impact_lat"), Num(e, "impact_lon"),
                    Num(e, "impact_time"), Num(e, "ellipse_a"), Num(e, "ellipse_b"), Bool(e, "low_conf"), (int)Num(e, "pages", 0),
                    (int)Num(e, "landing_pages", 0), (int)Num(e, "landing_resident", 0), Num(e, "cda"), (int)Num(e, "accepted", 0),
                    Str(e, "verdict") ?? "", Num(e, "alt"), Num(e, "speed"), Num(e, "compute_ms"));
                LastPlan = p;
                FirstPlan ??= p;
                if (first)
                    notable.Add("predictor: first plan: " + Describe(p));
                else if (p.Outcome != _lastPlanOutcome)
                    notable.Add($"predictor: plan outcome {_lastPlanOutcome} -> {p.Outcome}: {Describe(p)}");
                _lastPlanOutcome = p.Outcome;
                break;
            }
            case "frame":
                LastFrame = new FrameRecord(Num(e, "sim"), (int)Num(e, "wanted", 0), (int)Num(e, "over_capacity", 0), (int)Num(e, "deferred", 0),
                    (int)Num(e, "outstanding", 0), (int)Num(e, "prefetch_outstanding", 0), (int)Num(e, "camera_budget", 0), (int)Num(e, "floor", 0),
                    Num(e, "tick_ms"), (int)Num(e, "nadir_level", -1));
                if (first)
                    notable.Add("predictor: first frame record: " + Describe(LastFrame));
                break;
            case "res":
                if (Str(e, "ev") == "up")
                {
                    ResidencyUp++;
                    if (Bool(e, "planned"))
                        ResidencyUpPlanned++;
                }
                else
                {
                    ResidencyEvicted++;
                }
                if (first)
                    notable.Add($"predictor: first residency event: {Clip(raw)}");
                break;
            case "nadir":
                LastNadirClass = Str(e, "class") ?? Str(e, "kind");
                if (first)
                    notable.Add($"predictor: first nadir record: {Clip(raw)}");
                break;
            case "impact":
                ImpactLine = raw;
                notable.Add($"predictor: impact record: {Clip(raw, 600)}");
                break;
            default:
                if (first)
                    notable.Add($"predictor telemetry: first '{kind}' record: {Clip(raw)}");
                break;
        }
    }

    /// <summary>One line for the periodic flight status; <paramref name="simNow"/> turns the impact time into T-minus.</summary>
    public string Summary(double simNow)
    {
        if (Lines == 0)
            return "no telemetry lines yet";
        var parts = new List<string>
        {
            Invariant($"{_counts.GetValueOrDefault("snap")} snap, {_counts.GetValueOrDefault("plan")} plan, {_counts.GetValueOrDefault("frame")} frame, res up {ResidencyUp} ({ResidencyUpPlanned} planned) / ev {ResidencyEvicted}"),
        };
        if (LastSnap is { } s)
            parts.Add(Invariant($"snap {simNow - s.Sim:F1} s ago: verdict {s.Verdict}, q {s.Q:F0} Pa, CdA {s.CdA:F2} m2 {(s.Measured ? "measured" : "guess")}, x{s.SimSpeed:G3}"));
        if (LastPlan is { } p)
            parts.Add(Invariant($"plan {simNow - p.Sim:F1} s ago: ") + Describe(p, simNow));
        if (LastFrame is { } f)
            parts.Add("frame: " + Describe(f));
        if (LastNadirClass is { } n)
            parts.Add($"nadir {n}");
        return string.Join("; ", parts);
    }

    /// <summary>The last plan's impact point against where the vehicle actually came down, in km (NaN without a plan).</summary>
    public double LastPlanErrorKm(double latitude, double longitude)
        => LastPlan is { } p ? SpawnMath.GreatCircleKm(p.ImpactLat, p.ImpactLon, latitude, longitude) : double.NaN;

    private static string Describe(PlanRecord p, double? simNow = null)
    {
        double toGo = p.ImpactTime - (simNow ?? p.Sim);
        string t = toGo >= 0 ? Invariant($"T-{toGo:F1} s") : Invariant($"T+{-toGo:F1} s");
        return Invariant(
            $"#{p.Seq} {p.Outcome}, impact {p.ImpactLat:F5},{p.ImpactLon:F5} {t}, ellipse {p.EllipseA:F0}x{p.EllipseB:F0} m{(p.LowConf ? " LOW-CONF" : "")}, {p.Pages} pages, landing {p.LandingResident}/{p.LandingPages} resident, CdA {p.CdA:F2} m2 ({p.Accepted} accepted, {p.Verdict}), alt {p.Alt:F0} m, v {p.Speed:F0} m/s, {p.ComputeMs:F1} ms");
    }

    private static string Describe(FrameRecord f) => Invariant(
        $"wanted {f.Wanted}, over-capacity {f.OverCapacity}, deferred {f.Deferred}, outstanding {f.Outstanding} (prefetch {f.PrefetchOutstanding}), camera budget {f.CameraBudget}, floor {f.Floor}, tick {f.TickMs:F2} ms, nadir L{f.NadirLevel}");

    private static string? Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double Num(JsonElement e, string name, double fallback = double.NaN)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)
            ? d : fallback;

    private static bool Bool(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.True;

    private static string Clip(string text, int max = 300) => text.Length <= max ? text : text[..max] + "...";

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
