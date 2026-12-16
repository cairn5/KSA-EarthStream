using System.Text;

namespace EarthStream.Shader;

/// <summary>UTF-8 helpers for the game's shaderc wrapper.</summary>
public static class NativeText
{
    /// <summary>
    /// UTF-8 bytes with a trailing NUL. Brutal's RefString8 is a bare C-string pointer (shaderc reads names up to
    /// the first NUL), so names passed as spans must carry their own terminator.
    /// </summary>
    public static byte[] Utf8Z(string text)
    {
        int count = Encoding.UTF8.GetByteCount(text);
        byte[] bytes = new byte[count + 1];
        Encoding.UTF8.GetBytes(text, bytes);
        return bytes;
    }
}
