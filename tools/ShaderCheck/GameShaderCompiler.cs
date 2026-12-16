using System.Text;
using Brutal.ShaderCApi;
using Brutal.VulkanApi.Abstractions;
using EarthStream.Shader;
using RenderCore;
using RenderCore.Shaders;

namespace EarthStream.ShaderCheck;

internal sealed record ShaderCompileResult(bool Ok, string Status, string Messages, long SpirvBytes, long Warnings, byte[] Spirv);

/// <summary>
/// The compile step of ShaderModuleUtils.FromString without the Vulkan module: the same static shaderc compiler,
/// the same default options the game sets up at boot (Vulkan 1.4 / SPIR-V 1.6), and the same include callback.
/// </summary>
internal static class GameShaderCompiler
{
    static GameShaderCompiler()
    {
        // The game calls Init(VERSION_1_4, rayQueriesSupported) at boot. Ray queries are added per compile below
        // instead, so one process can check both configurations.
        ShaderModuleUtils.Init(VulkanHelpers.Api.VERSION_1_4, false);
    }

    /// <param name="debugName">The "file name" shaderc sees; relative includes resolve against its folder.</param>
    public static ShaderCompileResult CompileFragment(string source, string debugName, bool rayQueries, params string[] macros) =>
        Compile(source, debugName, rayQueries, ShaderKind.FragmentShader, [.. macros.Select(m => (m, ""))]);

    public static ShaderCompileResult CompileVertex(string source, string debugName, bool rayQueries, params string[] macros) =>
        Compile(source, debugName, rayQueries, ShaderKind.VertexShader, [.. macros.Select(m => (m, ""))]);

    /// <summary>A compute shader with extra macros (e.g. SNAP_TO_MESH), as ComputePipelineWrapper.BuildPipeline compiles it.</summary>
    public static ShaderCompileResult CompileCompute(string source, string debugName, bool rayQueries, params string[] macros) =>
        Compile(source, debugName, rayQueries, ShaderKind.ComputeShader, [.. macros.Select(m => (m, ""))]);

    /// <summary>A compute shader with valued macros (e.g. SPARSE_TEXTURES_SET 6); an empty value defines the bare name.</summary>
    public static ShaderCompileResult CompileCompute(string source, string debugName, bool rayQueries, (string Name, string Value)[] defines) =>
        Compile(source, debugName, rayQueries, ShaderKind.ComputeShader, defines);

    private static ShaderCompileResult Compile(string source, string debugName, bool rayQueries, ShaderKind kind, (string Name, string Value)[] macros)
    {
        using CompileOptions options = ShaderCompilerResolve.GetCompileOptionsWithIncludeCallback();
        if (rayQueries)
            options.AddMacroDefinition("RAY_QUERIES_SUPPORTED"u8, ReadOnlySpan<byte>.Empty);
        foreach ((string macro, string value) in macros)
            options.AddMacroDefinition(Encoding.UTF8.GetBytes(macro), Encoding.UTF8.GetBytes(value));

        byte[] code = Encoding.UTF8.GetBytes(source);
        byte[] name = NativeText.Utf8Z(debugName);
        using CompilationResult result = ShaderModuleUtils.Compiler.CompileIntoSpv(code, kind, name, "main"u8, options);
        CompilationStatus status = result.GetCompilationStatus();
        return new ShaderCompileResult(
            status == CompilationStatus.Success,
            status.ToString(),
            result.GetErrorMessage() ?? "",
            (long)result.GetLength().Value,
            (long)result.GetNumWarnings().Value,
            status == CompilationStatus.Success ? CopySpirv(result) : []);
    }

    private static unsafe byte[] CopySpirv(CompilationResult result) =>
        new ReadOnlySpan<byte>(result.GetBytes(), checked((int)result.GetLength().Value)).ToArray();
}
