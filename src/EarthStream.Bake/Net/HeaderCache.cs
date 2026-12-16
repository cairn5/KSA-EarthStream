using System.Text.RegularExpressions;

namespace EarthStream.Bake.Net;

/// <summary>
/// Persists small opaque per-file metadata blobs (parsed TIFF IFDs, offset arrays, ...) keyed by (id, kind),
/// so a restart does not refetch headers. Layout: <c>&lt;root&gt;\hdr\&lt;h2&gt;\&lt;hash&gt;\&lt;kind&gt;.bin</c>, with the
/// CRC container of <see cref="CacheFile"/>. Not size-capped (blobs are small). With no cache root it is a no-op.
/// Callers should embed their own format version in the blob and ignore blobs they do not understand.
/// </summary>
public sealed partial class HeaderCache
{
    private readonly string? _dir;

    internal HeaderCache(string? root) => _dir = root == null ? null : Path.Combine(root, "hdr");

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,64}$")]
    private static partial Regex KindRx();

    private string? PathFor(string id, string kind)
    {
        if (!KindRx().IsMatch(kind) || kind.StartsWith('.')) throw new ArgumentException("kind must be 1-64 chars of [A-Za-z0-9_.-], not starting with '.'", nameof(kind));
        if (_dir == null) return null;
        string h = CacheKey.Hash(id);
        return Path.Combine(_dir, h[..2], h, kind + ".bin");
    }

    /// <summary>The stored blob, or null if absent, unreadable or corrupt (a corrupt file is deleted).</summary>
    public byte[]? TryGet(string id, string kind)
    {
        string? p = PathFor(id, kind);
        if (p == null) return null;
        var img = CacheFile.ReadAll(p);
        if (img == null) return null;
        if (!CacheFile.TryDecode(img, out var payload))
        {
            try { File.Delete(p); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return null;
        }
        return payload.ToArray();
    }

    /// <summary>Stores (atomically replaces) a blob. Disk errors are swallowed: the cache is best-effort.</summary>
    public void Put(string id, string kind, ReadOnlySpan<byte> data)
    {
        string? p = PathFor(id, kind);
        if (p == null) return;
        try { CacheFile.WriteAtomic(p, CacheFile.Encode(data)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
