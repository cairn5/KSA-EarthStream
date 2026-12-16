using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using KSA;

namespace EarthStream;

/// <summary>
/// Times the game's main-thread waits for its job schedulers (<see cref="FrameProbe.GameWaitMs"/>). Those threads run at
/// up to below-normal priority, so busy threads of ours show up here and nowhere else. Installed only with
/// <c>frameProbe = true</c>.
/// </summary>
internal static class GameWaitProbe
{
    private static int _mainThread;

    public static void Install(Harmony harmony)
    {
        MethodInfo? wait = typeof(JobSystems).GetField("OrbitSolvers")?.FieldType.GetMethod("Wait", Type.EmptyTypes);
        if (wait == null)
        {
            Log.Warning("Frame probe: JobScheduler.Wait not found; waits for the game's job threads are not timed.");
            return;
        }
        _mainThread = Environment.CurrentManagedThreadId;
        harmony.Patch(wait, prefix: new HarmonyMethod(typeof(GameWaitProbe), nameof(WaitPrefix)), postfix: new HarmonyMethod(typeof(GameWaitProbe), nameof(WaitPostfix)));
    }

    private static void WaitPrefix(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void WaitPostfix(long __state)
    {
        if (Environment.CurrentManagedThreadId == _mainThread)
            FrameProbe.GameWaitMs += Stopwatch.GetElapsedTime(__state).TotalMilliseconds;
    }
}
