using System;
using System.Collections.Generic;
using BTAudioBridge.Core.Audio;

namespace BTAudioBridge.Tests.Fakes;

/// <summary>
/// In-memory <see cref="IDeviceVolumeService"/> for coordinator tests. <see cref="Active"/> mirrors
/// the last <see cref="SetActiveDevices"/> call (with <see cref="SetDesiredVolume"/> updating an
/// already-active entry, as the real service does); <see cref="Desired"/> records every desired volume
/// request. Tests raise volume mapping events explicitly with <see cref="RaiseMapped"/>,
/// <see cref="RaiseWarning"/> and <see cref="RaiseUnmapped"/>.
/// </summary>
public sealed class FakeDeviceVolumeService : IDeviceVolumeService
{
    private readonly object _sync = new();
    private readonly Dictionary<string, float> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _desired = new(StringComparer.Ordinal);
    private int _startCalls;
    private int _setActiveDevicesCalls;
    private int _setDesiredVolumeCalls;
    private int _disposeCount;

    /// <inheritdoc />
    public event Action<DeviceVolumeEvent>? Changed;

    /// <summary>Number of <see cref="Start"/> calls received.</summary>
    public int StartCalls
    {
        get
        {
            lock (_sync)
            {
                return _startCalls;
            }
        }
    }

    /// <summary>Number of <see cref="SetActiveDevices"/> calls received.</summary>
    public int SetActiveDevicesCalls
    {
        get
        {
            lock (_sync)
            {
                return _setActiveDevicesCalls;
            }
        }
    }

    /// <summary>Number of <see cref="SetDesiredVolume"/> calls received.</summary>
    public int SetDesiredVolumeCalls
    {
        get
        {
            lock (_sync)
            {
                return _setDesiredVolumeCalls;
            }
        }
    }

    /// <summary>Number of <see cref="Dispose"/> calls received.</summary>
    public int DisposeCount
    {
        get
        {
            lock (_sync)
            {
                return _disposeCount;
            }
        }
    }

    /// <summary>Snapshot of the currently active devices and their desired volumes.</summary>
    public IReadOnlyDictionary<string, float> Active
    {
        get
        {
            lock (_sync)
            {
                return new Dictionary<string, float>(_active, StringComparer.Ordinal);
            }
        }
    }

    /// <summary>Snapshot of the last desired volume requested per device.</summary>
    public IReadOnlyDictionary<string, float> Desired
    {
        get
        {
            lock (_sync)
            {
                return new Dictionary<string, float>(_desired, StringComparer.Ordinal);
            }
        }
    }

    /// <inheritdoc />
    public void Start()
    {
        lock (_sync)
        {
            _startCalls++;
        }
    }

    /// <inheritdoc />
    public void SetActiveDevices(IReadOnlyDictionary<string, float> desiredVolumes)
    {
        ArgumentNullException.ThrowIfNull(desiredVolumes);
        lock (_sync)
        {
            _setActiveDevicesCalls++;
            _active.Clear();
            foreach (var pair in desiredVolumes)
            {
                _active[pair.Key] = pair.Value;
            }
        }
    }

    /// <inheritdoc />
    public void SetDesiredVolume(string deviceId, float volume)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        lock (_sync)
        {
            _setDesiredVolumeCalls++;
            _desired[deviceId] = volume;
            if (_active.ContainsKey(deviceId))
            {
                _active[deviceId] = volume;
            }
        }
    }

    /// <inheritdoc />
    public void RemoveDevice(string deviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        lock (_sync)
        {
            _active.Remove(deviceId);
            _desired.Remove(deviceId);
        }
    }

    /// <summary>Raises a <see cref="VolumeMapState.Mapped"/> event for <paramref name="deviceId"/>.</summary>
    public void RaiseMapped(string deviceId, float volume)
    {
        Changed?.Invoke(new DeviceVolumeEvent(deviceId, VolumeMapState.Mapped, volume, null));
    }

    /// <summary>Raises a <see cref="VolumeMapState.Warning"/> event for <paramref name="deviceId"/>.</summary>
    public void RaiseWarning(string deviceId, string? detail = null)
    {
        Changed?.Invoke(new DeviceVolumeEvent(
            deviceId,
            VolumeMapState.Warning,
            null,
            detail ?? "no matching loopback session after the warning delay; still retrying"));
    }

    /// <summary>Raises a <see cref="VolumeMapState.Unmapped"/> event for <paramref name="deviceId"/>.</summary>
    public void RaiseUnmapped(string deviceId, string? detail = null)
    {
        Changed?.Invoke(new DeviceVolumeEvent(
            deviceId,
            VolumeMapState.Unmapped,
            null,
            detail ?? "no matching loopback session yet; retrying"));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_sync)
        {
            _disposeCount++;
        }

        GC.SuppressFinalize(this);
    }
}
