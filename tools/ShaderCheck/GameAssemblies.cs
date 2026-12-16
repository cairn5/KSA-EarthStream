using System.Reflection;
using System.Runtime.Loader;

namespace EarthStream.ShaderCheck;

/// <summary>
/// Loads the game's managed DLLs from the install folder. They are referenced with Private=false, so they are not
/// beside this tool; loading them from the install also makes Brutal.ShaderC find shaderc_shared.dll there,
/// because it loads the native library from its own assembly's folder.
/// </summary>
internal static class GameAssemblies
{
    private static string? _ksaDir;

    public static void Install(string ksaDir)
    {
        _ksaDir = ksaDir;
        AssemblyLoadContext.Default.Resolving += Resolve;
    }

    private static Assembly? Resolve(AssemblyLoadContext context, AssemblyName name)
    {
        if (_ksaDir == null || name.Name == null)
            return null;
        string path = Path.Combine(_ksaDir, name.Name + ".dll");
        return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
    }

    /// <summary>A build-time default stamped into this assembly by ShaderCheck.csproj.</summary>
    public static string? BuildDefault(string key) =>
        typeof(GameAssemblies).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == key)?.Value;
}
