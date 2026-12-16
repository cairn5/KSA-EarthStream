namespace EarthStream.Shader;

/// <summary>
/// Shadows for buildings that are dissolving in. The game draws part shadows with a vertex shader alone; here it also hands on the
/// instance's state bits, and a small fragment shader drops the same share of texels as <see cref="PartGlowPatch"/> drops pixels.
/// The game's soft shadow filter makes a light shadow of that. Pure text, shared with tools/ShaderCheck.
/// </summary>
public static class BuildingShadowPatch
{
    public const string VertexId = "ShadowPassNoPushCSM";
    public const string VertexCorePath = "Shaders/ShadowPassNoPushCSM.vert";

    public static readonly string Fragment = """
        #version 450
        layout(location = 0) in flat uint inStateFlags;
        void main()
        {

        """.Replace("\r\n", "\n") + PartGlowPatch.FadeText.Replace("\r\n", "\n") + "\n}\n";

    public static SpliceResult BuildVertex(string stockText) => ShaderSplicer.Splice(stockText,
    [
        new SpliceAnchor("state out", "layout (location = 0) in vec3 inPos;", SplicePosition.After, "layout(location = 0) out flat uint esStateFlags; // EarthStream"),
        new SpliceAnchor("state", "mat4 worldMatrix = InstanceStorage.Data[gl_InstanceIndex].WorldMatrix;", SplicePosition.After,
            "    esStateFlags = uint(InstanceStorage.Data[gl_InstanceIndex].Highlighted); // EarthStream"),
    ]);
}
