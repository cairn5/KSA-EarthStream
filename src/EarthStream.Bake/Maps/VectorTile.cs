using System.Buffers.Binary;
using System.Text;

namespace EarthStream.Bake.Maps;

public enum MapGeometry { Unknown = 0, Point = 1, Line = 2, Polygon = 3 }

/// <summary>
/// One feature of a vector tile: its parts (lines, or polygon rings) in tile units, y down, and the wanted properties
/// as text. A ring does not repeat its first point.
/// </summary>
public sealed record MapFeature(MapGeometry Type, IReadOnlyList<(int X, int Y)[]> Parts, IReadOnlyDictionary<string, string> Properties);

/// <summary>Decodes one layer of a Mapbox Vector Tile (github.com/mapbox/vector-tile-spec 2.1; protobuf by hand).</summary>
public static class VectorTile
{
    /// <summary>The features of a layer, with only the properties named in <paramref name="keep"/>; empty if the tile has no such layer.</summary>
    public static (int Extent, List<MapFeature> Features) Decode(ReadOnlySpan<byte> tile, string layer, IReadOnlySet<string> keep)
    {
        int p = 0;
        while (Next(tile, ref p, out int field, out _, out var body))
        {
            if (field != 3) continue;
            if (DecodeLayer(body, layer, keep) is { } found) return found;
        }
        return (4096, []);
    }

    private static (int, List<MapFeature>)? DecodeLayer(ReadOnlySpan<byte> b, string wanted, IReadOnlySet<string> keep)
    {
        var keys = new List<string>();
        var values = new List<(int At, int Length, string? Text)>(); // read when a kept property first names them
        int extent = 4096, p = 0;
        bool right = false;
        while (Next(b, ref p, out int field, out ulong number, out var body))
        {
            switch (field)
            {
                case 1: right = Encoding.UTF8.GetString(body) == wanted; break;
                case 3: keys.Add(Encoding.UTF8.GetString(body)); break;
                case 4: values.Add((p - body.Length, body.Length, null)); break;
                case 5: extent = checked((int)number); break;
            }
        }
        if (!right) return null;
        if (extent <= 0) throw new InvalidDataException("vector tile: extent 0");
        var wantedKeys = keys.Select(keep.Contains).ToArray();
        var features = new List<MapFeature>();
        p = 0;
        while (Next(b, ref p, out int field, out _, out var body))
            if (field == 2) features.Add(Feature(body, b, keys, values, wantedKeys));
        return (extent, features);
    }

    private static MapFeature Feature(ReadOnlySpan<byte> b, ReadOnlySpan<byte> layer, List<string> keys, List<(int At, int Length, string? Text)> values, bool[] wanted)
    {
        var type = MapGeometry.Unknown;
        var properties = new FewProperties();
        scoped ReadOnlySpan<byte> geometry = default;
        int p = 0;
        while (Next(b, ref p, out int field, out ulong number, out var body))
        {
            switch (field)
            {
                case 2:
                    for (int q = 0; q < body.Length;)
                    {
                        int k = checked((int)Varint.Read(body, ref q)), v = checked((int)Varint.Read(body, ref q));
                        if (k >= keys.Count || v >= values.Count) throw new InvalidDataException("vector tile: property outside its table");
                        if (!wanted[k]) continue;
                        var value = values[v];
                        if (value.Text == null) values[v] = value = value with { Text = Value(layer.Slice(value.At, value.Length)) };
                        properties.Set(keys[k], value.Text!);
                    }
                    break;
                case 3: type = (MapGeometry)number; break;
                case 4: geometry = body; break;
            }
        }
        return new MapFeature(type, Parts(geometry, type), properties);
    }

    private static List<(int, int)[]> Parts(ReadOnlySpan<byte> b, MapGeometry type)
    {
        var parts = new List<(int, int)[]>();
        var line = new List<(int, int)>();
        int x = 0, y = 0, p = 0;
        while (p < b.Length)
        {
            ulong command = Varint.Read(b, ref p);
            int id = (int)(command & 7), count = checked((int)(command >> 3));
            if (id == 7) continue; // close: a ring's end is implied
            if (id is not (1 or 2)) throw new InvalidDataException($"vector tile: geometry command {id}");
            for (int i = 0; i < count; i++)
            {
                x += ZigZag(Varint.Read(b, ref p));
                y += ZigZag(Varint.Read(b, ref p));
                if (id == 1 && type != MapGeometry.Point) Flush();
                line.Add((x, y));
            }
        }
        Flush();
        return parts;

        void Flush()
        {
            if (line.Count > 0) parts.Add([.. line]);
            line.Clear();
        }
    }

    private static int ZigZag(ulong v) => (int)(uint)(v >> 1) ^ -(int)(v & 1);

    private static string Value(ReadOnlySpan<byte> b)
    {
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        int p = 0;
        string text = "";
        while (Next(b, ref p, out int field, out ulong number, out var body))
            text = field switch
            {
                1 => Encoding.UTF8.GetString(body),
                2 => BitConverter.UInt32BitsToSingle((uint)number).ToString(ci),
                3 => BitConverter.UInt64BitsToDouble(number).ToString(ci),
                4 => ((long)number).ToString(ci),
                5 => number.ToString(ci),
                6 => ((long)(number >> 1) ^ -(long)(number & 1)).ToString(ci),
                7 => number != 0 ? "true" : "false",
                _ => text,
            };
        return text;
    }

    /// <summary>The next protobuf field: a number (varint or fixed) or a byte range. False at the end.</summary>
    private static bool Next(ReadOnlySpan<byte> b, ref int p, out int field, out ulong number, out ReadOnlySpan<byte> body)
    {
        field = 0;
        number = 0;
        body = default;
        if (p >= b.Length) return false;
        ulong tag = Varint.Read(b, ref p);
        field = (int)(tag >> 3);
        int size;
        switch (tag & 7)
        {
            case 0: number = Varint.Read(b, ref p); return true;
            case 1: size = 8; break;
            case 2: size = checked((int)Varint.Read(b, ref p)); break;
            case 5: size = 4; break;
            default: throw new InvalidDataException($"vector tile: wire type {tag & 7}");
        }
        if (size > b.Length - p) throw new InvalidDataException("vector tile: field runs past the end");
        body = b.Slice(p, size);
        p += size;
        if ((tag & 7) == 1) number = BinaryPrimitives.ReadUInt64LittleEndian(body);
        else if ((tag & 7) == 5) number = BinaryPrimitives.ReadUInt32LittleEndian(body);
        return true;
    }
}

/// <summary>The handful of properties kept of a feature: a dictionary for each of a city's ten thousand buildings is heavy.</summary>
internal sealed class FewProperties : IReadOnlyDictionary<string, string>
{
    private KeyValuePair<string, string>[] _all = [];

    public void Set(string key, string value)
    {
        for (int i = 0; i < _all.Length; i++)
            if (_all[i].Key == key)
            {
                _all[i] = new(key, value);
                return;
            }
        Array.Resize(ref _all, _all.Length + 1);
        _all[^1] = new(key, value);
    }

    public bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out string value)
    {
        foreach (var p in _all)
            if (p.Key == key)
            {
                value = p.Value;
                return true;
            }
        value = null;
        return false;
    }

    public string this[string key] => TryGetValue(key, out string? v) ? v : throw new KeyNotFoundException(key);
    public bool ContainsKey(string key) => TryGetValue(key, out _);
    public int Count => _all.Length;
    public IEnumerable<string> Keys => _all.Select(p => p.Key);
    public IEnumerable<string> Values => _all.Select(p => p.Value);
    public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => _all.AsEnumerable().GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
