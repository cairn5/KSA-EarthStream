using System.Collections.Concurrent;
using Brutal.Logging;

namespace EarthStream;

/// <summary>EarthStream lines in the game's own log, prefixed so they are easy to grep.</summary>
internal static class Log
{
    private const string Prefix = "[EarthStream] ";
    private static readonly ConcurrentDictionary<string, byte> Once = new();

    public static void Info(string message) => DefaultCategory.Log.Info($"{Prefix}{message}");

    public static void Warning(string message) => DefaultCategory.Log.Warning($"{Prefix}{message}");

    public static void Error(string message) => DefaultCategory.Log.Error($"{Prefix}{message}");

    /// <summary>Per-frame code paths report a problem once per key instead of every frame.</summary>
    public static void WarnOnce(string key, string message)
    {
        if (Once.TryAdd(key, 0))
            Warning(message);
    }
}
