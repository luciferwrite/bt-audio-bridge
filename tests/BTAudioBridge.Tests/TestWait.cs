using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace BTAudioBridge.Tests;

/// <summary>
/// Polling helper for tests that wait on a background worker. Polls <paramref name="condition"/>
/// every 10 ms until it is true or the timeout (2 s by default) expires, then throws
/// <see cref="AssertException"/> so the runner reports a FAIL rather than hanging.
/// </summary>
public static class TestWait
{
    /// <summary>Timeout used when a caller does not pass one.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Interval between condition checks.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// Waits until <paramref name="condition"/> returns true. <paramref name="label"/> is included
    /// in the timeout message to make the failing wait identifiable.
    /// </summary>
    public static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null, string? label = null)
    {
        ArgumentNullException.ThrowIfNull(condition);

        var effectiveTimeout = timeout ?? DefaultTimeout;
        if (effectiveTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must not be negative.");
        }

        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            if (condition())
            {
                return;
            }

            if (stopwatch.Elapsed >= effectiveTimeout)
            {
                throw new AssertException(
                    $"Timed out after {effectiveTimeout.TotalMilliseconds:0} ms waiting for {label ?? "condition"}.");
            }

            await Task.Delay(PollInterval).ConfigureAwait(false);
        }
    }
}
