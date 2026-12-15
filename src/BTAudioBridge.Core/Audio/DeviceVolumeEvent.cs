namespace BTAudioBridge.Core.Audio;

/// <summary>Mapping state of an active device reported by <see cref="IDeviceVolumeService.Changed"/>.</summary>
public enum VolumeMapState
{
    /// <summary>
    /// A loopback session was found and the desired session volume and endpoint gain were applied and
    /// read back.
    /// </summary>
    Mapped,

    /// <summary>The active device has no matching loopback session yet; the worker keeps retrying.</summary>
    Unmapped,

    /// <summary>
    /// The desired volume and/or endpoint gain are not in effect yet: either the active device stayed
    /// unmapped for at least <see cref="DeviceVolumeOptions.UnmappedWarningDelay"/>, or a matching
    /// loopback session exists but applying the volume/gain failed or was incomplete. Emitted once per
    /// continuous failure; the worker keeps retrying and a later <see cref="Mapped"/> clears it.
    /// </summary>
    Warning,
}

/// <summary>
/// Immutable notification about one device's volume and gain mapping. Events are raised synchronously on
/// the volume worker thread, so subscribers must marshal to their own thread (for example the UI thread).
/// </summary>
/// <param name="DeviceId">Bluetooth A2DP sink device id.</param>
/// <param name="State">What happened to the device's mapping.</param>
/// <param name="AppliedVolume">
/// For <see cref="VolumeMapState.Mapped"/>, the value read back from the first accepting binding after
/// applying the desired volume; null for <see cref="VolumeMapState.Unmapped"/> and
/// <see cref="VolumeMapState.Warning"/>.
/// </param>
/// <param name="Detail">
/// Optional human-readable detail suitable for logs; not user-interface text. A Warning carries either
/// the unmapped-timeout detail or <c>loopback session mapped but volume/gain apply failed; retrying</c>.
/// </param>
/// <param name="AppliedGainDb">
/// For <see cref="VolumeMapState.Mapped"/>, the endpoint gain in dB read back from the first accepting
/// binding after applying the desired gain; null for <see cref="VolumeMapState.Unmapped"/> and
/// <see cref="VolumeMapState.Warning"/>.
/// </param>
public sealed record DeviceVolumeEvent(
    string DeviceId,
    VolumeMapState State,
    float? AppliedVolume,
    string? Detail,
    float? AppliedGainDb = null);
