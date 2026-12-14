using System.Reflection;
using System.Text;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA;
using KSA.Rendering;
using KSA.Rendering.Water.Rendering;
using RenderCore;
using RenderCore.Shaders;

namespace EarthStream.Shader;

/// <summary>
/// Puts the spliced Ocean.frag (research 09 §5.4, <see cref="OceanFragPatch"/>) in place of Core's, the way
/// <see cref="PlanetShaderSwap"/> does for Planet.frag: a prefix on the OceanRenderer constructor, which builds its
/// stages from ModLibrary.Get&lt;ShaderReference&gt;("OceanFrag") (KSAsource 325050, 325059), and the
/// ShaderReference.DoLoad pair for shader reloads.
/// </summary>
/// <remarks>
/// It belongs to the heights, not to the imagery: it does not read or trip <see cref="FailSoft"/>. Any problem
/// (anchor missing, compile error, another mod owning OceanFrag, an exception in a hook) leaves or puts back the
/// stock module and is logged; the far-ocean mask is then stock and the heights still arm. Module ownership follows
/// PlanetShaderSwap: only modules we created or displaced are destroyed, never one DoLoad already destroyed or one a
/// reference still holds, and always through the game's retire queue.
/// </remarks>
internal static class OceanShaderSwap
{
    private const string CoreModId = "Core";

    private static string _library = "";
    private static Action<ShaderReference, VkShaderModule?>? _setShader;
    private static VkShaderModule? _ours;
    private static ShaderReference? _swapped;
    private static VkShaderModule? _heldStock;
    private static bool _rendererSeen;
    private static bool _off;
    private static string? _failedKey;

    internal readonly record struct ReloadState(bool IsOceanFrag, VkShaderModule? AboutToBeDestroyed);

    public static string Status { get; private set; } = "not installed";

    public static bool IsActive =>
        _ours is VkShaderModule ours && _swapped?.Shader is VkShaderModule current && current.VkHandle == ours.VkHandle;

    public static bool Install(Harmony harmony, string library)
    {
        _library = library;
        MethodInfo? setter = AccessTools.PropertySetter(typeof(ShaderReference), nameof(ShaderReference.Shader));
        ConstructorInfo[] ctors = AccessTools.GetDeclaredConstructors(typeof(OceanRenderer)).Where(c => !c.IsStatic).ToArray();
        MethodInfo? doLoad = AccessTools.DeclaredMethod(typeof(ShaderReference), "DoLoad", Type.EmptyTypes);
        if (setter == null || ctors.Length != 1 || doLoad == null)
        {
            Status = "stock (game changed: hook targets not found)";
            Log.Warning($"Ocean shader hooks not installed: Shader setter {(setter != null ? "found" : "missing")}, "
                        + $"{ctors.Length} OceanRenderer constructor(s) (expected 1), DoLoad {(doLoad != null ? "found" : "missing")}. The far-ocean mask stays stock.");
            return false;
        }
        _setShader = AccessTools.MethodDelegate<Action<ShaderReference, VkShaderModule?>>(setter);
        harmony.Patch(doLoad,
            prefix: new HarmonyMethod(typeof(OceanShaderSwap), nameof(DoLoadPrefix)),
            postfix: new HarmonyMethod(typeof(OceanShaderSwap), nameof(DoLoadPostfix)));
        harmony.Patch(ctors[0], prefix: new HarmonyMethod(typeof(OceanShaderSwap), nameof(RendererCtorPrefix)));
        Status = "stock (waiting for the ocean renderer)";
        return true;
    }

    private static void RendererCtorPrefix()
    {
        if (_off)
            return;
        try
        {
            _rendererSeen = true;
            EnsureSwapped("ocean renderer created");
        }
        catch (Exception ex)
        {
            SwitchOff("OceanRenderer constructor prefix", ex);
        }
    }

    private static void DoLoadPrefix(ShaderReference __instance, out ReloadState __state)
    {
        __state = default;
        if (_off)
            return;
        try
        {
            if (__instance.Id == OceanFragPatch.ShaderId)
                __state = new ReloadState(true, __instance.Shader);
        }
        catch (Exception ex)
        {
            SwitchOff("ShaderReference.DoLoad prefix (OceanFrag)", ex);
        }
    }

    private static void DoLoadPostfix(ShaderReference __instance, ReloadState __state)
    {
        if (_off || !__state.IsOceanFrag || !_rendererSeen)
            return;
        try
        {
            // DoLoad destroyed the module the reference held (ours while swapped); release the rest and splice the new text.
            ReleaseSwap(alreadyDestroyed: __state.AboutToBeDestroyed);
            _failedKey = null;
            EnsureSwapped("Ocean.frag reloaded");
        }
        catch (Exception ex)
        {
            SwitchOff("ShaderReference.DoLoad postfix (OceanFrag)", ex);
        }
    }

    private static void EnsureSwapped(string reason)
    {
        if (IsActive || _off)
            return;
        if (_ours != null || _heldStock != null)
            ReleaseSwap(alreadyDestroyed: null);

        ShaderReference? reference = TryGetReference();
        if (reference == null)
        {
            Status = "stock (OceanFrag not registered)";
            Log.WarnOnce("no-oceanfrag", "No OceanFrag shader is registered; the far-ocean mask stays stock.");
            return;
        }
        if (reference.Shader is not VkShaderModule stock || stock.IsNull())
        {
            Status = "stock (OceanFrag not compiled yet)";
            return; // DoLoad's postfix comes back here once it is
        }
        string? owner = reference.Mod?.Id;
        if (owner != CoreModId)
        {
            Status = $"stock (OceanFrag comes from mod '{owner}')";
            Log.WarnOnce("oceanfrag-owner", $"OceanFrag is supplied by mod '{owner}', not {CoreModId}; EarthStream leaves it alone and the far-ocean mask stays stock.");
            return;
        }

        string path = Path.GetFullPath(reference.ModPath);
        string stockText = File.ReadAllText(path);
        string key = $"{stockText.GetHashCode()}|{_library.GetHashCode()}";
        if (key == _failedKey)
            return;
        SpliceResult splice = OceanFragPatch.Build(stockText, _library);
        if (!splice.Ok)
        {
            _failedKey = key;
            Status = "stock (Ocean.frag anchors not found)";
            Log.Warning($"Ocean.frag at {path} did not splice ({reason}); the far-ocean mask stays stock:\n  " + string.Join("\n  ", splice.Errors));
            return;
        }

        global::Core.Renderer renderer = Program.GetRenderer() ?? throw new InvalidOperationException("no renderer");
        VkShaderModule ours;
        try
        {
            using CompileOptions options = ShaderCompilerResolve.GetCompileOptionsWithIncludeCallback();
            ours = ShaderModuleUtils.FromString(renderer.Device, Encoding.UTF8.GetBytes(splice.Source!), VkShaderStageFlags.FragmentBit,
                options, NativeText.Utf8Z(path));
        }
        catch (ShaderException ex)
        {
            _failedKey = key;
            Status = "stock (spliced Ocean.frag did not compile)";
            Log.Warning($"Spliced Ocean.frag did not compile ({reason}); the far-ocean mask stays stock. Run tools/ShaderCheck to reproduce:\n{ex.Message}");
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
        Status = "active";
        Log.Info($"Ocean.frag swapped for the EarthStream ocean-mask splice ({reason}).");
    }

    /// <summary>Puts Core's module back and releases ours. Pipelines already built from ours keep drawing: with no handle in the UBO they are stock.</summary>
    public static void Restore()
    {
        if (IsActive && _heldStock is VkShaderModule stock)
        {
            _setShader!(_swapped!, stock);
            _heldStock = null; // Core's again
            Log.Info("Ocean.frag restored to stock.");
        }
        ReleaseSwap(alreadyDestroyed: null);
        if (Status == "active")
            Status = "stock (restored)";
    }

    private static void SwitchOff(string where, Exception ex)
    {
        _off = true;
        Status = "stock (error)";
        Log.Error($"{where} threw; the ocean shader swap is off for this session and the far-ocean mask is stock. The heights are not affected. {ex}");
        try
        {
            Restore();
            Status = "stock (error)";
        }
        catch (Exception restoreEx)
        {
            Log.Warning($"Restoring Ocean.frag after that error failed too: {restoreEx.Message}");
        }
    }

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
            return ModLibrary.Get<ShaderReference>(OceanFragPatch.ShaderId);
        }
        catch (NullReferenceException)
        {
            return null; // ModLibrary.Get throws when the id is not registered
        }
    }
}
