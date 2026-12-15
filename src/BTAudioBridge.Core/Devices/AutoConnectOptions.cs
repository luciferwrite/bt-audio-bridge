using System;
using System.Collections.Generic;

namespace BTAudioBridge.Core.Devices;

/// <summary>
/// Timing options for <see cref="DeviceCoordinator"/>'s auto-connect loop. The defaults are the
/// production values from the design: 2 s reconnect delay after an unexpected drop, 400 ms confirmation
/// window for <c>IsOpened</c>, 2/4/30/60/120 s retry backoff when the Bluetooth link is up, 15/45 s wake
/// retries (at most 3) when it is down, 10 s link polling and a wake attempt every 5 minutes.
/// </summary>
public sealed class AutoConnectOptions
{
    /// <summary>Delay between an unexpected drop and starting the auto-reconnect loop. Defaults to 2 seconds.</summary>
    public TimeSpan UnexpectedDisconnectDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long to wait after <c>ConnectAsync</c> reports success before deciding whether the sink is
    /// really opened. Defaults to 400 milliseconds.
    /// </summary>
    public TimeSpan OpenedConfirmDelay { get; init; } = TimeSpan.FromMilliseconds(400);

    /// <summary>
    /// Backoff after failed attempts while the Bluetooth link is up (or unknown). The last entry is
    /// reused once the list is exhausted. Defaults to 2 s, 4 s, 30 s, 60 s, 120 s.
    /// </summary>
    public IReadOnlyList<TimeSpan> LinkedRetryDelays { get; init; } = new[]
    {
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(120),
    };

    /// <summary>
    /// Delay after each wake attempt while the Bluetooth link is down. Defaults to 15 s, 45 s.
    /// </summary>
    public IReadOnlyList<TimeSpan> WakeRetryDelays { get; init; } = new[]
    {
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(45),
    };

    /// <summary>Maximum wake attempts before falling back to link polling. Defaults to 3.</summary>
    public int MaxWakeAttempts { get; init; } = 3;

    /// <summary>How often the link is polled once the wake attempts are used up. Defaults to 10 seconds.</summary>
    public TimeSpan NotLinkedPollInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How often one extra wake attempt is allowed while polling a down link. Defaults to 5 minutes.</summary>
    public TimeSpan NotLinkedWakeInterval { get; init; } = TimeSpan.FromMinutes(5);
}
