using System;
using System.Collections.Generic;
using System.Threading;
using NAudio.CoreAudioApi;

namespace BTAudioBridge.Core.Audio;

/// <summary>
/// Real Core Audio implementation of <see cref="IAudioSessionSource"/>. A bind scans every active render
/// endpoint, resolves each loopback session's capture endpoint from the <c>%b{GUID}</c> suffix of its
/// session identifier, and matches the capture endpoint's device topology against the requested A2DP
/// sink device ids.
/// </summary>
/// <remarks>
/// <para>
/// No COM object is cached between calls: each <see cref="Bind"/> creates its own
/// <see cref="MMDeviceEnumerator"/>, render endpoint wrappers, session collection, capture endpoint
/// wrappers and connectors, and disposes them before returning except for each capture endpoint
/// transferred to a returned binding. The returned <see cref="CoreAudioSessionBinding"/> owns the
/// session and simple audio volume wrappers and the matched capture endpoint (kept alive for endpoint
/// gain writes until the binding is disposed); hardware probing confirmed the session wrappers stay
/// usable after the render endpoint and session collection are released. The capture endpoint is handed
/// to the binding only on the mapping success path; every failure path still disposes it during the
/// scan.
/// </para>
/// <para>
/// A single broken session or endpoint never aborts a scan: the failure is reported through the optional
/// log callback and the remaining sessions/endpoints are still processed. Logging is best-effort and
/// exceptions thrown by the callback are swallowed. Informational messages (matches and expected skips)
/// are logged once per observed occurrence, so a 1-second rescan with a persistent log sink does not
/// flood the application log; a session that disappears and reappears is logged again. Unexpected
/// failures (endpoint/session enumeration, a broken session read, a failing dispose) are logged on every
/// scan in which they occur.
/// </para>
/// </remarks>
public sealed class CoreAudioSessionSource : IAudioSessionSource
{
    private const string LogPrefix = "volume source: ";
    private const string KeySeparator = "\n";
    private const string MappedKeyPrefix = "mapped";
    private const string CaptureFailureKeyPrefix = "capture-failed";
    private const string TopologyFailureKeyPrefix = "topology-failed";
    private const string NoConnectorKeyPrefix = "no-connector";
    private const string VolumeFailureKeyPrefix = "volume-failed";
    private const string SessionReadFailureKeyPrefix = "session-read-failed";

    private readonly Action<string>? _log;
    private readonly object _logGate = new();
    private HashSet<string> _loggedKeys = new(StringComparer.Ordinal);
    private int _disposed;

    /// <summary>
    /// Creates the Core Audio session source.
    /// </summary>
    /// <param name="log">Optional sink for concise diagnostic messages (for example <c>AppLog.Write</c>).</param>
    public CoreAudioSessionSource(Action<string>? log = null)
    {
        _log = log;
    }

    /// <inheritdoc />
    /// <remarks>
    /// A session is returned only when its identifier ends with <c>%b{GUID}</c>, the capture endpoint built
    /// from that GUID can be opened, its first topology connector's <c>ConnectedToDeviceId</c> ends with a
    /// requested device id (ordinal, case-insensitive), and its simple audio volume can be obtained. When
    /// more than one requested id matches, the longest id wins. <see cref="IAudioSessionBinding.DeviceId"/>
    /// is the exact requested string, so callers can group bindings by their own keys. Each returned
    /// binding owns its capture endpoint, whose ownership is transferred on the mapping success path; the
    /// caller owns the returned bindings and must dispose every one of them.
    /// Per-session and per-endpoint failures are logged and skipped; a failed scan returns whatever was
    /// mapped so far rather than throwing. Throws <see cref="ObjectDisposedException"/> after disposal.
    /// </remarks>
    public IReadOnlyList<IAudioSessionBinding> Bind(IReadOnlyCollection<string> deviceIds)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (deviceIds is null || deviceIds.Count == 0)
        {
            return Array.Empty<IAudioSessionBinding>();
        }

        var requestedDeviceIds = CollectRequestedIds(deviceIds);
        if (requestedDeviceIds.Count == 0)
        {
            return Array.Empty<IAudioSessionBinding>();
        }

        var bindings = new List<IAudioSessionBinding>();
        var pendingLogs = new List<PendingLog>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var renderEndpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            for (var endpointIndex = 0; endpointIndex < renderEndpoints.Count; endpointIndex++)
            {
                MMDevice? renderDevice = null;
                SessionCollection? sessions = null;
                try
                {
                    renderDevice = renderEndpoints[endpointIndex];
                    var endpointLabel = DescribeEndpoint(renderDevice, endpointIndex);
                    try
                    {
                        sessions = renderDevice.AudioSessionManager.Sessions;
                    }
                    catch (Exception ex)
                    {
                        ReportAlways(pendingLogs, $"cannot enumerate sessions on render endpoint {endpointLabel}: {Describe(ex)}");
                        continue;
                    }

                    for (var sessionIndex = 0; sessionIndex < sessions.Count; sessionIndex++)
                    {
                        ScanSession(enumerator, sessions, sessionIndex, endpointLabel, requestedDeviceIds, bindings, pendingLogs);
                    }
                }
                catch (Exception ex)
                {
                    ReportAlways(pendingLogs, $"render endpoint #{endpointIndex} scan failed: {Describe(ex)}");
                }
                finally
                {
                    // AudioSessionManager.Dispose (called by MMDevice.Dispose) does not release the cached
                    // SessionCollection's enumerator; releasing it here avoids holding COM references until
                    // the GC finalizes them. Session control wrappers already created keep their own COM
                    // reference, so bindings returned from this scan stay valid.
                    DisposeQuietly(sessions, pendingLogs, $"session collection for render endpoint #{endpointIndex}");
                    DisposeQuietly(renderDevice, pendingLogs, $"render endpoint #{endpointIndex}");
                }
            }
        }
        catch (Exception ex)
        {
            ReportAlways(pendingLogs, $"scan failed: {Describe(ex)}");
        }
        finally
        {
            FlushLogs(pendingLogs);
        }

        return bindings;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The source keeps no long-lived COM objects, so there is nothing to release; wrappers created by
    /// <see cref="Bind"/> are released before that call returns, except for the capture endpoint
    /// transferred to each returned binding, which the binding releases in its own <c>Dispose</c>.
    /// Disposal is idempotent and only makes future <see cref="Bind"/> calls throw
    /// <see cref="ObjectDisposedException"/>. It does not cancel a scan that is already running; callers
    /// must not dispose the source while another thread is binding.
    /// </remarks>
    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
    }

    private void ScanSession(
        MMDeviceEnumerator enumerator,
        SessionCollection sessions,
        int sessionIndex,
        string endpointLabel,
        IReadOnlyList<string> requestedDeviceIds,
        List<IAudioSessionBinding> bindings,
        List<PendingLog> pendingLogs)
    {
        AudioSessionControl? session = null;
        SimpleAudioVolume? volume = null;
        var keepSession = false;
        var keepCaptureEndpoint = false;
        try
        {
            session = sessions[sessionIndex];
            var sessionId = session.GetSessionIdentifier;
            if (!SessionIdentifierParser.TryGetCaptureEndpointGuid(sessionId, out var captureGuid))
            {
                // Regular application/service session: not an A2DP loopback binding candidate.
                return;
            }

            var captureEndpointId = SessionIdentifierParser.BuildCaptureEndpointId(captureGuid);
            MMDevice? captureEndpoint = null;
            try
            {
                try
                {
                    captureEndpoint = enumerator.GetDevice(captureEndpointId);
                }
                catch (Exception ex)
                {
                    // Expected for sessions whose %b{GUID} is not a real capture endpoint (for example the
                    // system-sounds and communication sessions): 0x80070490 ERROR_NOT_FOUND.
                    ReportOnce(
                        pendingLogs,
                        CaptureFailureKeyPrefix,
                        sessionId,
                        $"skip session '{sessionId}': capture endpoint '{captureEndpointId}' unavailable ({Describe(ex)})");
                    return;
                }

                var captureFriendlyName = BestEffort(() => captureEndpoint.FriendlyName, "?");
                var connectedToDeviceId = string.Empty;
                var hasConnector = false;
                try
                {
                    var topology = captureEndpoint.DeviceTopology;
                    if (topology.ConnectorCount > 0)
                    {
                        hasConnector = true;
                        connectedToDeviceId = topology.GetConnector(0).ConnectedToDeviceId ?? string.Empty;
                    }
                }
                catch (Exception ex)
                {
                    ReportOnce(
                        pendingLogs,
                        TopologyFailureKeyPrefix,
                        sessionId,
                        $"skip session '{sessionId}': capture endpoint '{captureEndpointId}' topology unavailable ({Describe(ex)})");
                    return;
                }

                if (!hasConnector)
                {
                    ReportOnce(
                        pendingLogs,
                        NoConnectorKeyPrefix,
                        sessionId,
                        $"skip session '{sessionId}': capture endpoint '{captureEndpointId}' has no topology connector");
                    return;
                }

                var requestedDeviceId = MatchRequestedDevice(connectedToDeviceId, requestedDeviceIds);
                if (requestedDeviceId is null)
                {
                    // A loopback session that belongs to a device nobody asked for: skip quietly.
                    return;
                }

                try
                {
                    volume = session.SimpleAudioVolume;
                    var binding = new CoreAudioSessionBinding(
                        requestedDeviceId,
                        sessionId,
                        captureEndpointId,
                        captureEndpoint,
                        session,
                        volume);
                    bindings.Add(binding);
                    keepSession = true;

                    // The capture endpoint now belongs to the binding: it is kept alive for gain writes and
                    // released when the binding is disposed, so the scan must not release it here.
                    keepCaptureEndpoint = true;
                    ReportOnce(
                        pendingLogs,
                        MappedKeyPrefix,
                        requestedDeviceId + KeySeparator + sessionId,
                        $"mapped device '{requestedDeviceId}' session '{sessionId}' capture '{captureEndpointId}' captureName '{captureFriendlyName}' connected '{connectedToDeviceId}'");
                }
                catch (Exception ex)
                {
                    ReportOnce(
                        pendingLogs,
                        VolumeFailureKeyPrefix,
                        sessionId,
                        $"session '{sessionId}' matched device '{requestedDeviceId}' but its simple audio volume could not be opened ({Describe(ex)})");
                }
            }
            finally
            {
                if (!keepCaptureEndpoint)
                {
                    DisposeQuietly(captureEndpoint, pendingLogs, $"capture endpoint for session '{sessionId}'");
                }
            }
        }
        catch (Exception ex)
        {
            ReportOnce(
                pendingLogs,
                SessionReadFailureKeyPrefix,
                $"{endpointLabel}#{sessionIndex}",
                $"session #{sessionIndex} on render endpoint {endpointLabel} could not be read ({Describe(ex)})");
        }
        finally
        {
            if (!keepSession)
            {
                DisposeQuietly(volume, pendingLogs, "session volume");
                DisposeQuietly(session, pendingLogs, $"session #{sessionIndex} on render endpoint {endpointLabel}");
            }
        }
    }

    private static List<string> CollectRequestedIds(IReadOnlyCollection<string> deviceIds)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var requested = new List<string>();
        foreach (var deviceId in deviceIds)
        {
            if (string.IsNullOrWhiteSpace(deviceId))
            {
                continue;
            }

            if (seen.Add(deviceId))
            {
                requested.Add(deviceId);
            }
        }

        return requested;
    }

    private static string? MatchRequestedDevice(string connectedToDeviceId, IReadOnlyList<string> requestedDeviceIds)
    {
        // The topology reports the connected id in lower case and prefixed with a rendering endpoint
        // token (for example "{2}."), so only the suffix is compared. If a caller requested ids where one
        // is a suffix of another, prefer the longest (most specific) match; ties keep request order.
        string? match = null;
        foreach (var requested in requestedDeviceIds)
        {
            if (!AudioDeviceMatcher.EndsWithDeviceId(connectedToDeviceId, requested))
            {
                continue;
            }

            if (match is null || requested.Length > match.Length)
            {
                match = requested;
            }
        }

        return match;
    }

    private static string DescribeEndpoint(MMDevice device, int index)
    {
        var id = BestEffort(() => device.ID, "?");
        var name = BestEffort(() => device.FriendlyName, "?");
        return $"#{index} '{id}' ('{name}')";
    }

    private static string BestEffort(Func<string?> getter, string fallback)
    {
        try
        {
            return getter() ?? fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private static string Describe(Exception ex)
    {
        return $"0x{ex.HResult:X8} {ex.GetType().Name}: {ex.Message}";
    }

    private void DisposeQuietly(IDisposable? disposable, List<PendingLog> pendingLogs, string what)
    {
        if (disposable is null)
        {
            return;
        }

        try
        {
            disposable.Dispose();
        }
        catch (Exception ex)
        {
            ReportAlways(pendingLogs, $"dispose of {what} failed ({Describe(ex)})");
        }
    }

    private void ReportOnce(List<PendingLog> pendingLogs, string keyPrefix, string keySuffix, string message)
    {
        if (_log is null)
        {
            return;
        }

        pendingLogs.Add(new PendingLog(keyPrefix + KeySeparator + keySuffix, message));
    }

    private void ReportAlways(List<PendingLog> pendingLogs, string message)
    {
        if (_log is null)
        {
            return;
        }

        pendingLogs.Add(new PendingLog(null, message));
    }

    private void FlushLogs(List<PendingLog> pendingLogs)
    {
        if (pendingLogs.Count == 0 || _log is null)
        {
            return;
        }

        lock (_logGate)
        {
            var observed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in pendingLogs)
            {
                if (entry.Key is null)
                {
                    WriteLog(entry.Message);
                    continue;
                }

                if (_loggedKeys.Contains(entry.Key))
                {
                    // Already reported for this occurrence; keep the key so a later scan stays quiet too.
                    observed.Add(entry.Key);
                    continue;
                }

                if (!observed.Add(entry.Key))
                {
                    // Same new observation appeared twice in this scan (for example the system-sounds
                    // session is visible on two render endpoints): report it only once.
                    continue;
                }

                WriteLog(entry.Message);
            }

            // Keys not observed in this scan drop out, so a session that disappears and reappears is
            // reported again on its next occurrence.
            _loggedKeys = observed;
        }
    }

    private void WriteLog(string message)
    {
        try
        {
            _log?.Invoke(LogPrefix + message);
        }
        catch
        {
            // Logging is best-effort: a faulty logger must not fail or slow down a scan.
        }
    }

    private readonly record struct PendingLog(string? Key, string Message);
}
