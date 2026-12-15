using System;
using System.Collections.Generic;
using BTAudioBridge.Core.Audio;

namespace BTAudioBridge.Tests.Fakes;

/// <summary>
/// In-memory <see cref="IDeviceVolumeService"/> for coordinator tests. <see cref="Active"/> and
/// <see cref="ActiveGains"/> mirror the last <c>SetActiveDevices</c> call (with
/// <see cref="SetDesiredVolume"/> and <see cref="SetDesiredGain"/> updating an already-active entry, as
/// the real service does); <see cref="Desired"/> and <see cref="DesiredGains"/> record every desired
/// value request. Tests raise mapping events explicitly with <see cref="RaiseMapped"/>,
/// <see cref="RaiseWarning"/> and <see cref="RaiseUnmapped"/>.
/// </summary>
public sealed class FakeDeviceVolumeService : IDeviceVolumeService
{
    private readonly object _sync = new();
    private readonly Dictionary<string, DeviceAudioTarget> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _desired = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _desiredGains = new(StringComparer.Ordinal);
    private int _startCalls;
    private int _setActiveDevicesCalls;
    private int _setDesiredVolumeCalls;
    private int _setDesiredGainCalls;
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

    /// <summary>Number of <see cref="SetActiveDevices"/> calls received (either overload).</summary>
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

    /// <summary>Number of <see cref="SetDesiredGain"/> calls received.</summary>
    public int SetDesiredGainCalls
    {
        get
        {
            lock (_sync)
            {
                return _setDesiredGainCalls;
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
                var volumes = new Dictionary<string, float>(StringComparer.Ordinal);
                foreach (var pair in _active)
                {
                    volumes[pair.Key] = pair.Value.Volume;
                }

                return volumes;
            }
        }
    }

    /// <summary>Snapshot of the currently active devices and their desired gains in dB.</summary>
    public IReadOnlyDictionary<string, float> ActiveGains
    {
        get
        {
            lock (_sync)
            {
                var gains = new Dictionary<string, float>(StringComparer.Ordinal);
                foreach (var pair in _active)
                {
                    gains[pair.Key] = pair.Value.GainDb;
                }

                return gains;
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

    /// <summary>Snapshot of the last desired gain in dB requested per device.</summary>
    public IReadOnlyDictionary<string, float> DesiredGains
    {
        get
        {
            lock (_sync)
            {
                return new Dictionary<string, float>(_desiredGains, StringComparer.Ordinal);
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
        var targets = new Dictionary<string, DeviceAudioTarget>(StringComparer.Ordinal);
        foreach (var pair in desiredVolumes)
        {
            targets[pair.Key] = new DeviceAudioTarget(pair.Value, 0f);
        }

        SetActiveDevices(targets);
    }

    /// <inheritdoc />
    public void SetActiveDevices(IReadOnlyDictionary<string, DeviceAudioTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        lock (_sync)
        {
            _setActiveDevicesCalls++;
            _active.Clear();
            foreach (var pair in targets)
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
            if (_active.TryGetValue(deviceId, out var target))
            {
                _active[deviceId] = target with { Volume = volume };
            }
        }
    }

    /// <inheritdoc />
    public void SetDesiredGain(string deviceId, float gainDb)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        lock (_sync)
        {
            _setDesiredGainCalls++;
            _desiredGains[deviceId] = gainDb;
            if (_active.TryGetValue(deviceId, out var target))
            {
                _active[deviceId] = target with { GainDb = gainDb };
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
            _desiredGains.Remove(deviceId);
        }
    }

    /// <summary>Raises a <see cref="VolumeMapState.Mapped"/> event for <paramref name="deviceId"/>.</summary>
    public void RaiseMapped(string deviceId, float volume, float? gainDb = null)
    {
        Changed?.Invoke(new DeviceVolumeEvent(deviceId, VolumeMapState.Mapped, volume, null, gainDb));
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
