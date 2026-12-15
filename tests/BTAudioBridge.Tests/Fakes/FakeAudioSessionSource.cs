using System;
using System.Collections.Generic;
using System.Linq;
using BTAudioBridge.Core.Audio;

namespace BTAudioBridge.Tests.Fakes;

/// <summary>
/// In-memory <see cref="IAudioSessionSource"/> for scheduler tests. Each device owns at most one
/// simulated loopback session whose key and volume are shared with every binding handed out by
/// <see cref="Bind"/>; no real audio device or Core Audio call is involved.
/// </summary>
public sealed class FakeAudioSessionSource : IAudioSessionSource
{
    private readonly object _sync = new();
    private readonly Dictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);
    private readonly List<string[]> _bindRequests = new();
    private int _bindCount;
    private int _bindingDisposeCount;
    private int _disposeCount;
    private bool _disposed;

    /// <summary>Adds a simulated session for <paramref name="deviceId"/>.</summary>
    public void Add(string deviceId, string sessionKey, float volume, bool mute = false)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        ArgumentNullException.ThrowIfNull(sessionKey);
        lock (_sync)
        {
            _sessions[deviceId] = new SessionState { Key = sessionKey, Volume = volume, Mute = mute };
        }
    }

    /// <summary>
    /// Replaces the device's session with a new one (new session key, initial volume and mute flag),
    /// modelling a loopback session being recreated after an output switch.
    /// </summary>
    public void ReplaceSession(string deviceId, string sessionKey, float volume, bool mute = false)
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
            // keeps "the device's session volume" a single value, while existing bindings retain
            // the session key they were created with.
            state.Key = sessionKey;
            state.Volume = volume;
            state.Mute = mute;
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

    private void WriteVolume(SessionState state, float volume)
    {
        lock (_sync)
        {
            state.Volume = volume;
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

        public bool Mute { get; set; }
    }

    private sealed class FakeBinding : IAudioSessionBinding
    {
        private readonly FakeAudioSessionSource _source;
        private readonly SessionState _state;
        private bool _disposed;

        public FakeBinding(FakeAudioSessionSource source, string deviceId, SessionState state)
        {
            _source = source;
            _state = state;
            DeviceId = deviceId;
            SessionKey = state.Key;
        }

        public string DeviceId { get; }

        public string SessionKey { get; }

        public float Volume
        {
            get
            {
                ThrowIfDisposed();
                return _source.ReadVolume(_state);
            }

            set
            {
                ThrowIfDisposed();
                _source.WriteVolume(_state, value);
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
