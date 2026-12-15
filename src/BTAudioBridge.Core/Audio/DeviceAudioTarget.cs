namespace BTAudioBridge.Core.Audio;

/// <summary>
/// Immutable desired audio state for one active device: the loopback session volume and the A2DP
/// capture endpoint gain.
/// </summary>
/// <param name="Volume">Desired loopback session volume in the range 0..1.</param>
/// <param name="GainDb">Desired A2DP capture endpoint gain in dB, normalized to 0..24 in 0.5 dB steps.</param>
public sealed record DeviceAudioTarget(float Volume, float GainDb);
