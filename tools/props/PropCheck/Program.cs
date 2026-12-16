using System.Diagnostics;
using System.Globalization;
using EarthStream.Bake;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Maps;
using EarthStream.Core;
using EarthStream.Core.Buildings;
using EarthStream.Core.Props;

// PropCheck <cache folder> <lat> <lon> <metres away> <degrees down> <compass degrees> <out.ppm> [reach m] [nophoto] [far|near]
// The photo comes from what "EarthStream.Prefetch area --layers aerial --min-level 15 --max-level 16" left in the folder.
// Never point it at the game's cache: a cache opened by another build of the mod loses its pages.
var ci = CultureInfo.InvariantCulture;
double N(int i) => double.Parse(args[i], ci);
string root = args[0];
var target = new LatLon(N(1), N(2));
double away = N(3), down = N(4) * Math.PI / 180, look = N(5) * Math.PI / 180, reach = args.Length > 7 && double.TryParse(args[7], ci, out double given) ? given : 1200;
const double Ground = 5;
double radius = CubeMap.EarthRadiusMeters;

var stock = StockSea.TryOpen(Path.Combine(@"C:\Program Files\Ahwoo\Games\Kitten Space Agency", StockSea.RelativePath), out _);
var s2 = new Sentinel2Layer();
var aerial = new AerialLayer(belowLayer: s2.Name) { Water = new WaterRule { Stock = stock } };
using var cache = OnDemandCache.Open(new OnDemandCacheOptions { Root = root }, [new CacheLayer(s2.Name, s2.CacheGroup, s2.CodeVersion), new CacheLayer(aerial.Name, aerial.CacheGroup, aerial.CodeVersion)]);
using var photo = new PhotoColours(cache.Pages, [aerial]);
IRangeSource Open(string url) => cache.OpenSource(MapTiles.CacheGroup, url);

var sites = new SiteTiles();
var city = new CityTiles(null, OnDemandCache.CitiesFolder(root));
var (parks, marks, buildings) = (new List<CarPark>(), new List<Landmark>(), new List<CityBuilding>());
var (cx, cy) = CityGrid.Position(target.Lat, target.Lon);
int span = (int)Math.Ceiling(reach / (2 * Math.PI * radius * Math.Cos(target.Lat * Math.PI / 180) / (1 << CityGrid.Zoom)));
var clock = Stopwatch.StartNew();
for (int y = (int)cy - span; y <= (int)cy + span; y++)
    for (int x = (int)cx - span; x <= (int)cx + span; x++)
    {
        SiteTile t = await sites.SitesAsync(x, y, Open, CancellationToken.None);
        parks.AddRange(t.Parks.Where(p => Away(p.Centre) < Math.Min(reach, 1500)));
        marks.AddRange(t.Landmarks.Where(l => Away(l.At) < reach));
        buildings.AddRange((await city.BuildingsAsync(x, y, Open, CancellationToken.None)).Where(b => Away(b.Centre) < reach));
    }
marks = [.. marks.Select(m => m.With(buildings))];
int solid = buildings.RemoveAll(b => marks.Exists(m => m.Is(b)));
Console.WriteLine($"{solid} buildings are landmarks");
Console.WriteLine($"{parks.Count} car parks, {buildings.Count} buildings, {string.Join(", ", marks.GroupBy(m => m.Kind).Select(g => $"{g.Count()} {g.Key} ({g.Min(m => m.TopM):F0}-{g.Max(m => m.TopM):F0} m)"))}; {clock.ElapsedMilliseconds} ms");
bool far = args.Contains("far");
clock.Restart();
var cars = PropBlocks.Cars(parks, buildings, target, radius, _ => Ground, 0.1, far, null, args.Contains("nophoto") ? null : photo.Sharp)!;
Console.WriteLine($"cars: {cars.Buildings} in {Kb(cars)} KB, {clock.ElapsedMilliseconds} ms");
clock.Restart();
var tall = PropBlocks.Landmarks(marks, target, radius, _ => Ground, 0.1, far);
Console.WriteLine($"landmarks: {tall!.Buildings} in {Kb(tall)} KB, {clock.ElapsedMilliseconds} ms");
var houses = CityMesh.Build(buildings, target, radius, _ => Ground, photo.RoofCell)!;

const int W = 1400, H = 840, S = 2;
double f = W * S / 2.0 / Math.Tan(25 * Math.PI / 180);
// Up, east, north. The camera looks along `way` at a point of the ground.
var way = new Vec3d(-Math.Sin(down), Math.Cos(down) * Math.Sin(look), Math.Cos(down) * Math.Cos(look));
Vec3d right = new Vec3d(0, Math.Cos(look), -Math.Sin(look)), top = Vec3d.Cross(right, way), eye = -away * way, sun = new Vec3d(0.75, 0.45, -0.5).Normalized();
if (top.X < 0) top = -top;
var depth = new double[W * S * H * S];
var colour = new Vec3d[depth.Length];
Array.Fill(depth, double.MaxValue);
Array.Fill(colour, new Vec3d(150, 180, 210));
var frame = cars.Frame;
for (int y = 0; y < H * S; y++)
    for (int x = 0; x < W * S; x++)
    {
        Vec3d ray = way * f + right * (x - W * S / 2.0) - top * (y - H * S / 2.0);
        if (ray.X >= -1e-6) continue;
        Vec3d at = eye + ray * (eye.X / -ray.X);
        double d = eye.X / -ray.X * f;
        if (d > 15000) continue;
        (int R, int G, int B) c = (116, 118, 104);
        if (at.Y * at.Y + at.Z * at.Z < 2.5e6)
        {
            var (lat, lon) = CubeMap.DirectionToLatLon(frame.ToCcf(0, at.Y, at.Z).Normalized());
            c = photo.Sharp(new LatLon(lat, lon)) ?? c;
        }
        (depth[y * W * S + x], colour[y * W * S + x]) = (d, new Vec3d(c.R, c.G, c.B));
    }
foreach (var mesh in new[] { houses, cars, tall }) Draw(mesh);

using (var o = new FileStream(args[6], FileMode.Create))
{
    o.Write(System.Text.Encoding.ASCII.GetBytes($"P6 {W} {H} 255\n"));
    for (int y = 0; y < H; y++)
        for (int x = 0; x < W; x++)
        {
            Vec3d sum = default;
            for (int j = 0; j < S; j++)
                for (int i = 0; i < S; i++) sum += colour[(y * S + j) * W * S + x * S + i];
            foreach (double v in new[] { sum.X, sum.Y, sum.Z }) o.WriteByte((byte)Math.Clamp(v / (S * S), 0, 255));
        }
}
return;

double Away(LatLon a) => Math.Sqrt(Math.Pow((a.Lat - target.Lat) * 111_000, 2) + Math.Pow((a.Lon - target.Lon) * 111_000 * Math.Cos(target.Lat * Math.PI / 180), 2));
static long Kb(CityBlockMesh m) => (m.Vertices.Length * 32L + m.Indices.Length * 4L) / 1024;

void Draw(CityBlockMesh m)
{
    for (int i = 0; i < m.Indices.Length; i += 3)
    {
        var (a, b, c) = (m.Vertices[m.Indices[i]], m.Vertices[m.Indices[i + 1]], m.Vertices[m.Indices[i + 2]]);
        Vec3d n = new(a.Nx, a.Ny, a.Nz), p0 = new(a.X, a.Y, a.Z);
        if (Vec3d.Dot(n, p0 - eye) >= 0) continue; // seen from behind, as the game leaves out
        int column = (int)((a.U + b.U + c.U) / 3 * CityMesh.RoofColumns), row = (int)((a.V + b.V + c.V) / 3 * CityMesh.TextureHeight) - CityMesh.RoofBand * CityMesh.BandRows;
        var paint = row < 0 ? (150, 148, 142) : CityGrid.Roofs[Math.Clamp(row / (CityMesh.BandRows / CityMesh.RoofRows), 0, 3) * CityMesh.RoofColumns + Math.Clamp(column, 0, 7)];
        double light = 0.55 + 0.6 * Math.Max(0, Vec3d.Dot(n, sun));
        var tint = new Vec3d(paint.Item1, paint.Item2, paint.Item3) * light;
        var (p, q, r) = (Project(a), Project(b), Project(c));
        if (p.Z < 1 || q.Z < 1 || r.Z < 1) continue;
        double area = (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);
        if (Math.Abs(area) < 1e-9) continue;
        int x0 = (int)Math.Max(0, Math.Min(p.X, Math.Min(q.X, r.X))), x1 = (int)Math.Min(W * S - 1, Math.Max(p.X, Math.Max(q.X, r.X)));
        int y0 = (int)Math.Max(0, Math.Min(p.Y, Math.Min(q.Y, r.Y))), y1 = (int)Math.Min(H * S - 1, Math.Max(p.Y, Math.Max(q.Y, r.Y)));
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                double px = x + 0.5, py = y + 0.5;
                double w1 = ((px - p.X) * (r.Y - p.Y) - (py - p.Y) * (r.X - p.X)) / area, w2 = ((q.X - p.X) * (py - p.Y) - (q.Y - p.Y) * (px - p.X)) / area;
                if (w1 < 0 || w2 < 0 || w1 + w2 > 1) continue;
                double d = 1 / ((1 - w1 - w2) / p.Z + w1 / q.Z + w2 / r.Z);
                int at = y * W * S + x;
                if (d < depth[at]) (depth[at], colour[at]) = (d, tint);
            }
    }
}

Vec3d Project(MeshVertex v)
{
    Vec3d to = new Vec3d(v.X, v.Y, v.Z) - eye;
    double d = Vec3d.Dot(to, way);
    return new Vec3d(W * S / 2.0 + f * Vec3d.Dot(to, right) / d, H * S / 2.0 - f * Vec3d.Dot(to, top) / d, d);
}
