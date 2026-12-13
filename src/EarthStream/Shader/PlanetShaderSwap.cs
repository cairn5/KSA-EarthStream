using System.Reflection;
using System.Text;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA;
using KSA.Rendering;
using RenderCore;
using RenderCore.Shaders;

namespace EarthStream.Shader;

/// <summary>
/// Puts the spliced Planet.frag in place of Core's and keeps it there.
/// </summary>
/// <remarks>
/// Hooks (research 01, section 1, hooks #3 and #4):
/// <list type="bullet">
/// <item>Prefix on the PlanetRenderer constructor, which builds its shader stages from
/// ModLibrary.Get&lt;ShaderReference&gt;("PlanetFrag").Shader. Swapping the reference's module before that line means
/// both the plain and the tessellation pipelines use ours. The constructor runs again on every system swap; the
/// swap is then already in place and nothing is recompiled.</item>
/// <item>Prefix and postfix on ShaderReference.DoLoad (shader reload), filtered to PlanetFrag. DoLoad recompiles the
/// stock file and destroys the module it replaces. The prefix notes which module that is; the postfix releases
/// whatever of ours DoLoad did not already destroy and splices again from the new stock text.</item>
/// </list>
/// Module ownership: EarthStream destroys only modules it created or displaced, only once no ShaderReference holds
/// them, never one DoLoad has already destroyed, and always through the game's retire queue. A renderer never
/// needs a module after building its pipelines (its stage lists do not own modules and are rebuilt from the
/// references before every pipeline build), so this is safe while our pipelines still draw.
/// Anything unexpected (patch target missing, anchor missing, compile error, another mod owning PlanetFrag) is
/// logged and leaves the stock shader in place; an exception inside a hook switches EarthStream off
/// (<see cref="FailSoft"/>).
/// </remarks>
internal static class PlanetShaderSwap
{
    private const string ShaderId = "PlanetFrag";
    private const string CoreModId = "Core";

    private static string _library = "";
    private static ShaderVariant _variant;
    private static Action<ShaderReference, VkShaderModule?>? _setShader;

    /// <summary>Our compiled module while it is the reference's Shader.</summary>
    private static VkShaderModule? _ours;

    /// <summary>The PlanetFrag reference we swapped; cached because <see cref="IsActive"/> runs per viewport per frame.</summary>
    private static ShaderReference? _swapped;

    /// <summary>
    /// Set by the first renderer construction. DoLoad also runs during boot asset loading (possibly off the main
    /// thread, before a renderer exists); until the renderer asks for its stages there is nothing to re-apply.
    /// </summary>
    private static bool _rendererSeen;

    /// <summary>Core's module that ours displaced; kept so <see cref="Restore"/> can put it back.</summary>
    private static VkShaderModule? _heldStock;

    /// <summary>Splice inputs that already failed, so a failing splice is reported once, not on every system swap.</summary>
    private static string? _failedKey;

    /// <summary>What DoLoad's prefix saw just before DoLoad replaced (and destroyed) the reference's module.</summary>
    internal readonly record struct ReloadState(bool IsPlanetFrag, VkShaderModule? AboutToBeDestroyed);

    /// <summary>One line for the EarthStream window and the log.</summary>
    public static string Status { get; private set; } = "not installed";

    public static bool IsActive
    {
        get
        {
            if (_ours is not VkShaderModule ours || _swapped == null)
                return false;
            return _swapped.Shader is VkShaderModule current && current.VkHandle == ours.VkHandle;
        }
    }

    /// <summary>
    /// True once our module has been in place at least once this session. From then on a pipeline built from it may
    /// still be drawing even after a restore, so the parameter channel keeps its block valid (see ParamsChannel).
    /// </summary>
    public static bool EverActive { get; private set; }

    /// <summary>Installs the hooks. Both must install, since a swap that DoLoad cannot see would leave a dead handle.</summary>
    public static bool Install(Harmony harmony, string library, ShaderVariant variant)
    {
        _library = library;
        _variant = variant;

        MethodInfo? setter = AccessTools.PropertySetter(typeof(ShaderReference), nameof(ShaderReference.Shader));
        ConstructorInfo[] ctors = AccessTools.GetDeclaredConstructors(typeof(PlanetRenderer)).Where(c => !c.IsStatic).ToArray();
        MethodInfo? doLoad = AccessTools.DeclaredMethod(typeof(ShaderReference), "DoLoad", Type.EmptyTypes);
        if (setter == null || ctors.Length != 1 || doLoad == null)
        {
            Status = "stock (game changed: hook targets not found)";
            Log.Warning($"Planet shader hooks not installed: Shader setter {(setter != null ? "found" : "missing")}, "
                        + $"{ctors.Length} PlanetRenderer constructor(s) (expected 1), DoLoad {(doLoad != null ? "found" : "missing")}. Planet.frag stays stock.");
            return false;
        }
        _setShader = AccessTools.MethodDelegate<Action<ShaderReference, VkShaderModule?>>(setter);

        harmony.Patch(doLoad,
            prefix: new HarmonyMethod(typeof(PlanetShaderSwap), nameof(DoLoadPrefix)),
            postfix: new HarmonyMethod(typeof(PlanetShaderSwap), nameof(DoLoadPostfix)));
        harmony.Patch(ctors[0], prefix: new HarmonyMethod(typeof(PlanetShaderSwap), nameof(RendererCtorPrefix)));
        Status = "stock (waiting for the planet renderer)";
        return true;
    }

    private static void RendererCtorPrefix()
    {
        if (FailSoft.Disabled)
            return;
        try
        {
            _rendererSeen = true;
            EnsureSwapped("planet renderer created");
        }
        catch (Exception ex)
        {
            Status = "stock (error)";
            FailSoft.Trip("PlanetRenderer constructor prefix (Planet.frag swap)", ex);
        }
    }

    private static void DoLoadPrefix(ShaderReference __instance, out ReloadState __state)
    {
        __state = default;
        if (FailSoft.Disabled)
            return;
        try
        {
            if (__instance.Id == ShaderId)
                __state = new ReloadState(true, __instance.Shader);
        }
        catch (Exception ex)
        {
            FailSoft.Trip("ShaderReference.DoLoad prefix (PlanetFrag)", ex);
        }
    }

    private static void DoLoadPostfix(ShaderReference __instance, ReloadState __state)
    {
        if (FailSoft.Disabled || !__state.IsPlanetFrag || !_rendererSeen)
            return;
        try
        {
            // DoLoad destroyed the module the reference held (ours while swapped). Release the rest of ours: the
            // displaced stock module, now superseded by the fresh compile, and ours if DoLoad did not take it.
            ReleaseSwap(alreadyDestroyed: __state.AboutToBeDestroyed);
            _failedKey = null; // the stock text may have changed, so a failed splice is worth another try
            EnsureSwapped("Planet.frag reloaded");
        }
        catch (Exception ex)
        {
            Status = "stock (error)";
            FailSoft.Trip("ShaderReference.DoLoad postfix (PlanetFrag)", ex);
        }
    }

    /// <summary>Compiles the splice for the current stock Planet.frag and swaps it in, unless it already is.</summary>
    private static void EnsureSwapped(string reason)
    {
        if (IsActive || FailSoft.Disabled)
            return;

        // Our bookkeeping names modules that are no longer in place (something replaced the reference's module
        // without going through DoLoad). Release them before a new swap overwrites the fields.
        if (_ours != null || _heldStock != null)
            ReleaseSwap(alreadyDestroyed: null);

        ShaderReference? reference = TryGetReference();
        if (reference == null)
        {
            Status = "stock (PlanetFrag not registered)";
            Log.WarnOnce("no-planetfrag", "No PlanetFrag shader is registered; Planet.frag stays stock.");
            return;
        }
        if (reference.Shader is not VkShaderModule stock || stock.IsNull())
        {
            Status = "stock (PlanetFrag not compiled yet)";
            return; // DoLoad's postfix comes back here once it is
        }

        // Research D1: another mod (e.g. the GEE mod) supplying PlanetFrag would fight over the same anchors.
        string? owner = reference.Mod?.Id;
        if (owner != CoreModId)
        {
            Status = $"stock (PlanetFrag comes from mod '{owner}')";
            Log.WarnOnce("planetfrag-owner", $"PlanetFrag is supplied by mod '{owner}', not {CoreModId}; EarthStream leaves it alone.");
            return;
        }

        string path = Path.GetFullPath(reference.ModPath);
        string stockText = File.ReadAllText(path);
        string key = $"{_variant}|{stockText.GetHashCode()}|{_library.GetHashCode()}";
        if (key == _failedKey)
            return;

        SpliceResult splice = PlanetFragPatch.Build(stockText, _library, _variant);
        if (!splice.Ok)
        {
            _failedKey = key;
            Status = "stock (Planet.frag anchors not found)";
            Log.Warning($"Planet.frag at {path} did not splice ({reason}); it stays stock:\n  " + string.Join("\n  ", splice.Errors));
            return;
        }

        global::Core.Renderer renderer = Program.GetRenderer() ?? throw new InvalidOperationException("no renderer");
        VkShaderModule ours;
        try
        {
            using CompileOptions options = ShaderCompilerResolve.GetCompileOptionsWithIncludeCallback();
            // The debug name doubles as the source path shaderc resolves #include "../Common/..." against.
            ours = ShaderModuleUtils.FromString(renderer.Device, Encoding.UTF8.GetBytes(splice.Source!), VkShaderStageFlags.FragmentBit,
                options, NativeText.Utf8Z(path));
        }
        catch (ShaderException ex)
        {
            _failedKey = key;
            Status = "stock (spliced Planet.frag did not compile)";
            Log.Warning($"Spliced Planet.frag did not compile ({reason}); it stays stock. Run tools/ShaderCheck to reproduce:\n{ex.Message}");
            return;
        }

        try
        {
            _setShader!(reference, ours);
        }
        catch
        {
            RetireModule(ours); // never referenced by anything
            throw;
        }
        _heldStock = stock;
        _ours = ours;
        _swapped = reference;
        EverActive = true;
        Status = $"active ({_variant})";
        Log.Info($"Planet.frag swapped for the EarthStream splice ({_variant}, {reason}).");
    }

    /// <summary>
    /// Puts Core's module back and releases ours. Pipelines already built from ours keep drawing until the renderer
    /// rebuilds them; they no longer need the module itself, and the parameter channel keeps feeding them an
    /// "EarthStream off" block, so they draw stock colours meanwhile.
    /// </summary>
    public static void Restore()
    {
        if (IsActive && _heldStock is VkShaderModule stock)
        {
            _setShader!(_swapped!, stock);
            _heldStock = null; // Core's again
            Log.Info("Planet.frag restored to stock.");
        }
        ReleaseSwap(alreadyDestroyed: null);
        Status = FailSoft.Disabled ? "stock (EarthStream off after an error)" : "stock (restored)";
    }

    /// <summary>
    /// Forgets the swap and queues our modules for destruction: each one unless DoLoad has already destroyed it
    /// (<paramref name="alreadyDestroyed"/>) or a ShaderReference still holds it.
    /// </summary>
    private static void ReleaseSwap(VkShaderModule? alreadyDestroyed)
    {
        VkShaderModule? ours = _ours, held = _heldStock;
        ShaderReference? swapped = _swapped;
        _ours = null;
        _heldStock = null;
        _swapped = null;

        VkShaderModule? inUse = swapped?.Shader;
        VkShaderModule? registered = TryGetReference()?.Shader;
        foreach (VkShaderModule? module in new[] { ours, held })
        {
            if (module is not VkShaderModule m || m.IsNull())
                continue;
            if (Same(m, alreadyDestroyed) || Same(m, inUse) || Same(m, registered))
                continue;
            RetireModule(m);
        }
    }

    private static bool Same(VkShaderModule a, VkShaderModule? b) => b is VkShaderModule other && other.VkHandle == a.VkHandle;

    /// <summary>Destroys a module once no frame in flight can be building with it (the game's retire queue).</summary>
    private static void RetireModule(VkShaderModule module)
    {
        if (Program.GetRenderer() == null)
            return; // shutting down: the device goes with the process
        RetiredResourceQueue.Retire(new ModuleRelease(module));
    }

    private sealed class ModuleRelease(VkShaderModule module) : IDisposable
    {
        public void Dispose() => Program.GetRenderer()?.Device.DestroyShaderModule(module, null);
    }

    private static ShaderReference? TryGetReference()
    {
        try
        {
            return ModLibrary.Get<ShaderReference>(ShaderId);
        }
        catch (NullReferenceException)
        {
            return null; // ModLibrary.Get throws when the id is not registered
        }
    }
}
