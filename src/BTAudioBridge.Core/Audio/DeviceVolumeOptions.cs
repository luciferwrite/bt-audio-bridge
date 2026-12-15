using System;

namespace BTAudioBridge.Core.Audio;

/// <summary>Timing options for <see cref="DeviceVolumeService"/>.</summary>
public sealed class DeviceVolumeOptions
{
    /// <summary>
    /// Maximum time the worker waits between scans while at least one device is active. Changes to the
    /// active set or to a desired volume wake the worker immediately, so this only bounds the retry
    /// interval for sessions that are missing or recreated. Defaults to 1 second.
    /// </summary>
    public TimeSpan ScanInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long an active device may stay without a matching loopback session before a single
    /// <see cref="VolumeMapState.Warning"/> is emitted. Defaults to 10 seconds.
    /// </summary>
    public TimeSpan UnmappedWarningDelay { get; init; } = TimeSpan.FromSeconds(10);
}
