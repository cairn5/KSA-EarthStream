using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace EarthStream.Bake.Tests;

/// <summary>Marks a public static, parameterless method as a test.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class TestAttribute : Attribute;

public sealed class AssertionException(string message) : Exception(message);

/// <summary>Tiny assertion set; failures carry the caller's expression text.</summary>
public static class Assert
{
    public static void True(bool condition, string? message = null, [CallerArgumentExpression(nameof(condition))] string? expr = null)
    {
        if (!condition) throw new AssertionException(message ?? $"expected true: {expr}");
    }

    public static void False(bool condition, string? message = null, [CallerArgumentExpression(nameof(condition))] string? expr = null)
    {
        if (condition) throw new AssertionException(message ?? $"expected false: {expr}");
    }

    public static void Equal<T>(T expected, T actual, string? message = null, [CallerArgumentExpression(nameof(actual))] string? expr = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new AssertionException($"{message ?? expr}: expected {expected}, got {actual}");
    }

    public static void Near(double expected, double actual, double tolerance, string? message = null, [CallerArgumentExpression(nameof(actual))] string? expr = null)
    {
        if (!(Math.Abs(expected - actual) <= tolerance))
            throw new AssertionException($"{message ?? expr}: expected {expected:R} ± {tolerance:G3}, got {actual:R}");
    }

    public static void AtMost(double limit, double actual, string? message = null, [CallerArgumentExpression(nameof(actual))] string? expr = null)
    {
        if (!(actual <= limit)) throw new AssertionException($"{message ?? expr}: expected ≤ {limit:R}, got {actual:R}");
    }

    public static T Throws<T>(Action action, [CallerArgumentExpression(nameof(action))] string? expr = null) where T : Exception
    {
        try { action(); }
        catch (T ex) { return ex; }
        catch (Exception ex) { throw new AssertionException($"{expr}: expected {typeof(T).Name}, got {ex.GetType().Name}: {ex.Message}"); }
        throw new AssertionException($"{expr}: expected {typeof(T).Name}, nothing was thrown");
    }

    public static void Fail(string message) => throw new AssertionException(message);
}

public static class Program
{
    /// <summary>Runs every [Test] (optionally only names containing args[0]); prints PASS/FAIL; exit 1 on any failure.</summary>
    public static int Main(string[] args)
    {
        string? filter = args.Length > 0 ? args[0] : null;
        var tests = typeof(Program).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(m => m.GetCustomAttribute<TestAttribute>() != null)
            .Select(m => (Method: m, Name: $"{m.DeclaringType!.Name}.{m.Name}"))
            .Where(t => filter == null || t.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        int passed = 0;
        var failures = new List<string>();
        var total = Stopwatch.StartNew();
        foreach (var (method, name) in tests)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                method.Invoke(null, null);
                Console.WriteLine($"PASS  {name} ({sw.ElapsedMilliseconds} ms)");
                passed++;
            }
            catch (TargetInvocationException tie) when (tie.InnerException != null)
            {
                Report(name, tie.InnerException, failures);
            }
            catch (Exception ex)
            {
                Report(name, ex, failures);
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{passed}/{tests.Count} passed, {failures.Count} failed in {total.ElapsedMilliseconds} ms");
        foreach (var f in failures) Console.WriteLine($"  FAILED: {f}");
        return failures.Count == 0 && tests.Count > 0 ? 0 : 1;
    }

    private static void Report(string name, Exception ex, List<string> failures)
    {
        string detail = ex is AssertionException ? ex.Message : ex.ToString();
        Console.WriteLine($"FAIL  {name}: {detail}");
        failures.Add(name);
    }
}
