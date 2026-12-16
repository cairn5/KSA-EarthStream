using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace EarthStream.Bake.Maps;

public enum MapGeometry { Unknown = 0, Point = 1, Line = 2, Polygon = 3 }

/// <summary>
/// One feature of a vector tile: its parts (lines, or polygon rings) in tile units, y down, and the wanted properties
/// as text. A ring does not repeat its first point.
/// </summary>
/// <remarks>
/// A view into arrays the whole tile shares. A city's tile has tens of thousands of features and they are in use while
/// other threads make garbage: as objects of their own, the collector had to move them all, and the game stood still
/// for 10 to 25 ms each time (16 Dec).
/// </remarks>
public readonly record struct MapFeature(MapGeometry Type, MapParts Parts, MapProperties Properties);

/// <summary>The lines or rings of a feature.</summary>
public readonly struct MapParts
{
    private readonly (int X, int Y)[] _points;
    private readonly int[] _ends; // of each part, in the points
    private readonly int _first;

    internal MapParts((int X, int Y)[] points, int[] ends, int first, int count) => (_points, _ends, _first, Count) = (points, ends, first, count);

    /// <summary>A feature of its own, with one part (tests).</summary>
    public static MapParts Of(params (int X, int Y)[] line) => new(line, [line.Length], 0, 1);

    public int Count { get; }

    public ReadOnlySpan<(int X, int Y)> this[int part]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)part, (uint)Count);
            int at = _first + part, start = at == 0 ? 0 : _ends[at - 1];
            return _points.AsSpan(start, _ends[at] - start);
        }
    }

    public Enumerator GetEnumerator() => new(this);

    public struct Enumerator(MapParts parts)
    {
        private int _at = -1;
        public bool MoveNext() => ++_at < parts.Count;
        public readonly ReadOnlySpan<(int X, int Y)> Current => parts[_at];
    }
}

/// <summary>The properties kept of a feature.</summary>
public readonly struct MapProperties
{
    private readonly string[] _keys, _values;
    private readonly (int Key, int Value)[] _pairs;
    private readonly int _first;

    internal MapProperties(string[] keys, string[] values, (int, int)[] pairs, int first, int count) => (_keys, _values, _pairs, _first, Count) = (keys, values, pairs, first, count);

    /// <summary>Properties of their own (tests).</summary>
    public static MapProperties Of(params (string Key, string Value)[] all) =>
        new([.. all.Select(p => p.Key)], [.. all.Select(p => p.Value)], [.. all.Select((_, i) => (i, i))], 0, all.Length);

    public int Count { get; }

    public bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out string value)
    {
        for (int i = _first + Count - 1; i >= _first; i--) // the last one named counts
            if (_keys[_pairs[i].Key] == key)
            {
                value = _values[_pairs[i].Value];
                return true;
            }
        value = null;
        return false;
    }

    public string this[string key] => TryGetValue(key, out string? v) ? v : throw new KeyNotFoundException(key);
}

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
        var values = new List<(int At, int Length)>(); // read when a kept property first names them
        int extent = 4096, p = 0;
        bool right = false;
        while (Next(b, ref p, out int field, out ulong number, out var body))
        {
            switch (field)
            {
                case 1: right = Encoding.UTF8.GetString(body) == wanted; break;
                case 3: keys.Add(Encoding.UTF8.GetString(body)); break;
                case 4: values.Add((p - body.Length, body.Length)); break;
                case 5: extent = checked((int)number); break;
            }
        }
        if (!right) return null;
        if (extent <= 0) throw new InvalidDataException("vector tile: extent 0");
        var wantedKeys = keys.Select(keep.Contains).ToArray();
        // What goes in the features' shared arrays is only known at the end: until then numbers, in rented memory.
        var texts = new string[values.Count];
        var found = new List<(MapGeometry Type, int FirstPart, int Parts, int FirstPair, int Pairs)>();
        using var points = new Growing<(int X, int Y)>(4096);
        using var ends = new Growing<int>(1024);
        using var pairs = new Growing<(int, int)>(1024);
        p = 0;
        while (Next(b, ref p, out int field, out _, out var body))
        {
            if (field != 2) continue;
            int firstPart = ends.Count, firstPair = pairs.Count;
            var type = Feature(body, b, values, texts, wantedKeys, points, ends, pairs);
            found.Add((type, firstPart, ends.Count - firstPart, firstPair, pairs.Count - firstPair));
        }
        string[] names = [.. keys];
        var allPoints = points.ToArray();
        int[] allEnds = ends.ToArray();
        var allPairs = pairs.ToArray();
        var features = new List<MapFeature>(found.Count);
        foreach (var f in found)
            features.Add(new MapFeature(f.Type, new MapParts(allPoints, allEnds, f.FirstPart, f.Parts), new MapProperties(names, texts, allPairs, f.FirstPair, f.Pairs)));
        return (extent, features);
    }

    private static MapGeometry Feature(ReadOnlySpan<byte> b, ReadOnlySpan<byte> layer, List<(int At, int Length)> values, string[] texts, bool[] wanted,
        Growing<(int X, int Y)> points, Growing<int> ends, Growing<(int, int)> pairs)
    {
        var type = MapGeometry.Unknown;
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
                        if (k >= wanted.Length || v >= texts.Length) throw new InvalidDataException("vector tile: property outside its table");
                        if (!wanted[k]) continue;
                        texts[v] ??= Value(layer.Slice(values[v].At, values[v].Length));
                        pairs.Add((k, v));
                    }
                    break;
                case 3: type = (MapGeometry)number; break;
                case 4: geometry = body; break;
            }
        }
        Parts(geometry, type, points, ends);
        return type;
    }

    private static void Parts(ReadOnlySpan<byte> b, MapGeometry type, Growing<(int X, int Y)> points, Growing<int> ends)
    {
        int x = 0, y = 0, p = 0, start = points.Count;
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
                points.Add((x, y));
            }
        }
        Flush();

        void Flush()
        {
            if (points.Count > start) ends.Add(start = points.Count);
        }
    }

    /// <summary>A list in rented memory, given back at the end.</summary>
    private sealed class Growing<T>(int capacity) : IDisposable
    {
        private T[] _items = ArrayPool<T>.Shared.Rent(capacity);
        public int Count { get; private set; }

        public void Add(T item)
        {
            if (Count == _items.Length)
            {
                T[] bigger = ArrayPool<T>.Shared.Rent(Count * 2);
                _items.AsSpan(0, Count).CopyTo(bigger);
                ArrayPool<T>.Shared.Return(_items);
                _items = bigger;
            }
            _items[Count++] = item;
        }

        public T[] ToArray() => _items.AsSpan(0, Count).ToArray();

        public void Dispose()
        {
            ArrayPool<T>.Shared.Return(_items);
            _items = [];
            Count = 0;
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
