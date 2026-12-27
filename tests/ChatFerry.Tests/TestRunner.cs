using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ChatFerry.Tests;

/// <summary>
/// A deliberately tiny test harness. The point is a zero-dependency build: no NuGet, no test
/// framework, just assertions and a counter.
/// </summary>
internal sealed class TestRunner
{
    private readonly List<(string Name, Func<Task> Body)> _tests = new();
    private int _passed;
    private int _failed;

    public void Add(string name, Func<Task> body) => _tests.Add((name, body));

    public void Add(string name, Action body) => _tests.Add((name, () =>
    {
        body();
        return Task.CompletedTask;
    }));

    public async Task<int> RunAsync()
    {
        Console.WriteLine($"Running {_tests.Count} tests…");
        Console.WriteLine();

        foreach (var (name, body) in _tests)
        {
            try
            {
                await body().ConfigureAwait(false);
                _passed++;
                Console.WriteLine($"  PASS  {name}");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine($"  FAIL  {name}");
                Console.WriteLine($"        {ex.Message.Replace("\n", "\n        ")}");
            }
        }

        Console.WriteLine();
        Console.WriteLine($"Result: {_passed} passed, {_failed} failed, {_tests.Count} total");
        return _failed == 0 ? 0 : 1;
    }
}

/// <summary>Assertions that throw <see cref="AssertionException"/> with a useful message.</summary>
internal static class Check
{
    public static void True(bool condition, string message)
    {
        if (!condition)
        {
            throw new AssertionException($"expected true: {message}");
        }
    }

    public static void False(bool condition, string message) => True(!condition, message);

    public static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new AssertionException($"{message}\n  expected: {Format(expected)}\n  actual:   {Format(actual)}");
        }
    }

    public static void NotEqual<T>(T unexpected, T actual, string message)
    {
        if (EqualityComparer<T>.Default.Equals(unexpected, actual))
        {
            throw new AssertionException($"{message}\n  both were: {Format(actual)}");
        }
    }

    public static void Contains(string haystack, string needle, string message)
    {
        if (haystack is null || !haystack.Contains(needle, StringComparison.Ordinal))
        {
            throw new AssertionException($"{message}\n  needle:   {needle}\n  haystack: {Trim(haystack)}");
        }
    }

    public static void NotContains(string haystack, string needle, string message)
    {
        if (haystack is not null && haystack.Contains(needle, StringComparison.Ordinal))
        {
            throw new AssertionException($"{message}\n  unexpected needle: {needle}\n  haystack: {Trim(haystack)}");
        }
    }

    private static string Format<T>(T value) => value switch
    {
        null => "<null>",
        string s => $"\"{Trim(s)}\"",
        _ => value.ToString() ?? "<null>",
    };

    private static string Trim(string? s)
    {
        var flat = (s ?? "").Replace("\r", "\\r").Replace("\n", "\\n");
        return flat.Length <= 400 ? flat : flat[..400] + "…";
    }
}

internal sealed class AssertionException : Exception
{
    public AssertionException(string message) : base(message)
    {
    }
}
