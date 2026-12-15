using System.Globalization;
using System.Text.Json;

namespace EarthStream.Driver.Core;

/// <summary>Turns a sweep's frame times and EarthStream's capture into a report, and checks it against the budget.</summary>
public static class SweepSummary
{
    public const double HitchMs = 25.0;

    public static SweepReport Build(IReadOnlyList<double> frameMs, double seconds, string? probeJson, FrameBudget? budget)
    {
        double[] sorted = [.. frameMs.Order()];
        double p50 = PoseMath.Percentile(sorted, 0.5);
        var report = new SweepReport
        {
            Seconds = seconds,
            Frames = sorted.Length,
            FrameP50Ms = p50,
            FrameP99Ms = PoseMath.Percentile(sorted, 0.99),
            FrameMaxMs = sorted.Length == 0 ? 0 : sorted[^1],
            Hitches = sorted.Count(ms => ms > HitchMs && ms > 2 * p50),
            EarthStream = Parse(probeJson),
        };
        if (budget != null)
            report.OverBudget = Check(report.EarthStream, budget);
        return report;
    }

    private static JsonElement? Parse(string? json)
    {
        if (json == null) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A budget that could not be measured counts as exceeded, so a broken probe cannot pass the gate.</summary>
    private static List<string> Check(JsonElement? probe, FrameBudget budget)
    {
        var over = new List<string>();
        if (probe is not { ValueKind: JsonValueKind.Object } p || !p.TryGetProperty("frames", out JsonElement n) || n.GetInt32() == 0)
        {
            over.Add("EarthStream's frame time was not measured");
            return over;
        }
        Limit("ownP50Ms", budget.P50Ms);
        Limit("ownP99Ms", budget.P99Ms);
        Limit("ownMaxMs", budget.MaxMs);
        return over;

        void Limit(string name, double limit)
        {
            if (!p.TryGetProperty(name, out JsonElement v))
                over.Add($"{name} missing");
            else if (v.GetDouble() > limit)
                over.Add(string.Create(CultureInfo.InvariantCulture, $"{name} {v.GetDouble():0.00} > {limit:0.##}"));
        }
    }
}
