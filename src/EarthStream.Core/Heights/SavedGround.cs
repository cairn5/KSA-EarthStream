using System.Globalization;
using System.Text;

namespace EarthStream.Core.Heights;

/// <summary>
/// The note beside a save that says which on-demand height pages lay under its craft at rest, so a load puts the same
/// ground back (positions in a save are heights above the planet's centre, not above the ground). A save without a note
/// was made on ground without on-demand pages. One line per page: the layer's name and the packed key in hex.
/// </summary>
public static class SavedGround
{
    public const string FileName = "earthstream-ground.txt";
    private const string Header = "# EarthStream: the real-ground pages under the craft at rest in this save. Written with the save; a load puts this ground back.";

    public static string Format(IEnumerable<(string Layer, PageKey Key)> pages)
    {
        var text = new StringBuilder(Header).Append('\n').Append("format 1\n");
        foreach (var (layer, key) in pages.OrderBy(p => p.Layer, StringComparer.Ordinal).ThenBy(p => p.Key.Value))
            text.Append(layer).Append(' ').Append(key.Value.ToString("x16", CultureInfo.InvariantCulture)).Append('\n');
        return text.ToString();
    }

    /// <summary>The pages of a note. Throws <see cref="InvalidDataException"/> on another format or a damaged line.</summary>
    public static IReadOnlyList<(string Layer, PageKey Key)> Parse(string text)
    {
        var pages = new List<(string, PageKey)>();
        bool format = false;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (!format)
            {
                if (line != "format 1") throw new InvalidDataException($"unknown format '{line}'");
                format = true;
                continue;
            }
            string[] parts = line.Split(' ');
            if (parts.Length != 2 || !ulong.TryParse(parts[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong value))
                throw new InvalidDataException($"damaged line '{line}'");
            try
            {
                pages.Add((parts[0], PageKey.FromValue(value)));
            }
            catch (ArgumentException)
            {
                throw new InvalidDataException($"damaged page key '{parts[1]}'");
            }
        }
        if (!format) throw new InvalidDataException("no format line");
        return pages;
    }
}
