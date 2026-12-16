using System.Buffers;

namespace EarthStream.Bake;

/// <summary>
/// Work arrays borrowed for one piece of work and handed back together. The baker's windows are megabytes each; made new
/// every time they come to a gigabyte a second, and the garbage collector holds the whole game still while it gives that
/// memory back to Windows. Arrays come zeroed, as new ones do, but may be LONGER than asked for: use the size, never
/// <c>Length</c>. Nothing borrowed may be kept after <see cref="Dispose"/>, and no task may still be writing to it.
/// </summary>
public sealed class Scratch : IDisposable
{
    private readonly List<(Array Array, Action<Array> Return)> _lent = [];
    private bool _disposed;

    public float[] Floats(int n) => Rent<float>(n);
    public double[] Doubles(int n) => Rent<double>(n);
    public bool[] Bools(int n) => Rent<bool>(n);
    public byte[] Bytes(int n) => Rent<byte>(n);

    private T[] Rent<T>(int n)
    {
        T[] a = ArrayPool<T>.Shared.Rent(n);
        Array.Clear(a, 0, n);
        lock (_lent)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _lent.Add((a, Back<T>.Return));
        }
        return a;
    }

    public void Dispose()
    {
        lock (_lent)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var (a, back) in _lent) back(a);
            _lent.Clear();
        }
    }

    private static class Back<T>
    {
        public static readonly Action<Array> Return = a => ArrayPool<T>.Shared.Return((T[])a);
    }
}
