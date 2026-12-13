using System.Runtime.CompilerServices;
using EarthStream.Shader;

namespace EarthStream.ShaderCheck;

/// <summary>
/// Offline gate for EarthStream shader changes. For each variant it builds the Planet.frag text exactly as the mod
/// does (same splice code, same library file) and compiles it with the game's shaderc and include callback.
/// Exit code 0 only if every requested check passed.
/// </summary>
internal static class Program
{
    private const string Usage = """
        ShaderCheck: compile the EarthStream-spliced Core Planet.frag offline with the game's shaderc.

        Options (one or two leading dashes):
          ksa DIR        game install (default: the KsaDir the tool was built with)
          mod DIR        EarthStream mod folder holding Shaders/EarthStream.glsl (default: the repo's mod/)
          variant NAME   all | stock | passthrough | overlays | vt   (default: all)
          dump DIR       also write each variant's source to DIR/Planet.<variant>.frag
          selftest       run the pure checks (layout, anchors, cube faces, precision, streaming) as well
          pyramid DIR    layer root for the streaming self-test (default: D:\KSAData\pyramid; skipped if absent)
          help           this text
        """;

    private static int Main(string[] args)
    {
        Options? options = Options.Parse(args, out string? error);
        if (options == null)
        {
            Console.Error.WriteLine(error);
            Console.Error.WriteLine(Usage);
            return 2;
        }
        if (options.Help)
        {
            Console.WriteLine(Usage);
            return 0;
        }

        if (!File.Exists(Path.Combine(options.KsaDir, "Brutal.ShaderC.dll")))
        {
            Console.Error.WriteLine($"No Brutal.ShaderC.dll in '{options.KsaDir}'. Pass the game folder with 'ksa DIR'.");
            return 2;
        }
        // Must run before any method that touches a game type is JIT-compiled.
        GameAssemblies.Install(options.KsaDir);
        return Run(options);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(Options options)
    {
        int failures = 0;
        if (options.SelfTest)
            failures += SelfTest.Run(options);

        string corePlanetFrag = Path.GetFullPath(Path.Combine(options.KsaDir, "Content", "Core", PlanetFragPatch.CoreRelativePath));
        string libraryPath = Path.Combine(options.ModDir, PlanetFragPatch.LibraryRelativePath);
        if (!File.Exists(corePlanetFrag) || !File.Exists(libraryPath))
        {
            Console.Error.WriteLine($"Missing input: {(File.Exists(corePlanetFrag) ? libraryPath : corePlanetFrag)}");
            return 1;
        }
        string stock = File.ReadAllText(corePlanetFrag);
        string library = File.ReadAllText(libraryPath);
        Console.WriteLine($"Core Planet.frag: {corePlanetFrag}");
        Console.WriteLine($"Library:          {Path.GetFullPath(libraryPath)}");

        foreach (string variant in options.Variants)
        {
            string? source = variant switch
            {
                "stock" => stock,
                "passthrough" => SpliceOrReport(stock, library, ShaderVariant.Passthrough),
                "overlays" => SpliceOrReport(stock, library, ShaderVariant.DebugOverlays),
                "vt" => SpliceOrReport(stock, library, ShaderVariant.Streaming),
                _ => null,
            };
            if (source == null)
            {
                failures++;
                continue;
            }

            if (options.DumpDir != null)
            {
                Directory.CreateDirectory(options.DumpDir);
                File.WriteAllText(Path.Combine(options.DumpDir, $"Planet.{variant}.frag"), source);
            }

            // The game adds RAY_QUERIES_SUPPORTED on GPUs with ray queries, so check both configurations.
            foreach (bool rayQueries in new[] { false, true })
            {
                ShaderCompileResult result = GameShaderCompiler.CompileFragment(source, corePlanetFrag, rayQueries);
                string label = $"{variant,-12} rayQueries={(rayQueries ? "on " : "off")}";
                if (result.Ok)
                {
                    Console.WriteLine($"PASS  {label}  {result.SpirvBytes,7} bytes SPIR-V{(result.Warnings > 0 ? $", {result.Warnings} warning(s)" : "")}");
                    if (result.Warnings > 0 && result.Messages.Length > 0)
                        Console.WriteLine(Indent(result.Messages));
                }
                else
                {
                    failures++;
                    Console.WriteLine($"FAIL  {label}  {result.Status}");
                    Console.WriteLine(Indent(result.Messages));
                    PrintContext(source, result.Messages);
                }
            }
        }

        Console.WriteLine(failures == 0 ? "ShaderCheck: all checks passed." : $"ShaderCheck: {failures} check(s) failed.");
        return failures == 0 ? 0 : 1;
    }

    private static string? SpliceOrReport(string stock, string library, ShaderVariant variant)
    {
        SpliceResult splice = PlanetFragPatch.Build(stock, library, variant);
        if (splice.Ok)
            return splice.Source;
        Console.WriteLine($"FAIL  splice {variant}: the mod would keep the stock shader");
        foreach (string e in splice.Errors)
            Console.WriteLine("      " + e);
        return null;
    }

    private static string Indent(string text) =>
        string.Join('\n', text.TrimEnd().Split('\n').Select(l => "      " + l.TrimEnd('\r')));

    /// <summary>shaderc reports errors in the main file as "name:LINE: error"; show those lines of the spliced text.</summary>
    private static void PrintContext(string source, string messages)
    {
        string[] lines = source.Replace("\r\n", "\n").Split('\n');
        var shown = new HashSet<int>();
        foreach (string message in messages.Split('\n'))
        {
            string[] parts = message.Split(':');
            // "C:\...\Planet.frag:123: error: ..." splits as [drive, path, line, ...]
            for (int i = 1; i < parts.Length; i++)
            {
                if (!parts[i - 1].EndsWith("Planet.frag", StringComparison.OrdinalIgnoreCase) || !int.TryParse(parts[i].Trim(), out int line))
                    continue;
                if (!shown.Add(line))
                    break;
                for (int l = Math.Max(1, line - 2); l <= Math.Min(lines.Length, line + 2); l++)
                    Console.WriteLine($"      {(l == line ? ">" : " ")}{l,5}: {lines[l - 1]}");
                break;
            }
        }
    }
}

internal sealed class Options
{
    public string KsaDir { get; private set; } = GameAssemblies.BuildDefault("KsaDir") ?? @"C:\Program Files\Ahwoo\Games\Kitten Space Agency";
    public string ModDir { get; private set; } = GameAssemblies.BuildDefault("ModFolder") ?? "mod";
    public static readonly string[] AllVariants = ["stock", "passthrough", "overlays", "vt"];

    public List<string> Variants { get; private set; } = [.. AllVariants];
    public string PyramidDir { get; private set; } = @"D:\KSAData\pyramid";
    public string? DumpDir { get; private set; }
    public bool SelfTest { get; private set; }
    public bool Help { get; private set; }

    public static Options? Parse(string[] args, out string? error)
    {
        var o = new Options();
        error = null;
        for (int i = 0; i < args.Length; i++)
        {
            string key = args[i].TrimStart('-').ToLowerInvariant();
            string? Next()
            {
                if (i + 1 < args.Length)
                    return args[++i];
                return null;
            }

            switch (key)
            {
                case "ksa":
                    o.KsaDir = Next() ?? "";
                    break;
                case "mod":
                    o.ModDir = Next() ?? "";
                    break;
                case "dump":
                    o.DumpDir = Next();
                    break;
                case "variant":
                    string v = (Next() ?? "").ToLowerInvariant();
                    if (v == "all")
                        o.Variants = [.. AllVariants];
                    else if (AllVariants.Contains(v))
                        o.Variants = [v];
                    else
                    {
                        error = $"Unknown variant '{v}'.";
                        return null;
                    }
                    break;
                case "pyramid":
                    o.PyramidDir = Next() ?? "";
                    break;
                case "selftest":
                    o.SelfTest = true;
                    break;
                case "help" or "h" or "?":
                    o.Help = true;
                    break;
                default:
                    error = $"Unknown option '{args[i]}'.";
                    return null;
            }
        }
        if (string.IsNullOrEmpty(o.KsaDir) || string.IsNullOrEmpty(o.ModDir))
        {
            error = "'ksa' and 'mod' need a folder.";
            return null;
        }
        return o;
    }
}
