using System;
using System.Collections.Generic;

namespace BTAudioBridge.Core.Audio;

/// <summary>
/// A live binding to one loopback audio session that belongs to a Bluetooth audio device, including the
/// A2DP capture endpoint whose gain it controls. The binding owns the session wrappers and the capture
/// endpoint it was given; all of them are released when the binding is disposed. The binding is only
/// valid until it is disposed; callers must not use it afterwards.
/// </summary>
public interface IAudioSessionBinding : IDisposable
{
    /// <summary>Bluetooth A2DP sink device id this session belongs to.</summary>
    string DeviceId { get; }

    /// <summary>
    /// Stable identity of the underlying session (the Core Audio session identifier). A change here
    /// means the session was recreated (for example after switching the default output device), so the
    /// desired volume and gain must be applied again.
    /// </summary>
    string SessionKey { get; }

    /// <summary>
    /// Core Audio endpoint id of the A2DP capture endpoint owned by this binding. The binding keeps the
    /// endpoint alive for gain writes and releases it when the binding is disposed.
    /// </summary>
    string CaptureEndpointId { get; }

    /// <summary>Loopback session volume in the range 0..1; writes apply immediately to the session.</summary>
    float Volume { get; set; }

    /// <summary>
    /// A2DP capture endpoint gain in dB (the endpoint's master volume level); writes apply immediately to
    /// the endpoint. Values are not clamped or rounded here, so callers must supply legal gains (0..24 dB).
    /// </summary>
    float GainDb { get; set; }
}

/// <summary>
/// Finds the loopback audio sessions that currently belong to the requested devices. Task 6 supplies
/// the real Core Audio implementation; tests use an in-memory fake.
/// </summary>
public interface IAudioSessionSource : IDisposable
{
    /// <summary>
    /// Returns one binding for every loopback session currently owned by a device in
    /// <paramref name="deviceIds"/>. No binding is returned for a requested device without a session.
    /// Each returned binding owns its loopback session wrappers and its A2DP capture endpoint; the caller
    /// owns the returned bindings and must dispose every one of them. Returning an empty list (or a
    /// session source that is temporarily unavailable) is not an error.
    /// </summary>
    IReadOnlyList<IAudioSessionBinding> Bind(IReadOnlyCollection<string> deviceIds);
}
