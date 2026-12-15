using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;

namespace BTAudioBridge.Core.Audio;

/// <summary>
/// Applies one desired loopback volume and one desired A2DP endpoint gain per active device. Callers
/// publish the active set and the desired targets; a dedicated background worker rescans the session
/// source and applies the targets only when the device has just been mapped, its session set changed, or
/// one of its desired values changed. Once applied, the session and endpoint are left alone, so a manual
/// change in the Windows Volume Mixer is not overwritten until the user changes a value or the session is
/// recreated.
/// </summary>
public interface IDeviceVolumeService : IDisposable
{
    /// <summary>
    /// Raised synchronously on the worker thread when a device's mapping state changes: when the
    /// desired volume and gain are applied (including a re-apply after a session change), when an active
    /// device first has no matching session, and once when it has stayed unmapped for
    /// <see cref="DeviceVolumeOptions.UnmappedWarningDelay"/> or when a matching loopback session exists
    /// but applying the volume/gain failed or was incomplete. Subscribers must not block and must
    /// marshal to their own thread if needed.
    /// </summary>
    event Action<DeviceVolumeEvent>? Changed;

    /// <summary>
    /// Starts the background worker. Calling it more than once is a no-op; calling it after
    /// <see cref="Dispose"/> throws <see cref="ObjectDisposedException"/>.
    /// </summary>
    void Start();

    /// <summary>
    /// Replaces the set of active devices and their desired audio targets. Devices that are no longer in
    /// the set have their cached mapping, unmapped timer and apply-failure warning state cleared and are
    /// never touched. A device that stays active keeps its cached mapping, so unchanged targets are not
    /// re-applied. Volumes are normalized like <c>AppSettings</c>: NaN/infinity become 1.0 and finite
    /// values clamp to 0..1. Gains are normalized like <c>AppSettings</c>: NaN/infinity become 0 dB,
    /// finite values clamp to 0..24 dB and round to the nearest 0.5 dB.
    /// </summary>
    void SetActiveDevices(IReadOnlyDictionary<string, DeviceAudioTarget> targets);

    /// <summary>
    /// Updates the desired volume of a device that is currently active. Devices outside the active set
    /// are ignored; add them with <c>SetActiveDevices</c> first. The worker applies the new value only
    /// when the target differs from the last applied target by more than 0.001.
    /// </summary>
    void SetDesiredVolume(string deviceId, float volume);

    /// <summary>
    /// Updates the desired endpoint gain of a device that is currently active. Devices outside the active
    /// set are ignored; add them with <c>SetActiveDevices</c> first. The gain is normalized like
    /// <c>AppSettings</c> (NaN/infinity become 0 dB, finite values clamp to 0..24 dB and round to the
    /// nearest 0.5 dB). The worker applies the new value only when the target differs from the last
    /// applied target by more than 0.01 dB.
    /// </summary>
    void SetDesiredGain(string deviceId, float gainDb);

    /// <summary>
    /// Removes a device from the active set and clears its cached mapping, unmapped timer and
    /// apply-failure warning state without emitting an event. The worker stops touching that device's
    /// sessions.
    /// </summary>
    void RemoveDevice(string deviceId);
}

/// <summary>
/// Background per-device audio scheduler. A dedicated worker thread snapshots the active devices, calls
/// <see cref="IAudioSessionSource.Bind"/> for exactly those devices, applies each desired gain and then
/// each desired session volume to every matching binding (a failed gain write does not skip the volume
/// write and vice versa), reads the accepting binding back, and disposes every binding at the end of the
/// round. The device is marked mapped only when both values were accepted; otherwise an apply-failure
/// warning is raised once per continuous failure and the next scan retries. State mutations only take a
/// short lock and signal an <see cref="AutoResetEvent"/>; the worker never holds that lock while calling
/// into the session source or while raising events.
/// </summary>
public sealed class DeviceVolumeService : IDeviceVolumeService
{
    private const float VolumeEpsilon = 0.001f;
    private const float GainEpsilon = 0.01f;
    private const string ApplyFailedDetail = "loopback session mapped but volume/gain apply failed; retrying";

    private readonly object _gate = new();
    private readonly object _shutdownSync = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly IAudioSessionSource _source;
    private readonly DeviceVolumeOptions _options;
    private readonly Action<string>? _log;
    private readonly int _scanIntervalMs;
    private readonly Dictionary<string, DeviceAudioTarget> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AppliedState> _applied = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UnmappedState> _unmapped = new(StringComparer.Ordinal);
    private readonly HashSet<string> _applyWarningEmitted = new(StringComparer.Ordinal);

    private Thread? _worker;
    private bool _started;
    private bool _disposed;
    private bool _stop;
    private bool _shutdownComplete;
    private int _disposeStarted;

    /// <summary>
    /// Creates a scheduler over <paramref name="source"/>. The service owns <paramref name="source"/>
    /// and disposes it in <see cref="Dispose"/>.
    /// </summary>
    /// <param name="source">Session source; the fake one in unit tests, the Core Audio one in the app.</param>
    /// <param name="options">Scan and warning timings; the defaults are 1 s and 10 s.</param>
    /// <param name="log">Optional sink for concise diagnostic messages (for example <c>AppLog.Write</c>).</param>
    public DeviceVolumeService(IAudioSessionSource source, DeviceVolumeOptions? options = null, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        options ??= new DeviceVolumeOptions();
        if (options.ScanInterval <= TimeSpan.Zero || options.ScanInterval.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.ScanInterval,
                "ScanInterval must be greater than zero and at most Int32.MaxValue milliseconds.");
        }

        if (options.UnmappedWarningDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.UnmappedWarningDelay,
                "UnmappedWarningDelay must not be negative.");
        }

        _source = source;
        _options = options;
        _log = log;
        _scanIntervalMs = (int)Math.Clamp(Math.Ceiling(options.ScanInterval.TotalMilliseconds), 1d, int.MaxValue);
    }

    /// <inheritdoc />
    public event Action<DeviceVolumeEvent>? Changed;

    /// <inheritdoc />
    public void Start()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(DeviceVolumeService));
            }

            if (_started)
            {
                return;
            }

            _started = true;
            _worker = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "BTAudioBridge.Volume",
            };
            _worker.Start();
        }
    }

    /// <inheritdoc />
    public void SetActiveDevices(IReadOnlyDictionary<string, DeviceAudioTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _active.Clear();
            foreach (var pair in targets)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null)
                {
                    continue;
                }

                _active[pair.Key] = NormalizeTarget(pair.Value);
            }

            PruneInactiveState();
            _wake.Set();
        }
    }

    /// <inheritdoc />
    public void SetDesiredVolume(string deviceId, float volume)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var normalized = NormalizeVolume(volume);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (!_active.TryGetValue(deviceId, out var current) || current.Volume == normalized)
            {
                return;
            }

            _active[deviceId] = current with { Volume = normalized };
            _wake.Set();
        }
    }

    /// <inheritdoc />
    public void SetDesiredGain(string deviceId, float gainDb)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var normalized = NormalizeGain(gainDb);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (!_active.TryGetValue(deviceId, out var current) || current.GainDb == normalized)
            {
                return;
            }

            _active[deviceId] = current with { GainDb = normalized };
            _wake.Set();
        }
    }

    /// <inheritdoc />
    public void RemoveDevice(string deviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _active.Remove(deviceId);
            _applied.Remove(deviceId);
            _unmapped.Remove(deviceId);
            _applyWarningEmitted.Remove(deviceId);
            _wake.Set();
        }
    }

    /// <summary>
    /// Stops the worker, waits for it to exit, then releases the session source. Safe to call more
    /// than once and safe to call from a <see cref="Changed"/> handler running on the worker thread
    /// (the worker does not join itself). State-mutating methods become no-ops afterwards.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) == 0)
        {
            try
            {
                Thread? worker;
                lock (_gate)
                {
                    _disposed = true;
                    _stop = true;
                    worker = _worker;
                    _wake.Set();
                }

                // Join outside _gate: the worker takes _gate before it can observe _stop. A handler may
                // call Dispose on the worker thread itself, so never join the current thread.
                if (worker is not null && worker != Thread.CurrentThread && worker.IsAlive)
                {
                    worker.Join();
                }

                try
                {
                    _source.Dispose();
                }
                catch (Exception ex)
                {
                    Log($"volume source dispose failed: {ex.GetType().Name}: {ex.Message}");
                }

                lock (_gate)
                {
                    // After _stop is set the worker never waits again, and mutators return early when
                    // _disposed is set, so the wait handle can be released here without a race.
                    _wake.Dispose();
                }
            }
            finally
            {
                lock (_shutdownSync)
                {
                    _shutdownComplete = true;
                    Monitor.PulseAll(_shutdownSync);
                }
            }

            return;
        }

        // A concurrent Dispose call: wait for the first caller to finish cleanup, except when this is
        // the worker thread (it must not wait for itself).
        if (Thread.CurrentThread == _worker)
        {
            return;
        }

        lock (_shutdownSync)
        {
            while (!_shutdownComplete)
            {
                Monitor.Wait(_shutdownSync);
            }
        }
    }

    private void WorkerLoop()
    {
        while (true)
        {
            bool hasActive;
            lock (_gate)
            {
                if (_stop)
                {
                    return;
                }

                hasActive = _active.Count > 0;
            }

            // With nothing active, sleep until a state change; otherwise scan at least once per interval.
            if (hasActive)
            {
                _wake.WaitOne(_scanIntervalMs);
            }
            else
            {
                _wake.WaitOne();
            }

            lock (_gate)
            {
                if (_stop)
                {
                    return;
                }

                if (_active.Count == 0)
                {
                    continue;
                }
            }

            ScanOnce();
        }
    }

    private void ScanOnce()
    {
        Dictionary<string, DeviceAudioTarget> desired;
        lock (_gate)
        {
            if (_stop || _active.Count == 0)
            {
                return;
            }

            desired = new Dictionary<string, DeviceAudioTarget>(_active, StringComparer.Ordinal);
        }

        IReadOnlyList<IAudioSessionBinding>? rawBindings = null;
        try
        {
            rawBindings = _source.Bind(desired.Keys.ToArray());
        }
        catch (Exception ex)
        {
            // A failed scan is treated as "no sessions this round"; the worker keeps running and retries.
            Log($"volume scan: Bind failed: {ex.GetType().Name}: {ex.Message}");
        }

        var bindings = rawBindings ?? Array.Empty<IAudioSessionBinding>();
        var pending = new List<DeviceVolumeEvent>();
        try
        {
            var byDevice = GroupByDevice(bindings);
            foreach (var pair in desired)
            {
                List<IAudioSessionBinding>? matching = byDevice.TryGetValue(pair.Key, out var list) ? list : null;
                try
                {
                    ProcessDevice(pair.Key, matching, pending);
                }
                catch (Exception ex)
                {
                    Log($"volume scan: device '{pair.Key}' failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Log($"volume scan failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            // Every binding returned by the source is disposed before events are raised, so a handler
            // can safely call RemoveDevice/Dispose and tests can assert disposal as soon as they observe
            // an event.
            DisposeBindings(bindings);
        }

        Dispatch(pending);
    }

    private void ProcessDevice(string deviceId, List<IAudioSessionBinding>? matching, List<DeviceVolumeEvent> pending)
    {
        if (matching is null || matching.Count == 0)
        {
            ProcessUnmapped(deviceId, pending);
            return;
        }

        var combinedKey = BuildCombinedSessionKey(matching);
        DeviceAudioTarget target;
        lock (_gate)
        {
            if (_stop || !_active.TryGetValue(deviceId, out var current))
            {
                return; // Removed while this scan was in flight; do not touch its sessions.
            }

            // A matching loopback session exists, so the "no matching loopback session" timer is no
            // longer running; an apply failure must never start it.
            _unmapped.Remove(deviceId);

            target = current;
            if (_applied.TryGetValue(deviceId, out var applied)
                && string.Equals(applied.CombinedSessionKey, combinedKey, StringComparison.Ordinal)
                && Math.Abs(applied.TargetVolume - current.Volume) <= VolumeEpsilon
                && Math.Abs(applied.TargetGain - current.GainDb) <= GainEpsilon)
            {
                // Same session set and same targets as last time: this is where a manual Volume Mixer
                // change is preserved. Do not write, do not repeat the Mapped event.
                return;
            }
        }

        var outcome = ApplyToBindings(deviceId, matching, target);
        if (!outcome.Succeeded)
        {
            var raiseWarning = false;
            lock (_gate)
            {
                if (_stop || !_active.ContainsKey(deviceId))
                {
                    return; // Removed while the write was in flight; RemoveDevice already cleared the state.
                }

                // Invalidate the applied record so the next scan retries even when the target is later
                // reverted to the previously applied value, and so only a later Mapped clears the warning.
                _applied.Remove(deviceId);
                _unmapped.Remove(deviceId);
                raiseWarning = _applyWarningEmitted.Add(deviceId);
            }

            if (raiseWarning)
            {
                pending.Add(new DeviceVolumeEvent(
                    deviceId,
                    VolumeMapState.Warning,
                    null,
                    ApplyFailedDetail));
            }

            return;
        }

        lock (_gate)
        {
            if (_stop || !_active.ContainsKey(deviceId))
            {
                return; // Removed while the write was in flight; RemoveDevice already cleared the state.
            }

            _applied[deviceId] = new AppliedState(combinedKey, target.Volume, target.GainDb);
            _unmapped.Remove(deviceId);
            _applyWarningEmitted.Remove(deviceId);
        }

        pending.Add(new DeviceVolumeEvent(
            deviceId,
            VolumeMapState.Mapped,
            outcome.ReadbackVolume,
            null,
            outcome.ReadbackGainDb));
    }

    private void ProcessUnmapped(string deviceId, List<DeviceVolumeEvent> pending)
    {
        DeviceVolumeEvent? unmapped = null;
        DeviceVolumeEvent? warning = null;
        lock (_gate)
        {
            if (_stop || !_active.ContainsKey(deviceId))
            {
                return;
            }

            // The session is gone. Drop the applied record so a session that later reappears is applied
            // again even if it reuses the same key, but keep the unmapped timer until recovery.
            _applied.Remove(deviceId);
            if (!_unmapped.TryGetValue(deviceId, out var state))
            {
                state = new UnmappedState(Stopwatch.GetTimestamp(), Warned: false);
                _unmapped[deviceId] = state;
                unmapped = new DeviceVolumeEvent(
                    deviceId,
                    VolumeMapState.Unmapped,
                    null,
                    "no matching loopback session yet; retrying");
            }

            if (!state.Warned && Stopwatch.GetElapsedTime(state.StartedAt) >= _options.UnmappedWarningDelay)
            {
                _unmapped[deviceId] = state with { Warned = true };
                warning = new DeviceVolumeEvent(
                    deviceId,
                    VolumeMapState.Warning,
                    null,
                    $"no matching loopback session after {_options.UnmappedWarningDelay.TotalMilliseconds:0} ms; still retrying");
            }
        }

        if (unmapped is not null)
        {
            pending.Add(unmapped);
        }

        if (warning is not null)
        {
            pending.Add(warning);
        }
    }

    private ApplyOutcome ApplyToBindings(
        string deviceId,
        List<IAudioSessionBinding> matching,
        DeviceAudioTarget target)
    {
        IAudioSessionBinding? volumePrimary = null;
        IAudioSessionBinding? gainPrimary = null;
        foreach (var binding in matching)
        {
            if (binding is null)
            {
                continue;
            }

            // Gain and session volume are written independently: a failed gain write must not skip the
            // volume write (and vice versa), so each target is tracked on its own. The endpoint gain is
            // shared by all bindings of one device, so any accepting binding proves the gain was written.
            try
            {
                binding.GainDb = target.GainDb;
                gainPrimary ??= binding;
            }
            catch (Exception ex)
            {
                Log($"volume apply: gain write failed for device '{deviceId}': {ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                binding.Volume = target.Volume;
                volumePrimary ??= binding;
            }
            catch (Exception ex)
            {
                Log($"volume apply: write failed for device '{deviceId}': {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (volumePrimary is null || gainPrimary is null)
        {
            Log(string.Format(
                CultureInfo.InvariantCulture,
                "volume apply: incomplete apply for device '{0}' (volume accepted: {1}, gain accepted: {2}); retrying next scan",
                deviceId,
                volumePrimary is not null ? "yes" : "no",
                gainPrimary is not null ? "yes" : "no"));
            return new ApplyOutcome(
                VolumeAccepted: volumePrimary is not null,
                GainAccepted: gainPrimary is not null,
                ReadbackVolume: 0f,
                ReadbackGainDb: 0f);
        }

        float readbackVolume;
        try
        {
            // Read back the first binding that accepted each value as the values actually in effect. A
            // readback failure is logged and falls back to the target that was written (marking the
            // device mapped so the scheduler does not repeatedly overwrite an endpoint that may simply
            // be unreadable).
            readbackVolume = volumePrimary.Volume;
        }
        catch (Exception ex)
        {
            Log($"volume apply: readback failed for device '{deviceId}'; using the applied target: {ex.GetType().Name}: {ex.Message}");
            readbackVolume = target.Volume;
        }

        float readbackGain;
        try
        {
            readbackGain = gainPrimary.GainDb;
        }
        catch (Exception ex)
        {
            Log($"volume apply: gain readback failed for device '{deviceId}'; using the applied target: {ex.GetType().Name}: {ex.Message}");
            readbackGain = target.GainDb;
        }

        Log(string.Format(
            CultureInfo.InvariantCulture,
            "volume apply: device '{0}' target volume {1:0.###} gain {2:0.###} dB; readback volume {3:0.###} gain {4:0.###} dB",
            deviceId,
            target.Volume,
            target.GainDb,
            readbackVolume,
            readbackGain));

        return new ApplyOutcome(
            VolumeAccepted: true,
            GainAccepted: true,
            ReadbackVolume: readbackVolume,
            ReadbackGainDb: readbackGain);
    }

    private void Dispatch(List<DeviceVolumeEvent> pending)
    {
        foreach (var evt in pending)
        {
            if (!IsDeliverable(evt))
            {
                continue;
            }

            var handlers = Changed;
            if (handlers is null)
            {
                continue;
            }

            // Invoke each subscriber separately so one faulty handler cannot prevent the others from
            // running or take down the worker thread.
            foreach (var subscriber in handlers.GetInvocationList())
            {
                if (!IsDeliverable(evt))
                {
                    break;
                }

                try
                {
                    ((Action<DeviceVolumeEvent>)subscriber)(evt);
                }
                catch (Exception ex)
                {
                    Log($"volume event handler failed for device '{evt.DeviceId}' ({evt.State}): {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
    }

    private bool IsDeliverable(DeviceVolumeEvent evt)
    {
        lock (_gate)
        {
            // Drop queued events once shutdown starts or the device has been removed in the meantime.
            return !_stop && _active.ContainsKey(evt.DeviceId);
        }
    }

    private void DisposeBindings(IReadOnlyList<IAudioSessionBinding> bindings)
    {
        foreach (var binding in bindings)
        {
            if (binding is null)
            {
                continue;
            }

            try
            {
                binding.Dispose();
            }
            catch (Exception ex)
            {
                Log($"volume scan: binding dispose failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static Dictionary<string, List<IAudioSessionBinding>> GroupByDevice(IReadOnlyList<IAudioSessionBinding> bindings)
    {
        var byDevice = new Dictionary<string, List<IAudioSessionBinding>>(StringComparer.Ordinal);
        foreach (var binding in bindings)
        {
            if (binding is null || string.IsNullOrEmpty(binding.DeviceId))
            {
                continue;
            }

            if (!byDevice.TryGetValue(binding.DeviceId, out var list))
            {
                list = new List<IAudioSessionBinding>();
                byDevice.Add(binding.DeviceId, list);
            }

            list.Add(binding);
        }

        return byDevice;
    }

    /// <summary>
    /// Builds an unambiguous, order-independent key for the set of sessions bound to one device. The
    /// length prefix keeps keys safe even though real session identifiers contain separators such as
    /// <c>|</c>; sorting avoids re-applying when a source returns the same sessions in another order.
    /// </summary>
    private static string BuildCombinedSessionKey(List<IAudioSessionBinding> bindings)
    {
        var builder = new StringBuilder();
        foreach (var key in bindings
            .Where(binding => binding is not null)
            .Select(binding => binding.SessionKey ?? string.Empty)
            .OrderBy(key => key, StringComparer.Ordinal))
        {
            builder.Append(key.Length).Append(':').Append(key).Append(';');
        }

        return builder.ToString();
    }

    private void PruneInactiveState()
    {
        if (_applied.Count > 0)
        {
            foreach (var deviceId in _applied.Keys.Where(id => !_active.ContainsKey(id)).ToArray())
            {
                _applied.Remove(deviceId);
            }
        }

        if (_unmapped.Count > 0)
        {
            foreach (var deviceId in _unmapped.Keys.Where(id => !_active.ContainsKey(id)).ToArray())
            {
                _unmapped.Remove(deviceId);
            }
        }

        if (_applyWarningEmitted.Count > 0)
        {
            foreach (var deviceId in _applyWarningEmitted.Where(id => !_active.ContainsKey(id)).ToArray())
            {
                _applyWarningEmitted.Remove(deviceId);
            }
        }
    }

    private static float NormalizeVolume(float volume)
    {
        if (float.IsNaN(volume) || float.IsInfinity(volume))
        {
            return 1f;
        }

        return Math.Clamp(volume, 0f, 1f);
    }

    private static float NormalizeGain(float gainDb)
    {
        return (float)AudioGain.Normalize(gainDb);
    }

    private static DeviceAudioTarget NormalizeTarget(DeviceAudioTarget target)
    {
        return new DeviceAudioTarget(NormalizeVolume(target.Volume), NormalizeGain(target.GainDb));
    }

    private void Log(string message)
    {
        if (_log is null)
        {
            return;
        }

        try
        {
            _log(message);
        }
        catch
        {
            // Logging is best-effort: a faulty logger must not break the scheduler or the caller.
        }
    }

    private sealed record AppliedState(string CombinedSessionKey, float TargetVolume, float TargetGain);

    private sealed record UnmappedState(long StartedAt, bool Warned);

    private readonly record struct ApplyOutcome(
        bool VolumeAccepted,
        bool GainAccepted,
        float ReadbackVolume,
        float ReadbackGainDb)
    {
        public bool Succeeded => VolumeAccepted && GainAccepted;
    }
}
