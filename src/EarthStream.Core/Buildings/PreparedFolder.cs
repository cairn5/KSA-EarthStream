using System.Security.Cryptography;

namespace EarthStream.Core.Buildings;

/// <summary>
/// Where a building set's prepared copy lives: <c>prepared\v&lt;n&gt;\&lt;key&gt;</c> beside its manifest.json, keyed to
/// that manifest's SHA-256 so a changed manifest never picks up a stale preparation.
/// </summary>
/// <remarks>
/// The key is the first <see cref="KeyLength"/> hex digits of the hash. The full 64 put the deepest texture paths
/// over Windows' 260-character limit on installs with long mod folders (Borea's <c>Instances\&lt;guid&gt;\mods</c>),
/// where the game's texture loader cannot open them. Folders named by the full hash are still read.
/// </remarks>
public static class PreparedFolder
{
    /// <summary>Hex digits in a folder's name: 64 bits, plenty to tell one manifest from the next.</summary>
    public const int KeyLength = 16;

    /// <summary>Newest first: the first version holding a complete preparation wins.</summary>
    public static readonly string[] Versions = ["v3", "v2", "v1"];

    /// <summary>The upper-case SHA-256 of the manifest's bytes.</summary>
    public static string Hash(string manifestPath)
    {
        using FileStream stream = File.OpenRead(manifestPath);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>The folder name a preparation of this manifest gets.</summary>
    public static string Key(string hash) => hash[..KeyLength];

    /// <summary>
    /// The complete prepared folder for the set in <paramref name="setDirectory"/>, or null. Complete means it holds
    /// ground\layer.json and materials\materials.json.
    /// </summary>
    public static string? Find(string setDirectory)
    {
        string hash = Hash(Path.Combine(setDirectory, "manifest.json"));
        foreach (string version in Versions)
        {
            foreach (string name in new[] { Key(hash), hash })
            {
                string candidate = Path.Combine(setDirectory, "prepared", version, name);
                if (File.Exists(Path.Combine(candidate, "ground", "layer.json")))
                    return File.Exists(Path.Combine(candidate, "materials", "materials.json")) ? candidate : null;
            }
        }
        return null;
    }
}
