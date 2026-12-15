using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace BTAudioBridge.Tests;

/// <summary>Collects, filters and runs tests serially, printing PASS/FAIL lines and a summary.</summary>
public sealed class TestRunner
{
    private readonly List<TestCase> _tests = new();

    /// <summary>Names of all registered tests, in registration order.</summary>
    public IReadOnlyList<string> TestNames => _tests.Select(test => test.Name).ToArray();

    /// <summary>Registers a synchronous test.</summary>
    public void Add(string name, Action body)
    {
        ArgumentNullException.ThrowIfNull(body);
        AddCore(name, () =>
        {
            body();
            return Task.CompletedTask;
        });
    }

    /// <summary>Registers an asynchronous test.</summary>
    public void Add(string name, Func<Task> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        AddCore(name, body);
    }

    /// <summary>
    /// Runs registered tests whose name contains <paramref name="filter"/> (ordinal, case-insensitive),
    /// or all tests when no filter is given. Returns 0 when every selected test passed, otherwise 1.
    /// </summary>
    public async Task<int> RunAsync(string? filter = null)
    {
        var selected = string.IsNullOrWhiteSpace(filter)
            ? _tests
            : _tests.Where(test => test.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

        if (selected.Count == 0)
        {
            Console.WriteLine(filter is null
                ? "No tests registered."
                : $"No tests matched filter '{filter}'.");
            Console.WriteLine("0 passed, 0 failed");
            return 1;
        }

        var passed = 0;
        var failed = 0;
        foreach (var test in selected)
        {
            try
            {
                await test.Body().ConfigureAwait(false);
                passed++;
                Console.WriteLine($"PASS {test.Name}");
            }
            catch (AssertException ex)
            {
                failed++;
                Console.WriteLine($"FAIL {test.Name}: {ex.Message}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"FAIL {test.Name}: {ex.GetType().Name}: {ex.Message}");
                if (!string.IsNullOrEmpty(ex.StackTrace))
                {
                    Console.WriteLine(ex.StackTrace);
                }
            }
        }

        Console.WriteLine($"{passed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    private void AddCore(string name, Func<Task> body)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Test name must not be empty.", nameof(name));
        }

        if (_tests.Any(test => string.Equals(test.Name, name, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"Duplicate test name: '{name}'.");
        }

        _tests.Add(new TestCase(name, body));
    }

    private sealed record TestCase(string Name, Func<Task> Body);
}
