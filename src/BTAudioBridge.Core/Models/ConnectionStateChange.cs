namespace BTAudioBridge.Core.Models;

/// <summary>Immutable notification that a device's audio connection state changed.</summary>
/// <param name="DeviceId">Bluetooth A2DP sink device id.</param>
/// <param name="IsConnected">Whether the audio sink is currently opened/connected.</param>
/// <param name="Status">Status reported with this change.</param>
/// <param name="Detail">Optional human-readable failure/status detail.</param>
public sealed record ConnectionStateChange(string DeviceId, bool IsConnected, DeviceStatus Status, string? Detail);
