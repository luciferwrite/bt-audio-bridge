using System;
using System.Collections.Generic;
using System.Linq;

namespace BTAudioBridge.Core.Settings;

/// <summary>
/// Persisted application settings. Instances serialize as camelCase JSON; after
/// <see cref="Normalize"/> the collections are never null and volumes are always in 0..1.
/// </summary>
public sealed class AppSettings
{
    /// <summary>Schema version written by this build.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>Schema version of the persisted document; defaults to <see cref="CurrentSchemaVersion"/>.</summary>
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>Whether the app should be registered to start with Windows. Defaults to true.</summary>
    public bool StartWithWindows { get; set; } = true;

    /// <summary>Device ids that must not be auto-connected. Ids missing from this list are auto-connected.</summary>
    public List<string> AutoConnectDisabledIds { get; set; } = new();

    /// <summary>Desired loopback volume per device id in the range 0..1. Missing ids default to 1.0.</summary>
    public Dictionary<string, float> Volumes { get; set; } = new();

    /// <summary>
    /// Repairs in-memory state so it is safe to use and persist: null collections become empty,
    /// blank disabled ids are dropped, duplicate disabled ids are removed (first occurrence wins),
    /// and invalid volumes are normalized (NaN and infinity become 1.0; finite values clamp to 0..1).
    /// </summary>
    public void Normalize()
    {
        AutoConnectDisabledIds = (AutoConnectDisabledIds ?? new List<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Volumes ??= new Dictionary<string, float>();
        foreach (var deviceId in Volumes.Keys.ToArray())
        {
            Volumes[deviceId] = NormalizeVolume(Volumes[deviceId]);
        }
    }

    /// <summary>Returns whether auto-connect is enabled for <paramref name="deviceId"/>.</summary>
    public bool IsAutoConnectEnabled(string deviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        return AutoConnectDisabledIds is null || !AutoConnectDisabledIds.Contains(deviceId);
    }

    /// <summary>Enables or disables auto-connect for <paramref name="deviceId"/>, never storing duplicates.</summary>
    public void SetAutoConnectEnabled(string deviceId, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        AutoConnectDisabledIds ??= new List<string>();
        if (enabled)
        {
            AutoConnectDisabledIds.RemoveAll(id => string.Equals(id, deviceId, StringComparison.Ordinal));
        }
        else if (!AutoConnectDisabledIds.Contains(deviceId))
        {
            AutoConnectDisabledIds.Add(deviceId);
        }
    }

    /// <summary>Returns the desired volume for <paramref name="deviceId"/>; missing ids default to 1.0.</summary>
    public float GetVolume(string deviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        if (Volumes is not null && Volumes.TryGetValue(deviceId, out var volume))
        {
            return NormalizeVolume(volume);
        }

        return 1f;
    }

    /// <summary>Stores the desired volume for <paramref name="deviceId"/>, normalized to 0..1.</summary>
    public void SetVolume(string deviceId, float volume)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        Volumes ??= new Dictionary<string, float>();
        Volumes[deviceId] = NormalizeVolume(volume);
    }

    private static float NormalizeVolume(float volume)
    {
        if (float.IsNaN(volume) || float.IsInfinity(volume))
        {
            return 1f;
        }

        return Math.Clamp(volume, 0f, 1f);
    }
}
