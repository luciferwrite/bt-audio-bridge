using System;
using System.Threading;
using NAudio.CoreAudioApi;

namespace BTAudioBridge.Core.Audio;

/// <summary>
/// A live binding to one Core Audio loopback session, backed by NAudio's <see cref="AudioSessionControl"/>
/// and its <see cref="SimpleAudioVolume"/>, plus the A2DP capture endpoint whose gain the binding
/// controls. The binding owns the session wrapper, the session volume wrapper, the capture endpoint
/// <see cref="MMDevice"/> and (once opened) its <see cref="AudioEndpointVolume"/>; it releases them in
/// <see cref="Dispose"/> in dependency order: endpoint volume, capture endpoint, session volume, session.
/// </summary>
/// <remarks>
/// <para>
/// No render endpoint, session collection or enumerator is retained. The Task 6 hardware probe confirmed
/// on the real A2DP loopback session that the session and simple audio volume wrappers keep their own COM
/// references: volume reads and writes continued to work after the render endpoint and session collection
/// used to locate the session had been disposed.
/// </para>
/// <para>
/// The capture endpoint is different: it belongs to the A2DP sink device, and its
/// <see cref="AudioEndpointVolume"/> wrapper becomes unusable once the <see cref="MMDevice"/> is disposed.
/// The binding therefore keeps the capture endpoint alive until its own <see cref="Dispose"/> and disposes
/// the endpoint volume first. The capture endpoint's ownership is transferred to the binding by its
/// constructor.
/// </para>
/// <para>
/// <see cref="Volume"/> and <see cref="GainDb"/> are passed straight through to the session and the
/// endpoint; values are not clamped or otherwise normalized here, so callers are expected to supply the
/// interface's ranges (0..1 and legal dB values). Disposing is idempotent. Using <see cref="Volume"/> or
/// <see cref="GainDb"/> after disposal throws <see cref="ObjectDisposedException"/>.
/// </para>
/// </remarks>
public sealed class CoreAudioSessionBinding : IAudioSessionBinding
{
    private readonly AudioSessionControl _session;
    private readonly SimpleAudioVolume _volume;
    private readonly MMDevice _captureEndpoint;
    private AudioEndpointVolume? _endpointVolume;
    private int _disposed;

    /// <summary>
    /// Creates a binding that takes ownership of <paramref name="captureEndpoint"/>, <paramref name="session"/>
    /// and <paramref name="volume"/>.
    /// </summary>
    /// <param name="deviceId">Requested A2DP sink device id, exactly as supplied to <see cref="CoreAudioSessionSource.Bind"/>.</param>
    /// <param name="sessionKey">Stable session identity (the Core Audio session identifier).</param>
    /// <param name="captureEndpointId">Core Audio endpoint id of the A2DP capture endpoint whose gain is controlled.</param>
    /// <param name="captureEndpoint">
    /// Capture endpoint wrapper; ownership transfers to this binding, which disposes it after the endpoint
    /// volume wrapper and before the session wrappers.
    /// </param>
    /// <param name="session">Audio session wrapper; ownership transfers to this binding.</param>
    /// <param name="volume">The session's simple audio volume wrapper; ownership transfers to this binding.</param>
    public CoreAudioSessionBinding(
        string deviceId,
        string sessionKey,
        string captureEndpointId,
        MMDevice captureEndpoint,
        AudioSessionControl session,
        SimpleAudioVolume volume)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(captureEndpointId);
        ArgumentNullException.ThrowIfNull(captureEndpoint);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(volume);

        DeviceId = deviceId;
        SessionKey = sessionKey;
        CaptureEndpointId = captureEndpointId;
        _captureEndpoint = captureEndpoint;
        _session = session;
        _volume = volume;
    }

    /// <inheritdoc />
    public string DeviceId { get; }

    /// <inheritdoc />
    public string SessionKey { get; }

    /// <inheritdoc />
    public string CaptureEndpointId { get; }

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

    /// <inheritdoc />
    public float GainDb
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return GetEndpointVolume().MasterVolumeLevel;
        }

        set
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            GetEndpointVolume().MasterVolumeLevel = value;
        }
    }

    /// <summary>
    /// Releases the endpoint volume wrapper (only if <see cref="GainDb"/> opened it), then the capture
    /// endpoint, then the simple audio volume wrapper, then the audio session wrapper. Safe to call more
    /// than once; only the first call releases anything. A failure while disposing one wrapper still
    /// disposes the remaining wrappers, and the failure is propagated to the caller.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _endpointVolume?.Dispose();
        }
        finally
        {
            try
            {
                _captureEndpoint.Dispose();
            }
            finally
            {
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
    }

    private AudioEndpointVolume GetEndpointVolume()
    {
        // Opened at most once and kept for the lifetime of the binding: the wrapper is tied to the capture
        // endpoint's COM object and must be disposed before that endpoint.
        return _endpointVolume ??= _captureEndpoint.AudioEndpointVolume;
    }
}
