using System.Globalization;
using System.Text.Json;

namespace EarthStream.Driver.Core;

/// <summary>A scenario file that cannot be used; the message names the offending JSON path.</summary>
public sealed class ScenarioException(string message) : Exception(message);

/// <summary>
/// Reads scripts\scenarios.json. The file is also read by run-windowed.ps1 (Windows PowerShell 5.1
/// ConvertFrom-Json), so it must stay plain JSON: no comments, no trailing commas.
///
/// Shape:
/// <code>
/// { "defaults": { "body": "Earth", "altitudeReference": "terrain", "timing": { ... } },
///   "scenarios": [ { "name": "...", "description": "...", "body": "Earth", "save": null,
///                    "moveVehicle": false, "timing": { ... },
///                    "sun": { "elevationDeg": 35, "phase": "morning", "lat": .., "lon": ..,
///                             "toleranceDeg": 1, "overshootToleranceDeg": 2, "ifUnreachable": "noon" },
///                    "poses": [ { "name": "...", "lat": .., "lon": .., "alt": .., "heading": 0,
///                                 "pitch": -90, "altitudeReference": "terrain" } ] } ] }
/// </code>
/// Validation is strict on purpose: a typo should fail the run at boot with a clear message,
/// not produce a screenshot of the wrong place.
/// </summary>
public static class ScenarioLoader
{
    private static readonly JsonDocumentOptions Options = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
    };

    public static IReadOnlyList<Scenario> LoadAll(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, Options);
        }
        catch (JsonException ex)
        {
            throw new ScenarioException($"scenario file is not valid JSON: {ex.Message}");
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new ScenarioException("$: expected an object with 'defaults' and 'scenarios'");

            JsonElement defaults = Optional(root, "defaults", "$", JsonValueKind.Object);
            string defaultBody = GetString(defaults, "body", "$.defaults") ?? "Earth";
            AltitudeReference defaultRef = ParseAltitudeReference(
                GetString(defaults, "altitudeReference", "$.defaults"), "$.defaults.altitudeReference", AltitudeReference.Terrain);
            DriverTiming defaultTiming = ReadTiming(
                Optional(defaults, "timing", "$.defaults", JsonValueKind.Object), "$.defaults.timing", DriverTiming.Default);

            if (!root.TryGetProperty("scenarios", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
                throw new ScenarioException("$.scenarios: expected an array");

            var scenarios = new List<Scenario>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int index = 0;
            foreach (JsonElement item in list.EnumerateArray())
            {
                string path = $"$.scenarios[{index++}]";
                Scenario scenario = ReadScenario(item, path, defaultBody, defaultRef, defaultTiming);
                if (!names.Add(scenario.Name))
                    throw new ScenarioException($"{path}.name: duplicate scenario name '{scenario.Name}'");
                scenarios.Add(scenario);
            }
            return scenarios;
        }
    }

    /// <summary>The named scenario (case-insensitive), or an error listing the names that exist.</summary>
    public static Scenario Find(string json, string name)
    {
        IReadOnlyList<Scenario> all = LoadAll(json);
        foreach (Scenario s in all)
        {
            if (string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
                return s;
        }
        string known = string.Join(", ", all.Select(s => s.Name));
        throw new ScenarioException($"no scenario named '{name}' (known: {known})");
    }

    private static Scenario ReadScenario(
        JsonElement e, string path, string defaultBody, AltitudeReference defaultRef, DriverTiming defaultTiming)
    {
        if (e.ValueKind != JsonValueKind.Object)
            throw new ScenarioException($"{path}: expected an object");

        string name = RequireString(e, "name", path);
        if (!PoseMath.IsSafeName(name))
            throw new ScenarioException($"{path}.name: '{name}' must be letters, digits, '-' or '_' (it names folders)");

        string description = GetString(e, "description", path) ?? "";
        string body = GetString(e, "body", path) ?? defaultBody;
        string? save = GetString(e, "save", path);
        bool moveVehicle = GetBool(e, "moveVehicle", path) ?? false;
        DriverTiming timing = ReadTiming(Optional(e, "timing", path, JsonValueKind.Object), $"{path}.timing", defaultTiming);

        if (!e.TryGetProperty("poses", out JsonElement poseList) || poseList.ValueKind != JsonValueKind.Array)
            throw new ScenarioException($"{path}.poses: expected an array");

        var poses = new List<Pose>();
        var poseNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int i = 0;
        foreach (JsonElement p in poseList.EnumerateArray())
        {
            string posePath = $"{path}.poses[{i++}]";
            Pose pose = ReadPose(p, posePath, defaultRef);
            if (!poseNames.Add(pose.Name))
                throw new ScenarioException($"{posePath}.name: duplicate pose name '{pose.Name}'");
            poses.Add(pose);
        }
        FlightSpec? flight = null;
        JsonElement flightElement = Optional(e, "flight", path, JsonValueKind.Object);
        if (flightElement.ValueKind == JsonValueKind.Object)
            flight = ReadFlight(flightElement, $"{path}.flight", defaultRef, poseNames);

        if (poses.Count == 0 && flight == null)
            throw new ScenarioException($"{path}.poses: needs at least one pose (or a flight)");

        SunTarget? sun = null;
        JsonElement sunElement = Optional(e, "sun", path, JsonValueKind.Object);
        if (sunElement.ValueKind == JsonValueKind.Object)
        {
            Pose site = poses.Count > 0 ? poses[0]
                : new Pose("flight-start", flight!.Start.Latitude, flight.Start.Longitude, 1, 0, -90, AltitudeReference.Terrain);
            sun = ReadSun(sunElement, $"{path}.sun", site);
        }

        bool logOnDemand = GetBool(e, "logOnDemand", path) ?? false;
        return new Scenario(name, description, body, save, sun, moveVehicle, timing, poses, flight, logOnDemand);
    }

    private static FlightSpec ReadFlight(JsonElement e, string path, AltitudeReference defaultRef, HashSet<string> shotNames)
    {
        JsonElement start = Optional(e, "start", path, JsonValueKind.Object);
        if (start.ValueKind != JsonValueKind.Object)
            throw new ScenarioException($"{path}.start: required");
        string sp = $"{path}.start";
        double lat = RequireNumber(start, "lat", sp), lon = RequireNumber(start, "lon", sp), alt = RequireNumber(start, "altM", sp);
        if (lat is < -90 or > 90)
            throw new ScenarioException($"{sp}.lat: {lat} is outside -90..90");
        if (lon is < -180 or > 360)
            throw new ScenarioException($"{sp}.lon: {lon} is outside -180..360");
        if (alt is < 5 or > 2_000_000)
            throw new ScenarioException($"{sp}.altM: {alt} is outside 5..2000000");
        var flightStart = new FlightStart(lat, lon, alt,
            GetNumber(start, "east", sp) ?? 0, GetNumber(start, "north", sp) ?? 0, GetNumber(start, "up", sp) ?? 0);
        string? attitude = GetString(e, "attitude", path);
        if (attitude is not (null or "keep"))
            throw new ScenarioException($"{path}.attitude: only \"keep\" is supported");

        FlightCamera camera = new(FlightCameraMode.Follow, null);
        JsonElement cam = Optional(e, "camera", path, JsonValueKind.Object);
        if (cam.ValueKind == JsonValueKind.Object)
        {
            string mode = GetString(cam, "mode", $"{path}.camera") ?? "follow";
            camera = mode.ToLowerInvariant() switch
            {
                "follow" or "chase" => new FlightCamera(FlightCameraMode.Follow, null),
                "pose" => new FlightCamera(FlightCameraMode.Pose, ReadPose(
                    Optional(cam, "pose", $"{path}.camera", JsonValueKind.Object) is { ValueKind: JsonValueKind.Object } pe
                        ? pe : throw new ScenarioException($"{path}.camera.pose: required for mode \"pose\""),
                    $"{path}.camera.pose", defaultRef, defaultName: "observer")),
                _ => throw new ScenarioException($"{path}.camera.mode: '{mode}' is not 'pose' or 'follow'"),
            };
        }

        double trackHz = GetNumber(e, "trackHz", path) ?? 2;
        if (trackHz is <= 0 or > 60)
            throw new ScenarioException($"{path}.trackHz: {trackHz} is outside (0, 60]");
        JsonElement end = Optional(e, "endWhen", path, JsonValueKind.Object);
        double endAgl = GetNumber(end, "aglBelowM", $"{path}.endWhen") ?? 3;
        bool endLost = GetBool(end, "vehicleLost", $"{path}.endWhen") ?? true;
        if (!(endAgl > 0))
            throw new ScenarioException($"{path}.endWhen.aglBelowM: must be positive");
        double timeout = GetNumber(e, "timeoutSeconds", path) ?? 420;
        if (!(timeout > 0))
            throw new ScenarioException($"{path}.timeoutSeconds: must be positive");

        var shots = new List<FlightShot>();
        JsonElement list = Optional(e, "shots", path, JsonValueKind.Array);
        int i = 0;
        if (list.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement s in list.EnumerateArray())
            {
                string p = $"{path}.shots[{i++}]";
                string name = RequireString(s, "name", p);
                if (!PoseMath.IsSafeName(name))
                    throw new ScenarioException($"{p}.name: '{name}' must be letters, digits, '-' or '_' (it names files)");
                if (!shotNames.Add(name))
                    throw new ScenarioException($"{p}.name: duplicate shot name '{name}'");
                double? agl = GetNumber(s, "aglBelowM", p);
                bool after = GetBool(s, "afterImpact", p) ?? false;
                if ((agl != null) == after)
                    throw new ScenarioException($"{p}: give exactly one of aglBelowM or afterImpact");
                JsonElement rel = Optional(s, "relativePose", p, JsonValueKind.Object);
                if (after && rel.ValueKind != JsonValueKind.Object)
                    throw new ScenarioException($"{p}.relativePose: required after the impact");
                int? warm = GetInt(s, "warmFrames", p);
                if (warm is < 0 or > 600)
                    throw new ScenarioException($"{p}.warmFrames: {warm} is outside 0..600");
                double relAlt = GetNumber(rel, "alt", $"{p}.relativePose") ?? 120;
                double relPitch = GetNumber(rel, "pitch", $"{p}.relativePose") ?? -35;
                if (relPitch is < -90 or > 90 || !(relAlt >= 0.5))
                    throw new ScenarioException($"{p}.relativePose: pitch must be in -90..90 and alt at least 0.5 m");
                shots.Add(new FlightShot(name, agl, after, relAlt, GetNumber(rel, "heading", $"{p}.relativePose") ?? 0, relPitch, warm));
            }
        }
        return new FlightSpec(flightStart, camera, trackHz, endAgl, endLost, timeout, shots, ReadSpawn(e, path));
    }

    /// <summary>
    /// The optional "spawn" block: { "when": "ifNone" | "always" | "never", "vehicles": ["Gemini7:capsule", ...],
    /// "timeoutSeconds": 20 }. Absent keys take <see cref="VehicleSpawn.Default"/>.
    /// </summary>
    private static VehicleSpawn ReadSpawn(JsonElement flight, string flightPath)
    {
        VehicleSpawn fallback = VehicleSpawn.Default;
        JsonElement e = Optional(flight, "spawn", flightPath, JsonValueKind.Object);
        if (e.ValueKind != JsonValueKind.Object)
            return fallback;
        string path = $"{flightPath}.spawn";
        string? whenText = GetString(e, "when", path);
        SpawnWhen when = whenText?.ToLowerInvariant() switch
        {
            null => fallback.When,
            "ifnone" or "if-none" => SpawnWhen.IfNone,
            "always" => SpawnWhen.Always,
            "never" => SpawnWhen.Never,
            _ => throw new ScenarioException($"{path}.when: '{whenText}' is not 'ifNone', 'always' or 'never'"),
        };

        IReadOnlyList<SpawnCandidate> vehicles = fallback.Vehicles;
        JsonElement list = Optional(e, "vehicles", path, JsonValueKind.Array);
        if (list.ValueKind == JsonValueKind.Array)
        {
            var parsed = new List<SpawnCandidate>();
            int i = 0;
            foreach (JsonElement v in list.EnumerateArray())
            {
                string p = $"{path}.vehicles[{i++}]";
                if (v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(v.GetString()))
                    throw new ScenarioException($"{p}: expected a vehicle save name");
                parsed.Add(SpawnMath.ParseCandidate(v.GetString()!, p));
            }
            if (parsed.Count == 0 && when != SpawnWhen.Never)
                throw new ScenarioException($"{path}.vehicles: needs at least one vehicle unless when is 'never'");
            vehicles = parsed;
        }

        double timeout = GetNumber(e, "timeoutSeconds", path) ?? fallback.TimeoutSeconds;
        if (timeout is <= 0 or > 300)
            throw new ScenarioException($"{path}.timeoutSeconds: {timeout} is outside (0, 300]");
        return new VehicleSpawn(when, vehicles, timeout);
    }

    private static Pose ReadPose(JsonElement e, string path, AltitudeReference defaultRef, string? defaultName = null)
    {
        if (e.ValueKind != JsonValueKind.Object)
            throw new ScenarioException($"{path}: expected an object");

        string name = defaultName != null ? GetString(e, "name", path) ?? defaultName : RequireString(e, "name", path);
        if (!PoseMath.IsSafeName(name))
            throw new ScenarioException($"{path}.name: '{name}' must be letters, digits, '-' or '_' (it names files)");

        double lat = RequireNumber(e, "lat", path);
        double lon = RequireNumber(e, "lon", path);
        double alt = RequireNumber(e, "alt", path);
        double heading = GetNumber(e, "heading", path) ?? 0.0;
        double pitch = GetNumber(e, "pitch", path) ?? -90.0;
        AltitudeReference reference = ParseAltitudeReference(GetString(e, "altitudeReference", path), $"{path}.altitudeReference", defaultRef);

        if (lat is < -90 or > 90)
            throw new ScenarioException($"{path}.lat: {lat} is outside -90..90");
        if (lon is < -180 or > 360)
            throw new ScenarioException($"{path}.lon: {lon} is outside -180..360");
        if (pitch is < -90 or > 90)
            throw new ScenarioException($"{path}.pitch: {pitch} is outside -90..90");
        if (!(alt >= 0.5))
            throw new ScenarioException($"{path}.alt: {alt} m must be at least 0.5 m");

        string? command = GetString(e, "earthStream", path);
        if (command != null && string.IsNullOrWhiteSpace(command))
            throw new ScenarioException($"{path}.earthStream: must not be empty");
        double waitIdle = GetNumber(e, "waitOnDemandIdleSeconds", path) ?? 0;
        if (waitIdle is < 0 or > 1800)
            throw new ScenarioException($"{path}.waitOnDemandIdleSeconds: {waitIdle} is outside 0..1800");

        var pose = new Pose(name, lat, lon, alt, heading, pitch, reference, command?.Trim(), waitIdle, Map: GetBool(e, "map", path) ?? false, OrbitM: GetNumber(e, "orbit", path) ?? 0);
        if (pose.OrbitM is not (>= 0 and <= 500_000))
            throw new ScenarioException($"{path}.orbit: {pose.OrbitM} m is outside 0..500000");
        JsonElement sweep = Optional(e, "sweep", path, JsonValueKind.Object);
        return sweep.ValueKind == JsonValueKind.Object ? pose with { Sweep = ReadSweep(sweep, $"{path}.sweep", pose) } : pose;
    }

    /// <summary>Absent keys keep the start pose's value.</summary>
    private static Sweep ReadSweep(JsonElement e, string path, Pose start)
    {
        Pose to = start with
        {
            Latitude = GetNumber(e, "lat", path) ?? start.Latitude,
            Longitude = GetNumber(e, "lon", path) ?? start.Longitude,
            Altitude = GetNumber(e, "alt", path) ?? start.Altitude,
            Heading = GetNumber(e, "heading", path) ?? start.Heading,
            Pitch = GetNumber(e, "pitch", path) ?? start.Pitch,
            OrbitM = GetNumber(e, "orbit", path) ?? start.OrbitM,
            EarthStreamCommand = null,
        };
        if (to.Latitude is < -90 or > 90 || to.Longitude is < -540 or > 720 || to.Pitch is < -90 or > 90 || !(to.Altitude >= 0.5))
            throw new ScenarioException($"{path}: lat must be in -90..90, lon in -540..720, pitch in -90..90 and alt at least 0.5 m");
        double seconds = RequireNumber(e, "seconds", path);
        if (seconds is <= 0 or > 120)
            throw new ScenarioException($"{path}.seconds: {seconds} is outside (0, 120]");

        FrameBudget? budget = null;
        JsonElement b = Optional(e, "budget", path, JsonValueKind.Object);
        if (b.ValueKind == JsonValueKind.Object)
        {
            string bp = $"{path}.budget";
            budget = new FrameBudget(RequireNumber(b, "p50Ms", bp), RequireNumber(b, "p99Ms", bp), RequireNumber(b, "maxMs", bp));
            if (!(budget.P50Ms > 0) || !(budget.P99Ms >= budget.P50Ms) || !(budget.MaxMs >= budget.P99Ms))
                throw new ScenarioException($"{bp}: needs 0 < p50Ms <= p99Ms <= maxMs");
        }
        return new Sweep(to, seconds, budget);
    }

    private static SunTarget ReadSun(JsonElement e, string path, Pose firstPose)
    {
        double elevation = RequireNumber(e, "elevationDeg", path);
        if (elevation is < -18 or > 90)
            throw new ScenarioException($"{path}.elevationDeg: {elevation} is outside -18..90");

        string phaseText = GetString(e, "phase", path) ?? "morning";
        SunPhase phase = phaseText.ToLowerInvariant() switch
        {
            "morning" or "rising" => SunPhase.Morning,
            "afternoon" or "evening" or "setting" => SunPhase.Afternoon,
            _ => throw new ScenarioException($"{path}.phase: '{phaseText}' is not 'morning' or 'afternoon'"),
        };

        double tolerance = GetNumber(e, "toleranceDeg", path) ?? 1.0;
        double overshoot = GetNumber(e, "overshootToleranceDeg", path) ?? 2.0;
        double solarDay = GetNumber(e, "solarDaySeconds", path) ?? 86400.0;
        int iterations = GetInt(e, "maxIterations", path) ?? 3;
        if (!(tolerance > 0) || !(solarDay > 0) || iterations < 1)
            throw new ScenarioException($"{path}: toleranceDeg and solarDaySeconds must be positive, maxIterations at least 1");
        if (!(overshoot >= 0) || overshoot > 15)
            throw new ScenarioException($"{path}.overshootToleranceDeg: {overshoot} is outside 0..15");

        string fallbackText = GetString(e, "ifUnreachable", path) ?? "noon";
        SunFallback fallback = fallbackText.ToLowerInvariant() switch
        {
            "noon" => SunFallback.Noon,
            "keep" => SunFallback.Keep,
            _ => throw new ScenarioException($"{path}.ifUnreachable: '{fallbackText}' is not 'noon' or 'keep'"),
        };

        // The site defaults to the first pose: that is almost always where the light matters.
        double lat = GetNumber(e, "lat", path) ?? firstPose.Latitude;
        double lon = GetNumber(e, "lon", path) ?? firstPose.Longitude;
        return new SunTarget(elevation, phase, lat, lon, tolerance, solarDay, iterations, overshoot, fallback);
    }

    private static DriverTiming ReadTiming(JsonElement e, string path, DriverTiming fallback)
    {
        if (e.ValueKind != JsonValueKind.Object)
            return fallback;

        var t = fallback with
        {
            BootFrames = GetInt(e, "bootFrames", path) ?? fallback.BootFrames,
            HoldFrames = GetInt(e, "holdFrames", path) ?? fallback.HoldFrames,
            SettleFrames = GetInt(e, "settleFrames", path) ?? fallback.SettleFrames,
            WarmFrames = GetInt(e, "warmFrames", path) ?? fallback.WarmFrames,
            ScreenshotScale = GetInt(e, "screenshotScale", path) ?? fallback.ScreenshotScale,
            ScreenshotFlags = GetString(e, "screenshotFlags", path) ?? fallback.ScreenshotFlags,
            BootTimeoutSeconds = GetNumber(e, "bootTimeoutSeconds", path) ?? fallback.BootTimeoutSeconds,
            StepTimeoutSeconds = GetNumber(e, "stepTimeoutSeconds", path) ?? fallback.StepTimeoutSeconds,
            FileTimeoutSeconds = GetNumber(e, "fileTimeoutSeconds", path) ?? fallback.FileTimeoutSeconds,
            WarpTimeoutSeconds = GetNumber(e, "warpTimeoutSeconds", path) ?? fallback.WarpTimeoutSeconds,
        };

        if (t.BootFrames < 0 || t.HoldFrames < 1 || t.SettleFrames < 0)
            throw new ScenarioException($"{path}: bootFrames/settleFrames must be >= 0 and holdFrames >= 1");
        // The game clamps warm-up to 0-600 and scale to 1-8; reject rather than be silently clamped.
        if (t.WarmFrames is < 0 or > 600)
            throw new ScenarioException($"{path}.warmFrames: {t.WarmFrames} is outside 0..600");
        if (t.ScreenshotScale is < 1 or > 8)
            throw new ScenarioException($"{path}.screenshotScale: {t.ScreenshotScale} is outside 1..8");
        if (!(t.BootTimeoutSeconds > 0) || !(t.StepTimeoutSeconds > 0) || !(t.FileTimeoutSeconds > 0) || !(t.WarpTimeoutSeconds > 0))
            throw new ScenarioException($"{path}: every *TimeoutSeconds must be positive");
        PoseMath.BuildScreenshotFlags(t.ScreenshotFlags, t.WarmFrames); // throws on a bad flag list
        return t;
    }

    private static AltitudeReference ParseAltitudeReference(string? text, string path, AltitudeReference fallback)
    {
        if (text is null)
            return fallback;
        return text.ToLowerInvariant() switch
        {
            "terrain" or "agl" => AltitudeReference.Terrain,
            "datum" or "sealevel" => AltitudeReference.Datum,
            _ => throw new ScenarioException($"{path}: '{text}' is not 'terrain' or 'datum'"),
        };
    }

    private static JsonElement Optional(JsonElement parent, string name, string path, JsonValueKind kind)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
            return default;
        if (value.ValueKind != kind)
            throw new ScenarioException($"{path}.{name}: expected {kind}");
        return value;
    }

    private static string? GetString(JsonElement e, string name, string path)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out JsonElement v) || v.ValueKind == JsonValueKind.Null)
            return null;
        if (v.ValueKind != JsonValueKind.String)
            throw new ScenarioException($"{path}.{name}: expected a string");
        return v.GetString();
    }

    private static string RequireString(JsonElement e, string name, string path)
    {
        string? s = GetString(e, name, path);
        if (string.IsNullOrWhiteSpace(s))
            throw new ScenarioException($"{path}.{name}: required");
        return s;
    }

    private static double? GetNumber(JsonElement e, string name, string path)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out JsonElement v) || v.ValueKind == JsonValueKind.Null)
            return null;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out double d) || !double.IsFinite(d))
            throw new ScenarioException($"{path}.{name}: expected a number");
        return d;
    }

    private static double RequireNumber(JsonElement e, string name, string path)
        => GetNumber(e, name, path) ?? throw new ScenarioException($"{path}.{name}: required");

    private static int? GetInt(JsonElement e, string name, string path)
    {
        double? d = GetNumber(e, name, path);
        if (d is null)
            return null;
        if (d.Value != Math.Floor(d.Value) || d.Value is < int.MinValue or > int.MaxValue)
            throw new ScenarioException($"{path}.{name}: expected a whole number, got {d.Value.ToString(CultureInfo.InvariantCulture)}");
        return (int)d.Value;
    }

    private static bool? GetBool(JsonElement e, string name, string path)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out JsonElement v) || v.ValueKind == JsonValueKind.Null)
            return null;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ScenarioException($"{path}.{name}: expected true or false"),
        };
    }
}
