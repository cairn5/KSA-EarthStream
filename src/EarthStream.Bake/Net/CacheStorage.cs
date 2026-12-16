using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace EarthStream.Bake.Net;

/// <summary>CRC-32 (IEEE, reflected). Implemented here because System.IO.Hashing is a NuGet package.</summary>
internal static class Crc32
{
    private static readonly uint[] Table = Build();

    private static uint[] Build()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte b in data) c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
        return ~c;
    }
}

/// <summary>
/// Cache file container: 16-byte header then the payload.
/// Header: magic "ESC1" (4), payload length int32 LE, CRC-32 of payload uint32 LE, reserved int32 (0).
/// A truncated or bit-rotted file fails <see cref="TryDecode"/> and is treated as a miss.
/// </summary>
internal static class CacheFile
{
    public const int HeaderSize = 16;
    private static readonly byte[] Magic = "ESC1"u8.ToArray();

    public static byte[] Encode(ReadOnlySpan<byte> payload)
    {
        var buf = new byte[HeaderSize + payload.Length];
        Magic.CopyTo(buf, 0);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4), payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), Crc32.Compute(payload));
        payload.CopyTo(buf.AsSpan(HeaderSize));
        return buf;
    }

    /// <summary>Validates a whole file image; the payload is a slice of <paramref name="file"/> (no copy).</summary>
    public static bool TryDecode(byte[] file, out ReadOnlyMemory<byte> payload)
    {
        payload = default;
        if (file.Length < HeaderSize || !file.AsSpan(0, 4).SequenceEqual(Magic)) return false;
        int len = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(4));
        if (len < 0 || len != file.Length - HeaderSize) return false;
        uint crc = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(8));
        var slice = file.AsMemory(HeaderSize, len);
        if (Crc32.Compute(slice.Span) != crc) return false;
        payload = slice;
        return true;
    }

    /// <summary>
    /// Memory for a block that the memory cache keeps. Thousands of some 20 KB each stay for minutes; as ordinary objects
    /// the garbage collector copies every one of them twice on its way to the old ones, with the game standing still.
    /// On the pinned heap they are never moved (from 85 KB up no array is).
    /// </summary>
    public static byte[] Block(int size) => size is >= 1024 and < 85_000 ? GC.AllocateUninitializedArray<byte>(size, pinned: true) : new byte[size];

    /// <summary>Reads a file allowing concurrent deletion (eviction) by other threads. Null if missing/unreadable.</summary>
    public static byte[]? ReadAll(string path)
    {
        try
        {
            using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
            long size = RandomAccess.GetLength(h);
            if (size > int.MaxValue) return null;
            var buf = Block((int)size);
            int got = 0;
            while (got < buf.Length)
            {
                int n = RandomAccess.Read(h, buf.AsSpan(got), got);
                if (n == 0) return null; // shrank under us
                got += n;
            }
            return buf;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Writes to a unique temp name in the same folder then renames over the target.</summary>
    public static void WriteAtomic(string path, byte[] image)
    {
        string dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, image);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}

internal static class CacheKey
{
    /// <summary>Filesystem-safe key for an id (URL or path): first 32 hex chars (128 bits) of SHA-256 of its UTF-8.</summary>
    public static string Hash(string id)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..32].ToLowerInvariant();
}
