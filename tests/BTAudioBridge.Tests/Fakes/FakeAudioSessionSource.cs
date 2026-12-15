using System;
using System.Collections.Generic;
using System.Linq;
using BTAudioBridge.Core.Audio;

namespace BTAudioBridge.Tests.Fakes;

/// <summary>
/// In-memory <see cref="IAudioSessionSource"/> for scheduler tests. Each device owns at most one
/// simulated loopback session whose key, volume and endpoint gain are shared with every binding handed
/// out by <see cref="Bind"/>; no real audio device or Core Audio call is involved. Tests can simulate
/// external mixer/endpoint changes, failing session-volume or endpoint gain reads/writes and a broken
/// binding returned before the working one.
/// </summary>
public sealed class FakeAudioSessionSource : IAudioSessionSource
{
    private readonly object _sync = new();
    private readonly Dictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _brokenFirst = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failVolumeWrites = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failGainWrites = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failGainReads = new(StringComparer.Ordinal);
    private readonly List<string[]> _bindRequests = new();
    private int _bindCount;
    private int _bindingDisposeCount;
    private int _disposeCount;
    private bool _disposed;

    /// <summary>Adds a simulated session for <paramref name="deviceId"/>.</summary>
    /// <param name="deviceId">Simulated A2DP device id.</param>
    /// <param name="sessionKey">Initial session key.</param>
    /// <param name="volume">Initial loopback session volume.</param>
    /// <param name="mute">Initial session mute flag.</param>
    /// <param name="gain">Initial A2DP endpoint gain in dB.</param>
    public void Add(string deviceId, string sessionKey, float volume, bool mute = false, float gain = 0f)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        ArgumentNullException.ThrowIfNull(sessionKey);
        lock (_sync)
        {
            _sessions[deviceId] = new SessionState { Key = sessionKey, Volume = volume, Mute = mute, Gain = gain };
        }
    }

    /// <summary>
    /// Replaces the device's session with a new one (new session key, initial volume, mute flag and
    /// endpoint gain), modelling a loopback session being recreated after an output switch.
    /// </summary>
    public void ReplaceSession(
        string deviceId,
        string sessionKey,
        float volume,
        bool mute = false,
        float gain = 0f)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        ArgumentNullException.ThrowIfNull(sessionKey);
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var state))
            {
                throw new InvalidOperationException($"No fake session for device '{deviceId}'.");
            }

            // The state object is shared with any binding already handed out; mutating it in place
            // keeps "the device's session volume/gain" a single value, while existing bindings retain
            // the session key they were created with.
            state.Key = sessionKey;
            state.Volume = volume;
            state.Mute = mute;
            state.Gain = gain;
        }
    }

    /// <summary>Changes the session volume behind the service's back, as the Windows Volume Mixer would.</summary>
    public void SetExternalVolume(string deviceId, float volume)
    {
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var state))
            {
                throw new InvalidOperationException($"No fake session for device '{deviceId}'.");
            }

            state.Volume = volume;
        }
    }

    /// <summary>Changes the endpoint gain behind the service's back (for example another audio app).</summary>
    public void SetExternalGain(string deviceId, float gain)
    {
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var state))
            {
                throw new InvalidOperationException($"No fake session for device '{deviceId}'.");
            }

            state.Gain = gain;
        }
    }

    /// <summary>Current shared volume of the device's session.</summary>
    public float Volume(string deviceId)
    {
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var state))
            {
                throw new InvalidOperationException($"No fake session for device '{deviceId}'.");
            }

            return state.Volume;
        }
    }

    /// <summary>Current shared A2DP endpoint gain in dB of the device's session.</summary>
    public float Gain(string deviceId)
    {
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var state))
            {
                throw new InvalidOperationException($"No fake session for device '{deviceId}'.");
            }

            return state.Gain;
        }
    }

    /// <summary>Current mute flag of the device's session; the scheduler must never change it.</summary>
    public bool Mute(string deviceId)
    {
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var state))
            {
                throw new InvalidOperationException($"No fake session for device '{deviceId}'.");
            }

            return state.Mute;
        }
    }

    /// <summary>
    /// Makes every binding for <paramref name="deviceId"/> throw when its loopback session volume is
    /// written, modelling an inaccessible session volume. Endpoint gain writes still work.
    /// </summary>
    public void FailVolumeWrites(string deviceId, bool fail = true)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        lock (_sync)
        {
            if (fail)
            {
                _failVolumeWrites.Add(deviceId);
            }
            else
            {
                _failVolumeWrites.Remove(deviceId);
            }
        }
    }

    /// <summary>
    /// Makes every binding for <paramref name="deviceId"/> throw when its endpoint gain is written,
    /// modelling an inaccessible capture endpoint gain. Reads and volume writes still work.
    /// </summary>
    public void FailGainWrites(string deviceId, bool fail = true)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        lock (_sync)
        {
            if (fail)
            {
                _failGainWrites.Add(deviceId);
            }
            else
            {
                _failGainWrites.Remove(deviceId);
            }
        }
    }

    /// <summary>Makes every binding for <paramref name="deviceId"/> throw when its endpoint gain is read.</summary>
    public void FailGainReads(string deviceId, bool fail = true)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        lock (_sync)
        {
            if (fail)
            {
                _failGainReads.Add(deviceId);
            }
            else
            {
                _failGainReads.Remove(deviceId);
            }
        }
    }

    /// <summary>
    /// Makes <see cref="Bind"/> return an additional broken binding for <paramref name="deviceId"/> before
    /// its working binding: the broken binding reports impossible readback values and throws on any write.
    /// Models a device with more than one loopback session where the first one cannot be controlled.
    /// </summary>
    public void AddBrokenBindingFirst(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        lock (_sync)
        {
            _brokenFirst.Add(deviceId);
        }
    }

    /// <summary>Number of <see cref="Bind"/> calls received so far.</summary>
    public int BindCount
    {
        get
        {
            lock (_sync)
            {
                return _bindCount;
            }
        }
    }

    /// <summary>Device ids requested by the most recent <see cref="Bind"/> call.</summary>
    public IReadOnlyList<string> LastRequestedDeviceIds
    {
        get
        {
            lock (_sync)
            {
                return _bindRequests.Count == 0 ? Array.Empty<string>() : _bindRequests[^1].ToArray();
            }
        }
    }

    /// <summary>True once <see cref="Dispose"/> has been called.</summary>
    public bool Disposed
    {
        get
        {
            lock (_sync)
            {
                return _disposed;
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

    /// <summary>Total number of binding objects disposed by the code under test.</summary>
    public int BindingDisposeCount
    {
        get
        {
            lock (_sync)
            {
                return _bindingDisposeCount;
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<IAudioSessionBinding> Bind(IReadOnlyCollection<string> deviceIds)
    {
        ArgumentNullException.ThrowIfNull(deviceIds);
        lock (_sync)
        {
            _bindCount++;
            _bindRequests.Add(deviceIds.ToArray());
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(FakeAudioSessionSource));
            }

            var bindings = new List<IAudioSessionBinding>();
            foreach (var deviceId in deviceIds)
            {
                if (_sessions.TryGetValue(deviceId, out var state))
                {
                    if (_brokenFirst.Contains(deviceId))
                    {
                        bindings.Add(new FakeBinding(this, deviceId, state, sessionKeySuffix: "#broken", broken: true));
                    }

                    bindings.Add(new FakeBinding(this, deviceId, state));
                }
            }

            return bindings;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_sync)
        {
            _disposeCount++;
            _disposed = true;
        }
    }

    private float ReadVolume(SessionState state)
    {
        lock (_sync)
        {
            return state.Volume;
        }
    }

    private void WriteVolume(SessionState state, string deviceId, float volume)
    {
        lock (_sync)
        {
            if (_failVolumeWrites.Contains(deviceId))
            {
                throw new InvalidOperationException($"Simulated session volume write failure for device '{deviceId}'.");
            }

            state.Volume = volume;
        }
    }

    private float ReadGain(SessionState state, string deviceId)
    {
        lock (_sync)
        {
            if (_failGainReads.Contains(deviceId))
            {
                throw new InvalidOperationException($"Simulated endpoint gain read failure for device '{deviceId}'.");
            }

            return state.Gain;
        }
    }

    private void WriteGain(SessionState state, string deviceId, float gain)
    {
        lock (_sync)
        {
            if (_failGainWrites.Contains(deviceId))
            {
                throw new InvalidOperationException($"Simulated endpoint gain write failure for device '{deviceId}'.");
            }

            state.Gain = gain;
        }
    }

    private void CountBindingDispose()
    {
        lock (_sync)
        {
            _bindingDisposeCount++;
        }
    }

    private sealed class SessionState
    {
        public string Key { get; set; } = string.Empty;

        public float Volume { get; set; }

        public float Gain { get; set; }

        public bool Mute { get; set; }
    }

    private sealed class FakeBinding : IAudioSessionBinding
    {
        private readonly FakeAudioSessionSource _source;
        private readonly SessionState _state;
        private readonly bool _broken;
        private bool _disposed;

        public FakeBinding(
            FakeAudioSessionSource source,
            string deviceId,
            SessionState state,
            string sessionKeySuffix = "",
            bool broken = false)
        {
            _source = source;
            _state = state;
            _broken = broken;
            DeviceId = deviceId;
            SessionKey = state.Key + sessionKeySuffix;
            CaptureEndpointId = "capture-" + deviceId + sessionKeySuffix;
        }

        public string DeviceId { get; }

        public string SessionKey { get; }

        public string CaptureEndpointId { get; }

        public float Volume
        {
            get
            {
                ThrowIfDisposed();
                return _broken ? 0f : _source.ReadVolume(_state);
            }

            set
            {
                ThrowIfDisposed();
                if (_broken)
                {
                    throw new InvalidOperationException("Simulated broken binding volume write.");
                }

                _source.WriteVolume(_state, DeviceId, value);
            }
        }

        public float GainDb
        {
            get
            {
                ThrowIfDisposed();
                return _broken ? -96f : _source.ReadGain(_state, DeviceId);
            }

            set
            {
                ThrowIfDisposed();
                if (_broken)
                {
                    throw new InvalidOperationException("Simulated broken binding gain write.");
                }

                _source.WriteGain(_state, DeviceId, value);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _source.CountBindingDispose();
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(FakeBinding));
            }
        }
    }
}
