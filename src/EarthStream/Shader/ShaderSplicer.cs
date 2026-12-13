using System.Text;

namespace EarthStream.Shader;

/// <summary>Where a splice goes relative to its anchor line.</summary>
public enum SplicePosition
{
    Before,
    After,
}

/// <summary>
/// One insertion into a stock shader. <paramref name="AnchorLine"/> is compared against each source line with
/// leading and trailing whitespace removed, so indentation and CRLF differences in the stock file do not matter,
/// but any change to the statement itself does.
/// </summary>
public sealed record SpliceAnchor(string Name, string AnchorLine, SplicePosition Position, string Insert);

/// <summary>The outcome of a splice: the new source, or every anchor problem found.</summary>
public sealed record SpliceResult(string? Source, IReadOnlyList<string> Errors)
{
    public bool Ok => Source != null && Errors.Count == 0;
}

/// <summary>
/// Inserts text at exact anchor lines of a shader source. Every anchor must match exactly one line; if any
/// anchor matches zero or several lines the whole splice fails, so a game update that moves code yields the stock
/// shader instead of a half-patched one.
/// </summary>
public static class ShaderSplicer
{
    public static SpliceResult Splice(string source, IReadOnlyList<SpliceAnchor> anchors)
    {
        string[] lines = source.Replace("\r\n", "\n").Split('\n');
        var errors = new List<string>();
        // line index -> insertions, kept in anchor order so two anchors on one line stay deterministic
        var before = new Dictionary<int, List<string>>();
        var after = new Dictionary<int, List<string>>();

        foreach (SpliceAnchor anchor in anchors)
        {
            string wanted = anchor.AnchorLine.Trim();
            if (wanted.Length == 0)
            {
                errors.Add($"anchor '{anchor.Name}' has an empty line to match");
                continue;
            }

            var hits = new List<int>();
            for (int i = 0; i < lines.Length; i++)
                if (lines[i].Trim() == wanted)
                    hits.Add(i);

            if (hits.Count != 1)
            {
                string where = hits.Count == 0 ? "no line" : $"{hits.Count} lines ({string.Join(", ", hits.Select(h => h + 1))})";
                errors.Add($"anchor '{anchor.Name}' matched {where}; expected exactly one: {wanted}");
                continue;
            }

            var target = anchor.Position == SplicePosition.Before ? before : after;
            if (!target.TryGetValue(hits[0], out List<string>? list))
                target[hits[0]] = list = [];
            list.Add(anchor.Insert);
        }

        if (errors.Count > 0)
            return new SpliceResult(null, errors);

        var sb = new StringBuilder(source.Length + anchors.Sum(a => a.Insert.Length + 1));
        for (int i = 0; i < lines.Length; i++)
        {
            if (before.TryGetValue(i, out List<string>? pre))
                foreach (string text in pre)
                    AppendBlock(sb, text);
            sb.Append(lines[i]);
            if (i < lines.Length - 1)
                sb.Append('\n');
            if (after.TryGetValue(i, out List<string>? post))
            {
                if (i == lines.Length - 1)
                    sb.Append('\n');
                foreach (string text in post)
                    AppendBlock(sb, text);
            }
        }
        return new SpliceResult(sb.ToString(), errors);
    }

    private static void AppendBlock(StringBuilder sb, string text)
    {
        sb.Append(text.Replace("\r\n", "\n"));
        if (!text.EndsWith('\n'))
            sb.Append('\n');
    }
}
