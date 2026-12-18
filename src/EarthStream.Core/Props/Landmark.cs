using EarthStream.Core.Buildings;

namespace EarthStream.Core.Props;

public enum LandmarkKind { Pylon, PowerPole, WindTurbine, LatticeMast, Monopole, LightningTower, LightMast, WaterTower, Floodlight }

/// <summary>A mapped tall thing that is not a building.</summary>
/// <param name="HeightM">To its top; of a wind turbine, its hub.</param>
/// <param name="WidthM">Rotor diameter of a wind turbine, tank diameter of a water tower; else 0.</param>
/// <param name="Heading">Radians anticlockwise from east: the way a power line runs, or a rotor or floodlight faces.</param>
public readonly record struct Landmark(LandmarkKind Kind, LatLon At, double HeightM, double WidthM, double Heading, uint Seed)
{
    /// <summary>From the ground to the highest point.</summary>
    public double TopM => Kind == LandmarkKind.WindTurbine ? HeightM + WidthM / 2 : HeightM;

    /// <summary>Drawn from far off; the others are too thin to show there.</summary>
    public bool Far => TopM >= 60;

    /// <summary>
    /// The map has many of these as a building too, which would stand there as a solid block (the lightning towers of LC-39B,
    /// 180 m high). Whether <paramref name="b"/> is this very thing: then it is not drawn, and its height is the landmark's.
    /// </summary>
    public bool Is(CityBuilding b)
    {
        bool mast = Kind is LandmarkKind.LatticeMast or LandmarkKind.Monopole;
        if (!(mast || Kind is LandmarkKind.LightningTower or LandmarkKind.WaterTower) || b.AreaM2 > 2000) return false;
        // A mast on the roof of a house is not the house.
        if (mast && b.HeightM < Math.Max(25, 2 * Math.Sqrt(b.AreaM2))) return false;
        double east = 111_000 * Math.Cos(At.Lat * Math.PI / 180), dx = (b.Centre.Lon - At.Lon) * east, dy = (b.Centre.Lat - At.Lat) * 111_000;
        if (dx * dx + dy * dy < 36) return true;
        if (dx * dx + dy * dy > 10_000) return false;
        return Holds(b.Rings[0], At, east);
    }

    /// <summary>Apart from <see cref="Is"/>: what a lambda captures is made on every call of its method, and that one is asked for each building of a city.</summary>
    private static bool Holds(IReadOnlyList<LatLon> ring, LatLon at, double east)
    {
        (double X, double Y)[] flat = [.. ring.Select(p => ((p.Lon - at.Lon) * east, (p.Lat - at.Lat) * 111_000))];
        return ParkingLayout.Crossed(flat, 0, 0);
    }

    /// <summary>The buildings that are none of <paramref name="landmarks"/>.</summary>
    public static List<CityBuilding> Without(IReadOnlyList<CityBuilding> buildings, IReadOnlyList<Landmark> landmarks)
    {
        var left = new List<CityBuilding>(buildings.Count);
        foreach (CityBuilding b in buildings)
        {
            bool drawn = false;
            for (int i = 0; i < landmarks.Count && !drawn; i++) drawn = landmarks[i].Is(b);
            if (!drawn) left.Add(b);
        }
        return left;
    }

    /// <summary>With the height of the building it is, if the map has that: a height the mod made up is never this much.</summary>
    public Landmark With(IReadOnlyList<CityBuilding> buildings)
    {
        foreach (var b in buildings)
            if (b.HeightM >= 20 && Is(b)) return this with { HeightM = b.HeightM };
        return this;
    }
}

/// <summary>
/// Plain shapes for landmarks, in the city texture. They are seen from the air at a kilometre and more, so only what makes
/// their outline is there. Far: a fraction of the triangles, and nothing thinner than a pixel would hold still at.
/// </summary>
public static class LandmarkMesh
{
    // Roof colour cells.
    private const int Steel = 5, White = 30, Dark = 1, Wood = 17;
    private const double BeaconM = 1.4, FarBeaconM = 3;

    /// <param name="foot">Where it stands: up, east, north in the block's frame.</param>
    public static void Add(List<MeshVertex> vertices, List<uint> indices, in Landmark l, Vec3d foot, bool far)
    {
        var mesh = new SolidWriter(vertices, indices);
        double h = l.HeightM, c = Math.Cos(l.Heading), s = Math.Sin(l.Heading);
        // Up; along and across its heading.
        Vec3d At(double up, double along, double across) => new(foot.X + up, foot.Y + along * c - across * s, foot.Z + along * s + across * c);
        const double sunk = 1.5; // slopes
        switch (l.Kind)
        {
            case LandmarkKind.Pylon:
            {
                double waist = 0.58 * h, half = 0.085 * h, neck = 0.028 * h;
                if (far) Mast(h, 0.05 * h, 0.03 * h);
                else
                {
                    Lattice(-sunk, waist, half, neck, 0.32, 3);
                    Lattice(waist, h, neck, 0.012 * h, 0.25, 3);
                }
                foreach (var (up, reach) in new[] { (0.66 * h, 0.17 * h), (0.79 * h, 0.145 * h), (0.92 * h, 0.12 * h) })
                    for (int side = -1; side <= 1; side += 2)
                    {
                        mesh.Beam(At(up, 0, 0), At(up, 0, side * reach), far ? 1.2 : 0.9, far ? 0.6 : 0.25, Steel);
                        if (!far) mesh.Beam(At(up + 0.045 * h, 0, 0), At(up, 0, side * reach), 0.22, 0.18, Steel);
                    }
                break;
            }
            case LandmarkKind.PowerPole:
            {
                int cell = l.Seed % 2 == 0 ? Wood : Steel;
                mesh.Beam(At(-sunk, 0, 0), At(h, 0, 0), 0.7, 0.4, cell, far ? 3 : 6);
                foreach (double up in new[] { 0.76 * h, 0.9 * h }) mesh.Beam(At(up, 0, -0.11 * h), At(up, 0, 0.11 * h), 0.3, 0.3, cell);
                break;
            }
            case LandmarkKind.WindTurbine:
            {
                double r = l.WidthM / 2, t = 0.022 * h + 0.4;
                mesh.Round(foot, [(t, -sunk), (0.55 * t, h)], White, far ? 5 : 10);
                // The housing lies along the heading, the rotor in front of it.
                double box = Math.Max(1.2, 0.045 * r), front = box * 1.6;
                mesh.Tube(At(h + box * 0.3, -front * 1.6, 0), At(h + box * 0.3, front, 0), At(box * 1.2, 0, 0) - At(0, 0, 0), At(0, 0, -box) - At(0, 0, 0),
                    At(box * 1.2, 0, 0) - At(0, 0, 0), At(0, 0, -box) - At(0, 0, 0), White, 4);
                Vec3d hub = At(h + box * 0.3, front * 1.15, 0), ahead = At(0, 1, 0) - At(0, 0, 0);
                double turn = l.Seed % 360 * Math.PI / 180;
                for (int blade = 0; blade < 3; blade++)
                {
                    double a = turn + blade * 2 * Math.PI / 3;
                    Vec3d outward = At(Math.Cos(a), 0, Math.Sin(a)) - At(0, 0, 0), chord = Vec3d.Cross(outward, ahead);
                    double root = Math.Max(0.5, 0.032 * r), thick = Math.Max(0.15, 0.012 * r);
                    // Widest a fifth of the way out, then down to a narrow tip.
                    Vec3d belly = hub + outward * (0.2 * r);
                    if (far) mesh.Tube(hub, hub + outward * r, ahead * -thick, chord * -root, ahead * (-0.3 * thick), chord * (-0.3 * root), White, 4);
                    else
                    {
                        mesh.Tube(hub, belly, ahead * -thick, chord * (-0.6 * root), ahead * -thick, chord * (-1.5 * root), White, 4);
                        mesh.Tube(belly, hub + outward * r, ahead * -thick, chord * (-1.5 * root), ahead * (-0.2 * thick), chord * (-0.3 * root), White, 4);
                    }
                }
                mesh.Beacon(At(h + box * 1.2, -front * 0.8, 0), far ? FarBeaconM : BeaconM);
                break;
            }
            case LandmarkKind.LatticeMast:
            case LandmarkKind.LightningTower:
            {
                bool rod = l.Kind == LandmarkKind.LightningTower;
                double top = rod ? 0.85 * h : h, half = rod ? 0.045 * h : 0.04 * h;
                if (far) Mast(top, 0.035 * h, 0.02 * h);
                else Lattice(-sunk, top, half, rod ? 0.012 * h : 0.5, Math.Max(0.3, 0.0055 * h), 6);
                if (rod) mesh.Beam(At(top, 0, 0), At(h, 0, 0), far ? 0.016 * h : 0.9, far ? 0.01 * h : 0.5, White, far ? 3 : 6);
                break;
            }
            case LandmarkKind.Monopole:
                mesh.Beam(At(-sunk, 0, 0), At(h, 0, 0), 1.3, 0.6, Steel, far ? 4 : 8);
                // Antennas round the top.
                mesh.Round(foot + new Vec3d(h - 3, 0, 0), [(1.5, 0), (1.5, 2.4), (0.2, 2.4)], White, far ? 3 : 6);
                break;
            case LandmarkKind.LightMast:
                mesh.Beam(At(-sunk, 0, 0), At(h, 0, 0), 0.6, 0.35, Steel, far ? 3 : 6);
                mesh.Tube(At(h - 0.9, 0, 0), At(h + 0.3, 0, 0), At(0, 1.9, 0) - At(0, 0, 0), At(0, 0, 1.9) - At(0, 0, 0), At(0, 1.9, 0) - At(0, 0, 0), At(0, 0, 1.9) - At(0, 0, 0), Dark, 4);
                break;
            case LandmarkKind.Floodlight:
            {
                // Two rows of lamps on a frame, facing the pad and tilted up a little.
                mesh.Beam(At(-sunk, 0, 0), At(h, 0, 0), 0.9, 0.5, Steel, far ? 4 : 10);
                foreach (double up in new[] { h - 1.6, h - 0.1 })
                {
                    mesh.Beam(At(up, 0.2, -2.6), At(up, 0.2, 2.6), 0.2, 0.2, Steel, 4);
                    for (int i = 0; i < 4; i++)
                    {
                        double side = -2.1 + 1.4 * i;
                        Vec3d deep = At(0.08, 0.5, 0) - At(0, 0, 0), wide = At(0, 0, 0.55) - At(0, 0, 0), tall = Vec3d.Cross(deep.Normalized(), wide.Normalized()) * 0.5;
                        Vec3d back = At(up, 0.3, side), front = back + deep;
                        mesh.Tube(back, front, wide, tall, wide, tall, Steel, 4);
                        mesh.Face(front - wide - tall, front + wide - tall, front + wide + tall, front - wide + tall, White);
                    }
                }
                break;
            }
            case LandmarkKind.WaterTower:
            {
                if (h >= 60)
                {
                    LaunchPadTower();
                    break;
                }
                double r = l.WidthM / 2, tank = Math.Min(1.5 * r, 0.45 * h), low = h - tank, stem = Math.Max(1.2, 0.22 * r);
                // A flared foot and a stem, then the tank: an egg on its side, in even steps round it.
                var outline = new List<(double, double)> { (stem * 1.8, -sunk), (stem * 1.3, 0.06 * h), (stem, 0.15 * h), (stem, low), (stem, low) };
                int steps = far ? 6 : 14;
                double start = Math.Asin(Math.Min(0.95, stem / r));
                for (int i = 0; i <= steps; i++)
                {
                    double a = start + (Math.PI - start) * i / steps;
                    outline.Add((i == steps ? 0 : r * Math.Sin(a), h - tank / 2 - Math.Cos(a) * tank / 2));
                }
                mesh.Smooth(foot, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(outline), White, far ? 14 : 36);
                break;
            }
        }
        if (l.Kind != LandmarkKind.WindTurbine && h >= CityMesh.BeaconFromM) mesh.Beacon(At(h, 0, 0), far ? FarBeaconM : BeaconM);

        // The sound suppression tank of a Shuttle or Moon pad, as the aerials show LC-39A's: a ball of 1,100 cubic metres on six
        // braced legs that spread to twice its width, with the pipe in the middle.
        void LaunchPadTower()
        {
            double r = 0.085 * h, middle = h - r, spread = 0.165 * h, neck = 0.8 * r, joint = middle - 0.5 * r;
            var ball = new (double, double)[far ? 10 : 25];
            for (int i = 0; i < ball.Length; i++)
            {
                double a = Math.PI * i / (ball.Length - 1);
                ball[i] = (i == 0 || i == ball.Length - 1 ? 0 : r * Math.Sin(a), middle - r * Math.Cos(a));
            }
            mesh.Smooth(foot, ball, White, far ? 18 : 48);
            mesh.Smooth(foot, [(1.2, -sunk), (1.2, middle - 0.97 * r)], White, far ? 6 : 20);
            double leg = far ? 1.3 : 0.9;
            for (int i = 0; i < 6; i++) mesh.Beam(Leg(i, -sunk), Leg(i, joint), leg, leg, White, far ? 4 : 10);
            if (far) return;
            const int floors = 5;
            for (int floor = 0; floor < floors; floor++)
            {
                double low = joint * floor / floors, high = joint * (floor + 1) / floors;
                for (int i = 0; i < 6; i++)
                {
                    mesh.Beam(Leg(i, high), Leg(i + 1, high), 0.45, 0.45, White, 6);
                    mesh.Beam(Leg(i, low), Leg(i + 1, high), 0.16, 0.16, White, 4);
                    mesh.Beam(Leg(i + 1, low), Leg(i, high), 0.16, 0.16, White, 4);
                }
            }
            // The walkway round the ball, and its railing.
            for (int i = 0; i < 36; i++)
            {
                mesh.Face(Rim(i, r, 0), Rim(i, r + 1.1, 0), Rim(i + 1, r + 1.1, 0), Rim(i + 1, r, 0), Steel);
                mesh.Face(Rim(i, r, -0.15), Rim(i + 1, r, -0.15), Rim(i + 1, r + 1.1, -0.15), Rim(i, r + 1.1, -0.15), Steel);
                mesh.Beam(Rim(i, r + 1.1, 1.1), Rim(i + 1, r + 1.1, 1.1), 0.08, 0.08, White);
                mesh.Beam(Rim(i, r + 1.1, 0), Rim(i, r + 1.1, 1.1), 0.08, 0.08, White);
            }

            Vec3d Leg(int i, double up)
            {
                double at = spread + (neck - spread) * Math.Max(0, up) / joint, a = i * Math.PI / 3;
                return At(up, at * Math.Cos(a), at * Math.Sin(a));
            }

            Vec3d Rim(int i, double radius, double up) => At(middle + up, radius * Math.Cos(i * Math.PI / 18), radius * Math.Sin(i * Math.PI / 18));
        }

        // A lattice from afar: its legs are thinner than a pixel there and would break into dashes (seen in the game, 16 Dec), so
        // one solid mast about as wide as they look together.
        void Mast(double top, double low, double high) => mesh.Beam(At(-sunk, 0, 0), At(top, 0, 0), low, high, Steel, 4);

        // Four legs that lean together, and crosses on its sides.
        void Lattice(double low, double high, double halfLow, double halfHigh, double leg, int crosses)
        {
            (int, int)[] corners = [(-1, -1), (1, -1), (1, 1), (-1, 1)];
            foreach (var (a, b) in corners) mesh.Beam(At(low, a * halfLow, b * halfLow), At(high, a * halfHigh, b * halfHigh), leg, leg, Steel);
            for (int k = 0; k < crosses; k++)
            {
                // The panels get lower as the tower gets narrower.
                double p = Share(k), q = Share(k + 1);
                double up0 = low + (high - low) * p, up1 = low + (high - low) * q, h0 = halfLow + (halfHigh - halfLow) * p, h1 = halfLow + (halfHigh - halfLow) * q;
                for (int i = 0; i < 4; i++)
                {
                    var (a, b) = corners[i];
                    var (d, e) = corners[(i + 1) % 4];
                    mesh.Beam(At(up0, a * h0, b * h0), At(up1, d * h1, e * h1), leg * 0.55, leg * 0.55, Steel);
                    mesh.Beam(At(up0, d * h0, e * h0), At(up1, a * h1, b * h1), leg * 0.55, leg * 0.55, Steel);
                }
            }

            double Share(int k) => 1 - Math.Pow(1 - (double)k / crosses, 1.35);
        }
    }
}
