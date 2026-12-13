namespace EarthStream.Core.Packs;

/// <summary>
/// Minimal pack writer for test fixtures and small tools. The production baker is the Python pipeline; this
/// exists so the reader can be tested against files written independently of it, from the spec.
/// </summary>
public static class PackWriter
{
    /// <summary>One page to write. <see cref="Blob"/> is an encoded blob (see <see cref="PackFormat.EncodeRgba"/>).</summary>
    public readonly record struct Page(PageKey Key, byte[] Blob, bool Constant);

    public static Page FromRgba(PageKey key, ReadOnlySpan<byte> rgba) => new(key, PackFormat.EncodeRgba(rgba), false);

    public static Page FromColour(PageKey key, byte r, byte g, byte b, byte a) =>
        new(key, PackFormat.ConstantBlob(r, g, b, a), true);

    /// <summary>Writes one pack file. All pages must share a face and level; they are sorted by key here.</summary>
    public static void WritePack(string path, IEnumerable<Page> pages)
    {
        var sorted = pages.OrderBy(p => p.Key.Value).ToArray();
        for (int i = 1; i < sorted.Length; i++)
        {
            if (sorted[i].Key == sorted[i - 1].Key) throw new ArgumentException($"duplicate page {sorted[i].Key}");
            if (sorted[i].Key.Face != sorted[0].Key.Face || sorted[i].Key.Level != sorted[0].Key.Level)
                throw new ArgumentException("all pages in a pack must share face and level");
        }

        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        long offset = PackFormat.HeaderSize + (long)sorted.Length * PackFormat.IndexEntrySize;
        var head = new byte[offset];
        PackFormat.WriteHeader(head, (uint)sorted.Length);
        for (int i = 0; i < sorted.Length; i++)
        {
            var p = sorted[i];
            var entry = new PackFormat.IndexEntry(p.Key.Value, (ulong)offset, (uint)p.Blob.Length, p.Constant ? PackFormat.FlagConstant : 0);
            PackFormat.WriteEntry(head.AsSpan(PackFormat.HeaderSize + i * PackFormat.IndexEntrySize), entry);
            offset += p.Blob.Length;
        }
        fs.Write(head);
        foreach (var p in sorted) fs.Write(p.Blob);
    }

    /// <summary>Writes a whole layer: <c>layer.json</c> and one pack per (face, level) present in <paramref name="pages"/>.</summary>
    public static void WriteLayer(string directory, LayerInfo info, IEnumerable<Page> pages)
    {
        System.IO.Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, LayerInfo.FileName), info.ToJson());
        foreach (var group in pages.GroupBy(p => (p.Key.Face, p.Key.Level)))
            WritePack(PackFormat.PackPath(directory, group.Key.Face, group.Key.Level), group);
    }
}
