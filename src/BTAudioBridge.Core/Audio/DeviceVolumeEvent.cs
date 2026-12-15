namespace BTAudioBridge.Core.Audio;

/// <summary>Mapping state of an active device reported by <see cref="IDeviceVolumeService.Changed"/>.</summary>
public enum VolumeMapState
{
    /// <summary>A loopback session was found and the desired volume was applied and read back.</summary>
    Mapped,

    /// <summary>The active device has no matching loopback session yet; the worker keeps retrying.</summary>
    Unmapped,

    /// <summary>
    /// The active device stayed unmapped for at least
    /// <see cref="DeviceVolumeOptions.UnmappedWarningDelay"/>; the worker keeps retrying.
    /// </summary>
    Warning,
}

/// <summary>
/// Immutable notification about one device's volume mapping. Events are raised synchronously on the
/// volume worker thread, so subscribers must marshal to their own thread (for example the UI thread).
/// </summary>
/// <param name="DeviceId">Bluetooth A2DP sink device id.</param>
/// <param name="State">What happened to the device's mapping.</param>
/// <param name="AppliedVolume">
/// For <see cref="VolumeMapState.Mapped"/>, the value read back from the first bound session after
/// applying the desired volume; null for <see cref="VolumeMapState.Unmapped"/> and
/// <see cref="VolumeMapState.Warning"/>.
/// </param>
/// <param name="Detail">Optional human-readable detail suitable for logs; not user-interface text.</param>
public sealed record DeviceVolumeEvent(string DeviceId, VolumeMapState State, float? AppliedVolume, string? Detail);
