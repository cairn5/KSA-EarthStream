using EarthStream.Core.Heights;

namespace EarthStream.Core.Tests;

public static class MeshHoldTests
{
    private static readonly double[] Distances = [double.PositiveInfinity, 12000, 1000, 250];

    private static int Fly(int held, double height)
    {
        int wanted = 0;
        for (int i = Distances.Length - 1; i >= 0 && wanted == 0; i--)
            if (height < Distances[i]) wanted = i;
        return MeshHold.Choose(held, wanted, height, i => Distances[i]);
    }

    [Test]
    public static void AFinerMeshIsTakenAtOnceAndLeftLate()
    {
        Assert.True(Fly(-1, 400) == 2 && Fly(2, 240) == 3, "down: at the game's own distance");
        Assert.True(Fly(3, 260) == 3 && Fly(3, 499) == 3 && Fly(3, 501) == 2, "up: at twice the distance");
        Assert.True(Fly(2, 1500) == 2 && Fly(2, 2100) == 1, "and so at each one");
        Assert.True(Fly(3, 1500) == 2, "a leap up passes over the finest, not over the next");
        Assert.True(Fly(1, 13900) == 1 && Fly(1, 14100) == 0, "high up by no more than the relief");
        Assert.True(Fly(3, 50000) == 0, "far off it is the game's choice");
        Assert.True(Fly(3, double.PositiveInfinity) == 0, "no ground below");
    }

    [Test]
    public static void ACanyonDoesNotSwapTheMesh()
    {
        int held = -1, swaps = 0;
        for (int i = 0; i < 400; i++)
        {
            int next = Fly(held, i / 20 % 2 == 0 ? 420 : 1700);
            if (held >= 0 && next != held) swaps++;
            held = next;
        }
        Assert.True(swaps == 0, $"{swaps} swaps");
    }
}
