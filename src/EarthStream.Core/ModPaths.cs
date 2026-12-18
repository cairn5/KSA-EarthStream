namespace EarthStream.Core;

/// <summary>
/// Profiles own their data and sites. The default cache follows the Windows account.
/// <list type="bullet">
/// <item><c>dataRoot</c> "" = the mod folder; relative = under the mod folder; rooted = as written.</item>
/// <item>Launch sites: <c>&lt;mod&gt;\Sites</c> first, then the data root, each laid out as <c>sitegen\&lt;site&gt;\...</c> and
/// <c>buildings\&lt;set&gt;\...</c>.</item>
/// </list>
/// </summary>
public static class ModPaths
{
    public const string ConfigFileName = "mod.toml";

    /// <summary>The player's own settings beside mod.toml, same keys, winning over it. Never shipped, so an update keeps it.</summary>
    public const string LocalConfigFileName = "mod.local.toml";

    /// <summary>The launch-site data that ships with the mod, in the mod folder.</summary>
    public const string SitesFolderName = "Sites";

    public const string BuildingsFolderName = "buildings";

    /// <summary>The folder a relative path is taken from: the mod folder, or (no mod folder: tools and tests) the program's own.</summary>
    private static string Base(string modDir) => string.IsNullOrWhiteSpace(modDir) ? AppContext.BaseDirectory : modDir;

    /// <summary><paramref name="dataRoot"/> as a full path: empty = the mod folder, relative = under it.</summary>
    public static string DataRoot(string modDir, string? dataRoot) =>
        string.IsNullOrWhiteSpace(dataRoot) ? Path.GetFullPath(Base(modDir)) : Under(Base(modDir), dataRoot);

    /// <summary>A rooted <paramref name="path"/> as it is, a relative one under <paramref name="baseDir"/>; full path.</summary>
    public static string Under(string baseDir, string path) =>
        Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(baseDir, path));

    /// <summary>
    /// <paramref name="path"/> if given (relative = under the mod folder), else <c>&lt;fallbackBase&gt;\&lt;fallbackName&gt;</c>.
    /// </summary>
    public static string OrDefault(string modDir, string? path, string fallbackBase, string fallbackName) =>
        string.IsNullOrWhiteSpace(path) ? Path.GetFullPath(Path.Combine(fallbackBase, fallbackName)) : Under(Base(modDir), path.Trim());

    /// <summary>Shared across profiles, unless the player selects a rooted or mod-relative folder.</summary>
    public static string CacheRoot(string modDir, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path)) return Under(Base(modDir), path.Trim());
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        // A service account without a known folder must never write relative to the working directory.
        return Path.IsPathFullyQualified(local) ? Path.Combine(local, "EarthStream", "cache") : Under(Base(modDir), "cache");
    }

    /// <summary>Where launch-site data is looked for, in order: <c>&lt;mod&gt;\Sites</c>, then the data root (once, if they are the same).</summary>
    public static IReadOnlyList<string> SiteRoots(string modDir, string dataRoot)
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(modDir)) roots.Add(Path.GetFullPath(Path.Combine(modDir, SitesFolderName)));
        string data = Path.GetFullPath(dataRoot);
        if (!roots.Contains(data, StringComparer.OrdinalIgnoreCase)) roots.Add(data);
        return roots;
    }

    /// <summary>
    /// The folder of building set <paramref name="set"/>: a rooted path as it is, else the name of a set (<c>lc39a</c>; the
    /// older form <c>buildings\lc39a</c> means the same) under <c>buildings\</c> of the first root that has its
    /// manifest.json. Null when none has; <paramref name="tried"/> lists the folders looked at, for the log.
    /// </summary>
    public static string? FindBuildingSet(IReadOnlyList<string> roots, string set, out IReadOnlyList<string> tried)
    {
        var looked = new List<string>();
        tried = looked;
        if (string.IsNullOrWhiteSpace(set)) return null;
        set = set.Trim();
        if (Path.IsPathRooted(set))
        {
            looked.Add(Path.GetFullPath(set));
        }
        else
        {
            string name = set.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            string prefix = BuildingsFolderName + Path.DirectorySeparatorChar;
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) name = name[prefix.Length..];
            foreach (string root in roots)
            {
                string dir = Path.GetFullPath(Path.Combine(root, BuildingsFolderName, name));
                if (!looked.Contains(dir, StringComparer.OrdinalIgnoreCase)) looked.Add(dir);
            }
        }
        return looked.FirstOrDefault(dir => File.Exists(Path.Combine(dir, "manifest.json")));
    }

    /// <summary>
    /// Each site folder (<c>&lt;root&gt;\sitegen\&lt;site&gt;</c>) holding <paramref name="fileName"/>, by site name; a site in an
    /// earlier root hides the same site in a later one (the mod's own Sites before the data root).
    /// </summary>
    public static IReadOnlyList<string> SiteFiles(IEnumerable<string> roots, string fileName)
    {
        var found = new List<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in roots)
        {
            string sitegen = Path.Combine(root, "sitegen");
            if (!Directory.Exists(sitegen)) continue;
            IEnumerable<string> folders;
            try { folders = Directory.EnumerateDirectories(sitegen).Order(StringComparer.OrdinalIgnoreCase).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (string folder in folders)
            {
                string path = Path.Combine(folder, fileName);
                if (File.Exists(path) && names.Add(Path.GetFileName(folder))) found.Add(path);
            }
        }
        return found;
    }
}
