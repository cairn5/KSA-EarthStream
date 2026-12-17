using System.Globalization;
using Brutal.Numerics;
using EarthStream.Driver.Core;
using KSA;

namespace EarthStream.Driver.Game;

/// <summary>
/// Loads saves one after another in one game and logs how every craft at rest on the body stands on the ground: at once
/// after the load and when its time is up. Runs instead of the scenario when EARTHSTREAM_SAVE_TOUR is set, for example
/// "load yrm 20;look 28.608 -80.604 3000 90;load boostback 15;move 28.6 -80.65 20;save tour_real 5;load tour_real 15".
/// "spawn Gemini7:capsule 28.6 -80.65 500 10" makes a craft, "move" puts it on the ground as the game does. "look lat lon alt
/// heading pitch s" holds the camera there (altitude over the ground it first finds) until "free s"; "shot s" takes a picture;
/// "mod offline:true s" is a command to EarthStream; "morning lat lon s" warps on to nine in the morning there.
/// </summary>
internal sealed class SaveTour(string script, KsaGameHost host)
{
    private const string BodyId = "Earth";
    private const double BootSeconds = 25;
    private readonly string[][] _steps = script.Split(';', StringSplitOptions.RemoveEmptyEntries)
        .Select(s => s.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray();
    private int _next;
    private double _since;
    private double _until;
    private bool _checked;
    private (Pose Pose, double Altitude)? _look;
    private double _first = double.NaN;

    public bool IsDone { get; private set; }

    public void Tick(double now)
    {
        if (double.IsNaN(_first))
        {
            if (!host.IsGameReady(BodyId))
                return;
            _first = now;
            _until = now + BootSeconds;
        }
        if (_look is { } look)
            host.ApplyPose(BodyId, look.Pose, look.Altitude, first: false, moveVehicle: false);
        if (_next > 0 && !_checked && now > _since + 1)
        {
            _checked = true;
            Report("start");
        }
        if (now < _until)
            return;
        if (_next > 0)
            Report("end");
        if (_next == _steps.Length)
        {
            IsDone = true;
            host.WriteResult(new DriverResult { Scenario = "save-tour", Status = "ok", Step = "done" });
            host.RequestExit(0);
            return;
        }
        string[] step = _steps[_next++];
        KsaGameHost.Write(DriverLogLevel.Info, $"tour: {string.Join(' ', step)}");
        double N(int i) => double.Parse(step[i], CultureInfo.InvariantCulture);
        switch (step[0])
        {
            case "load": host.LoadSave(step[1].Replace('~', ' ')); break;   // ~ for a space in the name
            case "save": UncompressedSave.Make(step[1]); break;
            case "look" when step.Length > 5:
                var pose = new Pose("tour", N(1), N(2), N(3), N(4), N(5), AltitudeReference.Terrain);
                _look = (pose, host.ResolveAltitude(BodyId, pose).DatumAltitudeM);
                host.ApplyPose(BodyId, pose, _look.Value.Altitude, first: true, moveVehicle: false);
                break;
            case "free": _look = null; host.FollowVehicle(); break;
            case "spawn":
                string[] craft = step[1].Split(':');
                KsaGameHost.Write(DriverLogLevel.Info, "tour: " + host.SpawnVehicle(BodyId, new FlightStart(N(2), N(3), N(4), 0, 0, 0),
                    new SpawnCandidate(craft[0], craft.Length > 1 ? SpawnTrim.Capsule : SpawnTrim.Full)).Detail);
                break;
            case "shot": host.RequestScreenshot(PoseMath.ScreenshotCommand(1, PoseMath.BuildScreenshotFlags("", 8))); break;
            case "morning": // nine o'clock by the sun, before any craft is made
            case "night": // ten in the evening
                double hour = SunMath.HourAngleRad(host.GetSunGeometry(BodyId, N(1), N(2))!.Value) / Math.Tau;
                host.WarpForward(((((step[0] == "night" ? 0.417 : -0.125) - hour) % 1 + 1) % 1) * 86400);
                break;
            case "mod": KsaGameHost.Write(DriverLogLevel.Info, $"tour: {host.EarthStreamCommand(step[1])}"); break;
            case "look": new CameraPose(N(1), N(2), N(3), 0, -80).Apply(Body(), freeCamera: true); break;
            case "move": Program.ControlledVehicle?.TeleportToLocation(Body(), N(1), N(2)); break;
            default: throw new FormatException($"unknown tour step '{step[0]}'");
        }
        _since = now;
        _until = now + N(step.Length - 1);
        _checked = false;
    }

    private static Celestial Body()
    {
        foreach (Celestial c in Universe.CurrentSystem!.All.OfType<Celestial>())
            if (c.Id == BodyId)
                return c;
        throw new InvalidOperationException($"no body '{BodyId}'");
    }

    /// <summary>Every craft within 3 km of any body's ground: its height, and how far its box's lowest corner clears the ground.</summary>
    private static void Report(string when)
    {
        foreach (Vehicle v in Universe.CurrentSystem!.All.OfType<Vehicle>())
        {
            if (v.Parent is not Celestial body)
                continue;
            v.GetPhysicsStates().GetStatesCcf(out double3 p, out double3 velocity, out doubleQuat body2Ccf);
            double ground = body.GetTerrainHeightFromDirCcf(p.Normalized());
            double up = p.Length() - body.MeanRadius;
            if (!(up - ground < 3000))
                continue;
            (double3 min, double3 max) = v.Parts.ComputeBoundingBoxAsmb();
            double gap = double.PositiveInfinity;
            for (int c = 0; c < 8; c++)
            {
                var corner = new float3((float)((c & 1) == 0 ? min.X : max.X), (float)((c & 2) == 0 ? min.Y : max.Y), (float)((c & 4) == 0 ? min.Z : max.Z));
                double3 q = p + double3.Unpack(v.PosAsmbToBody(corner)).Transform(body2Ccf);
                gap = Math.Min(gap, q.Length() - body.MeanRadius - body.GetTerrainHeightFromDirCcf(q.Normalized()));
            }
            KsaGameHost.Write(DriverLogLevel.Info, string.Create(CultureInfo.InvariantCulture,
                $"tour {when}: {v.Id} on {body.Id} {v.Situation} at ({p.X:F1} {p.Y:F1} {p.Z:F1}) centre {up:F2} m, ground {ground:F2} m, lowest {gap:F2} m, speed {velocity.Length():F2} m/s"));
        }
    }
}
