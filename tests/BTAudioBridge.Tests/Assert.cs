using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace BTAudioBridge.Tests;

/// <summary>Thrown by <see cref="Assert"/> when an expectation is not met.</summary>
public sealed class AssertException : Exception
{
    public AssertException(string message)
        : base(message)
    {
    }
}

/// <summary>Minimal assertion helpers for the console test runner.</summary>
public static class Assert
{
    public static void True(bool condition, string? message = null)
    {
        if (!condition)
        {
            throw new AssertException(WithMessage(message, "Expected true, but got false."));
        }
    }

    public static void False(bool condition, string? message = null)
    {
        if (condition)
        {
            throw new AssertException(WithMessage(message, "Expected false, but got true."));
        }
    }

    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new AssertException(WithMessage(message, $"Expected {Format(expected)}, but got {Format(actual)}."));
        }
    }

    public static void SequenceEqual<T>(IEnumerable<T>? expected, IEnumerable<T>? actual, string? message = null)
    {
        if (expected is null || actual is null)
        {
            if (expected is null && actual is null)
            {
                return;
            }

            throw new AssertException(WithMessage(
                message,
                $"Expected sequence {Format(expected)}, but got {Format(actual)}."));
        }

        var expectedItems = expected.ToList();
        var actualItems = actual.ToList();
        if (!expectedItems.SequenceEqual(actualItems))
        {
            throw new AssertException(WithMessage(
                message,
                $"Expected sequence {Format(expectedItems)}, but got {Format(actualItems)}."));
        }
    }

    public static void Contains(string expectedSubstring, string? actual, string? message = null)
    {
        ArgumentNullException.ThrowIfNull(expectedSubstring);
        if (actual is null || !actual.Contains(expectedSubstring, StringComparison.Ordinal))
        {
            throw new AssertException(WithMessage(
                message,
                $"Expected {Format(actual)} to contain {Format(expectedSubstring)}."));
        }
    }

    public static void Contains<T>(T expected, IEnumerable<T>? actual, string? message = null)
    {
        if (actual is null || !actual.Contains(expected))
        {
            throw new AssertException(WithMessage(
                message,
                $"Expected collection {Format(actual)} to contain {Format(expected)}."));
        }
    }

    public static void Near(float expected, float actual, float tolerance, string? message = null)
    {
        if (tolerance < 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(tolerance), "Tolerance must be non-negative.");
        }

        if (float.IsNaN(expected) || float.IsNaN(actual) || Math.Abs(expected - actual) > tolerance)
        {
            throw new AssertException(WithMessage(
                message,
                $"Expected {Format(expected)} +/- {Format(tolerance)}, but got {Format(actual)}."));
        }
    }

    public static void Null(object? value, string? message = null)
    {
        if (value is not null)
        {
            throw new AssertException(WithMessage(message, $"Expected <null>, but got {Format(value)}."));
        }
    }

    public static void NotNull(object? value, string? message = null)
    {
        if (value is null)
        {
            throw new AssertException(WithMessage(message, "Expected a non-null value, but got <null>."));
        }
    }

    public static T Throws<T>(Action action, string? message = null)
        where T : Exception
    {
        ArgumentNullException.ThrowIfNull(action);
        try
        {
            action();
        }
        catch (T ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new AssertException(WithMessage(
                message,
                $"Expected {typeof(T).Name}, but threw {ex.GetType().Name}: {ex.Message}"));
        }

        throw new AssertException(WithMessage(message, $"Expected {typeof(T).Name}, but no exception was thrown."));
    }

    private static string WithMessage(string? message, string detail)
    {
        return string.IsNullOrWhiteSpace(message) ? detail : $"{message}: {detail}";
    }

    private static string Format(object? value)
    {
        switch (value)
        {
            case null:
                return "<null>";
            case string text:
                return "\"" + text + "\"";
            case char character:
                return "'" + character + "'";
            case IEnumerable enumerable:
                var parts = new List<string>();
                foreach (var item in enumerable)
                {
                    parts.Add(Format(item));
                }

                return "[" + string.Join(", ", parts) + "]";
            default:
                return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "<null>";
        }
    }
}
