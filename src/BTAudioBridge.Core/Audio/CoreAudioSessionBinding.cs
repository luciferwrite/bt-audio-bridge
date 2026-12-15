using System;
using System.Threading;
using NAudio.CoreAudioApi;

namespace BTAudioBridge.Core.Audio;

/// <summary>
/// A live binding to one Core Audio loopback session, backed by NAudio's <see cref="AudioSessionControl"/>
/// and its <see cref="SimpleAudioVolume"/>. The binding owns both wrappers and releases them in
/// <see cref="Dispose"/> (volume first, then the session).
/// </summary>
/// <remarks>
/// <para>
/// No parent object (enumerator, render endpoint, session collection, capture endpoint) is retained.
/// The Task 6 hardware probe confirmed on the real A2DP loopback session that the wrappers keep their own
/// COM references: volume reads and writes continued to work after the render endpoint, session
/// collection, capture endpoint and enumerator used to locate the session had all been disposed.
/// </para>
/// <para>
/// <see cref="Volume"/> is passed straight through to the session; values are not clamped or otherwise
/// normalized here, so callers are expected to supply the interface's 0..1 range. Disposing is
/// idempotent. Using <see cref="Volume"/> after disposal throws <see cref="ObjectDisposedException"/>.
/// </para>
/// </remarks>
public sealed class CoreAudioSessionBinding : IAudioSessionBinding
{
    private readonly AudioSessionControl _session;
    private readonly SimpleAudioVolume _volume;
    private int _disposed;

    /// <summary>
    /// Creates a binding that takes ownership of <paramref name="session"/> and <paramref name="volume"/>.
    /// </summary>
    /// <param name="deviceId">Requested A2DP sink device id, exactly as supplied to <see cref="CoreAudioSessionSource.Bind"/>.</param>
    /// <param name="sessionKey">Stable session identity (the Core Audio session identifier).</param>
    /// <param name="session">Audio session wrapper; ownership transfers to this binding.</param>
    /// <param name="volume">The session's simple audio volume wrapper; ownership transfers to this binding.</param>
    public CoreAudioSessionBinding(
        string deviceId,
        string sessionKey,
        AudioSessionControl session,
        SimpleAudioVolume volume)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(volume);

        DeviceId = deviceId;
        SessionKey = sessionKey;
        _session = session;
        _volume = volume;
    }

    /// <inheritdoc />
    public string DeviceId { get; }

    /// <inheritdoc />
    public string SessionKey { get; }

    /// <inheritdoc />
    public float Volume
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _volume.Volume;
        }

        set
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _volume.Volume = value;
        }
    }

    /// <summary>
    /// Releases the simple audio volume wrapper and then the audio session wrapper. Safe to call more
    /// than once; only the first call releases anything. A failure while disposing the volume wrapper
    /// still disposes the session wrapper, and the first failure is propagated to the caller.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _volume.Dispose();
        }
        finally
        {
            _session.Dispose();
        }
    }
}
