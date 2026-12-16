using System.Globalization;

namespace EarthStream.Driver.Core;

/// <summary>Pure helpers for the flight's own vehicle: candidate names, the capsule trim, ids and launch checks.</summary>
public static class SpawnMath
{
    /// <summary>The id the driver gives a vehicle it creates (a suffix is added if the name is taken).</summary>
    public const string VehicleIdBase = "EarthStreamDrop";

    /// <summary>
    /// The capsule trim keeps a child of the root only when its whole subtree has at most this many parts. The stock
    /// Gemini7 root has three children: the IVA (1 part), the nose tank with the parachute bay and docking port
    /// (3 parts) and the service module carrying the launcher (157 parts).
    /// </summary>
    public const int MaxCapsuleChildParts = 8;

    /// <summary>Parses "Gemini7" or "Gemini7:capsule" (or ":full").</summary>
    public static SpawnCandidate ParseCandidate(string text, string path)
    {
        string[] parts = text.Split(':');
        string save = parts[0].Trim();
        if (save.Length == 0 || parts.Length > 2 || save.IndexOfAny(['/', '\\']) >= 0 || save.Contains(".."))
            throw new ScenarioException($"{path}: '{text}' is not a vehicle save name, optionally with ':capsule' or ':full'");
        SpawnTrim trim = parts.Length == 1 ? SpawnTrim.Full : parts[1].Trim().ToLowerInvariant() switch
        {
            "full" => SpawnTrim.Full,
            "capsule" => SpawnTrim.Capsule,
            _ => throw new ScenarioException($"{path}: trim '{parts[1]}' is not 'capsule' or 'full'"),
        };
        return new SpawnCandidate(save, trim);
    }

    /// <summary>Which children of the root the capsule trim keeps, given each child's subtree part count.</summary>
    public static bool[] KeepForCapsule(IReadOnlyList<int> childSubtreeParts)
    {
        var keep = new bool[childSubtreeParts.Count];
        for (int i = 0; i < keep.Length; i++)
            keep[i] = childSubtreeParts[i] <= MaxCapsuleChildParts;
        return keep;
    }

    /// <summary>The first of "EarthStreamDrop", "EarthStreamDrop_1", ... that is not taken.</summary>
    public static string UniqueId(Func<string, bool> taken, string baseId = VehicleIdBase)
    {
        if (!taken(baseId))
            return baseId;
        for (int n = 1; n < 1000; n++)
        {
            string id = string.Create(CultureInfo.InvariantCulture, $"{baseId}_{n}");
            if (!taken(id))
                return id;
        }
        return string.Create(CultureInfo.InvariantCulture, $"{baseId}_{Guid.NewGuid():N}");
    }

    /// <summary>
    /// How far the vehicle may be from the requested start altitude once the teleport should have taken effect. Free
    /// fall from rest covers well under a metre in the hold; a vehicle still on the pad or in orbit is kilometres off.
    /// </summary>
    public static double LaunchToleranceM(double startAltitudeM) => Math.Max(1000.0, 0.05 * startAltitudeM);

    /// <summary>Great-circle distance in km on a sphere (Earth's mean radius by default).</summary>
    public static double GreatCircleKm(double lat1, double lon1, double lat2, double lon2, double radiusKm = 6371.0)
    {
        if (!double.IsFinite(lat1) || !double.IsFinite(lon1) || !double.IsFinite(lat2) || !double.IsFinite(lon2))
            return double.NaN;
        const double Rad = Math.PI / 180.0;
        double dLat = (lat2 - lat1) * Rad, dLon = (lon2 - lon1) * Rad;
        double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
            + Math.Cos(lat1 * Rad) * Math.Cos(lat2 * Rad) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * radiusKm * Math.Asin(Math.Min(1.0, Math.Sqrt(a)));
    }
}
