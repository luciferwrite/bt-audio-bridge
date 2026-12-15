using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BTAudioBridge.Core.Audio;
using BTAudioBridge.Core.Devices;
using BTAudioBridge.Core.Logging;
using NAudio.CoreAudioApi;
using Windows.Devices.Enumeration;
using Windows.Media.Audio;

namespace BTAudioBridge.AudioProbe;

/// <summary>
/// Development hardware probe for the A2DP loopback session mapping and receive service. <c>--list</c>
/// prints the A2DP sink devices, every active render endpoint and session, the parsed capture
/// endpoint/topology and the mapped requested device. <c>--set-volume &lt;substr&gt; &lt;percent&gt;</c>
/// exercises the real <see cref="CoreAudioSessionSource"/> end to end: read the initial session volume,
/// apply the target, wait, read back, restore and read back again. Both of those modes leave
/// Bluetooth/A2DP state untouched; the only system change <c>--set-volume</c> makes is the session volume
/// it restores. <c>--open &lt;substr&gt; --seconds N</c> exercises <see cref="AudioSinkService"/> for real:
/// it enumerates paired A2DP sink devices, opens the matching device's receive connection, reports
/// <see cref="AudioSinkService.IsOpened"/>, holds it for N seconds and disconnects. It deliberately changes
/// Bluetooth/A2DP state and is only run with a phone nearby.
/// </summary>
internal static class Program
{
    private const float VolumeTolerance = 0.01f;
    private const int ReadbackDelayMs = 200;
    private const int RestoreDelayMs = 100;
    private const int EnumerationTimeoutMs = 5000;
    private const int OpenedConfirmAttempts = 10;
    private const int OpenedConfirmDelayMs = 200;

    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 0)
            {
                PrintUsage();
                return 2;
            }

            switch (args[0])
            {
                case "--list":
                    if (args.Length != 1)
                    {
                        PrintUsage();
                        return 2;
                    }

                    return await RunListAsync();
                case "--set-volume":
                    return await RunSetVolumeAsync(args);
                case "--open":
                    return await RunOpenAsync(args);
                default:
                    Console.Error.WriteLine($"ERROR: unknown command '{args[0]}'.");
                    PrintUsage();
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ERROR: probe failed: {ex}");
            return 1;
        }
    }

    private static async Task<int> RunListAsync()
    {
        Console.WriteLine("AudioProbe --list");
        var a2dpDevices = await EnumerateA2dpDevicesAsync();
        Console.WriteLine("=== A2DP sink devices (WinRT AudioPlaybackConnection.GetDeviceSelector) ===");
        Console.WriteLine($"selector=\"{AudioPlaybackConnection.GetDeviceSelector()}\"");
        Console.WriteLine($"count={a2dpDevices.Count}");
        for (var i = 0; i < a2dpDevices.Count; i++)
        {
            Console.WriteLine($"A2DP[{i}]: name=\"{a2dpDevices[i].Name}\" id=\"{a2dpDevices[i].Id}\" enabled={a2dpDevices[i].IsEnabled}");
        }

        Console.WriteLine("=== Active render endpoints and loopback sessions (NAudio) ===");
        ListRenderSessions(a2dpDevices);

        Console.WriteLine("=== CoreAudioSessionSource.Bind (all enumerated A2DP device ids) ===");
        var requestedIds = new List<string>();
        foreach (var device in a2dpDevices)
        {
            requestedIds.Add(device.Id);
        }

        using var source = new CoreAudioSessionSource(message => Console.WriteLine("  " + message));
        var bindings = source.Bind(requestedIds);
        Console.WriteLine($"mapped={bindings.Count}");
        try
        {
            for (var i = 0; i < bindings.Count; i++)
            {
                var binding = bindings[i];
                Console.WriteLine(
                    $"binding[{i}]: device-name=\"{FindA2dpName(a2dpDevices, binding.DeviceId)}\" device-id=\"{binding.DeviceId}\" session=\"{binding.SessionKey}\" volume={FormatVolume(binding)}");
            }
        }
        finally
        {
            DisposeBindings(bindings);
        }

        return 0;
    }

    private static async Task<int> RunSetVolumeAsync(string[] args)
    {
        if (args.Length != 3 || !TryParsePercent(args[2], out var percent))
        {
            Console.Error.WriteLine("ERROR: --set-volume expects <device-name-substring> <percent 0-100>.");
            PrintUsage();
            return 2;
        }

        var query = args[1];
        if (string.IsNullOrWhiteSpace(query))
        {
            Console.Error.WriteLine("ERROR: --set-volume requires a non-empty device name substring.");
            return 2;
        }

        Console.WriteLine($"AudioProbe --set-volume \"{query}\" {args[2]}");
        var a2dpDevices = await EnumerateA2dpDevicesAsync();
        var matches = new List<A2dpDevice>();
        foreach (var device in a2dpDevices)
        {
            if (device.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                matches.Add(device);
            }
        }

        Console.WriteLine($"=== A2DP devices matching \"{query}\" (name substring, case-insensitive) ===");
        Console.WriteLine($"a2dp-count={a2dpDevices.Count} a2dp-matches={matches.Count}");
        for (var i = 0; i < matches.Count; i++)
        {
            Console.WriteLine($"match[{i}]: name=\"{matches[i].Name}\" id=\"{matches[i].Id}\" enabled={matches[i].IsEnabled}");
        }

        if (matches.Count == 0)
        {
            Console.Error.WriteLine($"ERROR: no A2DP device name contains \"{query}\". Enumerated devices: {DescribeDevices(a2dpDevices)}");
            return 1;
        }

        if (matches.Count > 1)
        {
            Console.Error.WriteLine($"ERROR: \"{query}\" matches {matches.Count} A2DP devices; use a more specific substring.");
            return 1;
        }

        var targetDevice = matches[0];
        var targetVolume = (float)(percent / 100.0);
        using var source = new CoreAudioSessionSource(message => Console.WriteLine("  " + message));
        var bindings = source.Bind(new[] { targetDevice.Id });
        Console.WriteLine($"matched={bindings.Count}");
        Console.WriteLine($"device=\"{targetDevice.Name}\"");
        Console.WriteLine($"device-id=\"{targetDevice.Id}\"");
        if (bindings.Count == 0)
        {
            Console.Error.WriteLine("ERROR: no loopback session is currently mapped to the matched A2DP device; nothing to volume-adjust.");
            return 1;
        }

        var failed = false;
        try
        {
            for (var i = 0; i < bindings.Count; i++)
            {
                Console.WriteLine($"session[{i}]=\"{bindings[i].SessionKey}\"");
                ApplyAndRestore(bindings[i], targetVolume, i, ref failed);
            }
        }
        finally
        {
            failed |= DisposeBindings(bindings);
        }

        if (failed)
        {
            Console.Error.WriteLine("ERROR: volume apply, readback or restore failed; see messages above.");
            return 1;
        }

        Console.WriteLine("result=OK");
        return 0;
    }

    /// <summary>
    /// Opens a real A2DP receive connection for a single device. Nothing is faked: the exit code is 0 only
    /// when exactly one device matched, <c>ConnectAsync</c> succeeded, <c>IsOpened</c> was observed and the
    /// disconnect reported success. The app log is printed at the end so a failed open can be diagnosed.
    /// </summary>
    private static async Task<int> RunOpenAsync(string[] args)
    {
        if (args.Length != 4
            || !string.Equals(args[2], "--seconds", StringComparison.Ordinal)
            || !TryParseSeconds(args[3], out var seconds))
        {
            Console.Error.WriteLine("ERROR: --open expects <device-name-substring> --seconds <N> (0-3600).");
            PrintUsage();
            return 2;
        }

        var query = args[1];
        if (string.IsNullOrWhiteSpace(query))
        {
            Console.Error.WriteLine("ERROR: --open requires a non-empty device name substring.");
            return 2;
        }

        // A unique folder per run keeps probe logs separate from the app log in %APPDATA%.
        var logFolder = Path.Combine(
            Path.GetTempPath(),
            "BTAudioBridge.AudioProbe-" + Guid.NewGuid().ToString("N"));
        AppLog.Initialize(logFolder);

        Console.WriteLine($"AudioProbe --open \"{query}\" --seconds {seconds}");
        Console.WriteLine($"app-log={AppLog.FilePath}");

        using var service = new AudioSinkService();
        var found = new List<A2dpDevice>();
        var foundGate = new object();
        var enumerationDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        service.DeviceFound += (id, name) =>
        {
            lock (foundGate)
            {
                found.Add(new A2dpDevice(id, name, true));
            }
            Console.WriteLine($"event: found name=\"{name}\" id=\"{id}\"");
        };
        service.DeviceLost += id => Console.WriteLine($"event: lost id=\"{id}\"");
        service.ConnectionChanged += change => Console.WriteLine(
            $"event: connection id=\"{change.DeviceId}\" connected={change.IsConnected} status={change.Status} detail=\"{change.Detail ?? string.Empty}\"");
        service.EnumerationCompleted += () =>
        {
            Console.WriteLine("event: enumeration-completed");
            enumerationDone.TrySetResult(true);
        };

        service.Start();
        var completed = await Task.WhenAny(enumerationDone.Task, Task.Delay(EnumerationTimeoutMs)) == enumerationDone.Task;
        Console.WriteLine(completed ? "enumeration=completed" : "enumeration=timeout (5s)");

        List<A2dpDevice> enumerated;
        lock (foundGate)
        {
            enumerated = new List<A2dpDevice>(found);
        }

        Console.WriteLine($"a2dp-count={enumerated.Count}");
        for (var i = 0; i < enumerated.Count; i++)
        {
            Console.WriteLine($"A2DP[{i}]: name=\"{enumerated[i].Name}\" id=\"{enumerated[i].Id}\"");
        }

        var matches = new List<A2dpDevice>();
        foreach (var device in enumerated)
        {
            if (device.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                matches.Add(device);
            }
        }

        Console.WriteLine($"a2dp-matches={matches.Count}");
        for (var i = 0; i < matches.Count; i++)
        {
            Console.WriteLine($"match[{i}]: name=\"{matches[i].Name}\" id=\"{matches[i].Id}\"");
        }

        if (matches.Count == 0)
        {
            Console.Error.WriteLine($"ERROR: no A2DP device name contains \"{query}\". Enumerated devices: {DescribeDevices(enumerated)}");
            PrintAppLog();
            return 1;
        }

        if (matches.Count > 1)
        {
            Console.Error.WriteLine($"ERROR: \"{query}\" matches {matches.Count} A2DP devices; use a more specific substring.");
            PrintAppLog();
            return 1;
        }

        var target = matches[0];

        // Best effort only: the link state helps explain a failed open, but ConnectAsync is still attempted
        // because the phone may be woken by the open request itself.
        string link;
        try
        {
            link = (await service.QueryLinkAsync(target.Id)).ToString();
        }
        catch (Exception ex)
        {
            link = "error(" + Describe(ex) + ")";
        }
        Console.WriteLine($"link={link}");

        var connected = await service.ConnectAsync(target.Id);
        var opened = connected && service.IsOpened(target.Id);
        for (var attempt = 0; connected && !opened && attempt < OpenedConfirmAttempts; attempt++)
        {
            await Task.Delay(OpenedConfirmDelayMs);
            opened = service.IsOpened(target.Id);
        }
        Console.WriteLine($"connect={connected}");
        Console.WriteLine($"IsOpened={opened}");

        if (seconds > 0)
        {
            Console.WriteLine($"holding {seconds}s ...");
            await Task.Delay(TimeSpan.FromSeconds(seconds));
        }

        var disconnected = service.Disconnect(target.Id, out var detail);
        var stillOpened = service.IsOpened(target.Id);
        Console.WriteLine($"disconnect={disconnected}");
        Console.WriteLine($"disconnect-detail={detail}");
        Console.WriteLine($"IsOpenedAfterDisconnect={stillOpened}");

        var ok = connected && opened && disconnected;
        Console.WriteLine(ok ? "result=OK" : "result=FAILED");
        PrintAppLog();
        return ok ? 0 : 1;
    }

    private static void PrintAppLog()
    {
        try
        {
            var path = AppLog.FilePath;
            Console.WriteLine("=== app log ===");
            Console.WriteLine($"path={path}");
            if (!File.Exists(path))
            {
                Console.WriteLine("(no log file)");
                return;
            }

            var lines = File.ReadAllLines(path);
            for (var i = 0; i < lines.Length; i++)
            {
                Console.WriteLine(lines[i]);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"app-log read failed: {Describe(ex)}");
        }
    }

    private static void ApplyAndRestore(IAudioSessionBinding binding, float targetVolume, int index, ref bool failed)
    {
        float initialVolume;
        try
        {
            initialVolume = binding.Volume;
        }
        catch (Exception ex)
        {
            failed = true;
            Console.Error.WriteLine($"ERROR: initial volume read failed for binding[{index}] ({Describe(ex)}).");
            return;
        }

        float? readback = null;
        Exception? applyError = null;
        try
        {
            binding.Volume = targetVolume;
            Thread.Sleep(ReadbackDelayMs);
            readback = binding.Volume;
        }
        catch (Exception ex)
        {
            applyError = ex;
        }

        float? restored = null;
        Exception? restoreError = null;
        try
        {
            binding.Volume = initialVolume;
            Thread.Sleep(RestoreDelayMs);
            restored = binding.Volume;
        }
        catch (Exception ex)
        {
            restoreError = ex;
        }

        Console.WriteLine(FormattableString.Invariant(
            $"volume[{index}]: {initialVolume:0.000} -> {targetVolume:0.000} -> readback {FormatOptionalVolume(readback)} -> restored {FormatOptionalVolume(restored)}"));

        if (applyError is not null || !readback.HasValue || Math.Abs(readback.Value - targetVolume) > VolumeTolerance)
        {
            failed = true;
            Console.Error.WriteLine(applyError is not null
                ? $"ERROR: applying target volume failed for binding[{index}] ({Describe(applyError)})."
                : $"ERROR: readback {FormatOptionalVolume(readback)} does not match target {FormatVolumeValue(targetVolume)} for binding[{index}].");
        }

        if (restoreError is not null || !restored.HasValue || Math.Abs(restored.Value - initialVolume) > VolumeTolerance)
        {
            failed = true;
            Console.Error.WriteLine(restoreError is not null
                ? $"ERROR: restoring initial volume failed for binding[{index}] ({Describe(restoreError)})."
                : $"ERROR: restored readback {FormatOptionalVolume(restored)} does not match initial {FormatVolumeValue(initialVolume)} for binding[{index}].");
        }
    }

    private static async Task<List<A2dpDevice>> EnumerateA2dpDevicesAsync()
    {
        var selector = AudioPlaybackConnection.GetDeviceSelector();
        var found = await DeviceInformation.FindAllAsync(selector);
        var devices = new List<A2dpDevice>();
        foreach (var info in found)
        {
            devices.Add(new A2dpDevice(info.Id, info.Name ?? string.Empty, info.IsEnabled));
        }

        return devices;
    }

    private static void ListRenderSessions(IReadOnlyList<A2dpDevice> a2dpDevices)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        Console.WriteLine($"render-endpoints={endpoints.Count}");
        for (var endpointIndex = 0; endpointIndex < endpoints.Count; endpointIndex++)
        {
            MMDevice? endpoint = null;
            SessionCollection? sessions = null;
            try
            {
                endpoint = endpoints[endpointIndex];
                var endpointId = BestEffort(() => endpoint.ID, "?");
                var endpointName = BestEffort(() => endpoint.FriendlyName, "?");
                try
                {
                    sessions = endpoint.AudioSessionManager.Sessions;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"render[{endpointIndex}]: id=\"{endpointId}\" name=\"{endpointName}\" sessions=UNAVAILABLE ({Describe(ex)})");
                    continue;
                }

                Console.WriteLine($"render[{endpointIndex}]: id=\"{endpointId}\" name=\"{endpointName}\" sessions={sessions.Count}");
                for (var sessionIndex = 0; sessionIndex < sessions.Count; sessionIndex++)
                {
                    ListSession(enumerator, sessions, sessionIndex, a2dpDevices);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"render[{endpointIndex}]: ERROR {Describe(ex)}");
            }
            finally
            {
                try
                {
                    sessions?.Dispose();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"render[{endpointIndex}]: session-collection dispose ERROR {Describe(ex)}");
                }

                try
                {
                    endpoint?.Dispose();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"render[{endpointIndex}]: dispose ERROR {Describe(ex)}");
                }
            }
        }
    }

    private static void ListSession(
        MMDeviceEnumerator enumerator,
        SessionCollection sessions,
        int sessionIndex,
        IReadOnlyList<A2dpDevice> a2dpDevices)
    {
        AudioSessionControl? session = null;
        try
        {
            session = sessions[sessionIndex];
            var sessionId = session.GetSessionIdentifier;
            var displayName = BestEffort(() => session.DisplayName, "?");
            var processId = BestEffort(() => session.GetProcessID.ToString(CultureInfo.InvariantCulture), "?");
            Console.WriteLine($"  session[{sessionIndex}]: id=\"{sessionId}\" display=\"{displayName}\" pid={processId}");

            if (!SessionIdentifierParser.TryGetCaptureEndpointGuid(sessionId, out var captureGuid))
            {
                Console.WriteLine("    parse: none (not an A2DP loopback session)");
                return;
            }

            var captureEndpointId = SessionIdentifierParser.BuildCaptureEndpointId(captureGuid);
            Console.WriteLine($"    parse: guid={captureGuid:D} capture-endpoint-id=\"{captureEndpointId}\"");

            MMDevice captureEndpoint;
            try
            {
                captureEndpoint = enumerator.GetDevice(captureEndpointId);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"    capture: ERROR {Describe(ex)}");
                return;
            }

            using (captureEndpoint)
            {
                var captureName = BestEffort(() => captureEndpoint.FriendlyName, "?");
                var captureState = BestEffort(() => captureEndpoint.State.ToString(), "?");
                Console.WriteLine($"    capture: OK name=\"{captureName}\" state={captureState}");
                try
                {
                    var topology = captureEndpoint.DeviceTopology;
                    Console.WriteLine($"    topology: connectors={topology.ConnectorCount}");
                    if (topology.ConnectorCount == 0)
                    {
                        Console.WriteLine("    match: none (capture endpoint has no topology connector)");
                        return;
                    }

                    var connectedToDeviceId = topology.GetConnector(0).ConnectedToDeviceId ?? string.Empty;
                    Console.WriteLine($"    topology: connectedTo=\"{connectedToDeviceId}\"");
                    if (a2dpDevices.Count == 0)
                    {
                        Console.WriteLine("    match: none (no A2DP devices enumerated to compare against)");
                        return;
                    }

                    var matched = new List<string>();
                    for (var i = 0; i < a2dpDevices.Count; i++)
                    {
                        var isMatch = AudioDeviceMatcher.EndsWithDeviceId(connectedToDeviceId, a2dpDevices[i].Id);
                        Console.WriteLine($"    match: A2DP[{i}] name=\"{a2dpDevices[i].Name}\" => {isMatch}");
                        if (isMatch)
                        {
                            matched.Add($"A2DP[{i}]");
                        }
                    }

                    Console.WriteLine(matched.Count == 0
                        ? "    mapped-requested-device: none (topology does not end with any enumerated A2DP device id)"
                        : $"    mapped-requested-device: {string.Join(", ", matched)}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"    topology: ERROR {Describe(ex)}");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  session[{sessionIndex}]: ERROR {Describe(ex)}");
        }
        finally
        {
            try
            {
                session?.Dispose();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  session[{sessionIndex}]: dispose ERROR {Describe(ex)}");
            }
        }
    }

    private static bool TryParsePercent(string text, out double percent)
    {
        percent = 0;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || double.IsNaN(value)
            || double.IsInfinity(value)
            || value < 0
            || value > 100)
        {
            return false;
        }

        percent = value;
        return true;
    }

    private static bool TryParseSeconds(string text, out int seconds)
    {
        seconds = 0;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            || value < 0
            || value > 3600)
        {
            return false;
        }

        seconds = value;
        return true;
    }

    private static string FindA2dpName(IReadOnlyList<A2dpDevice> devices, string deviceId)
    {
        foreach (var device in devices)
        {
            if (string.Equals(device.Id, deviceId, StringComparison.Ordinal))
            {
                return device.Name;
            }
        }

        return "?";
    }

    private static string DescribeDevices(IReadOnlyList<A2dpDevice> devices)
    {
        if (devices.Count == 0)
        {
            return "(none)";
        }

        var parts = new List<string>();
        foreach (var device in devices)
        {
            parts.Add($"\"{device.Name}\" [{device.Id}]");
        }

        return string.Join("; ", parts);
    }

    private static bool DisposeBindings(IReadOnlyList<IAudioSessionBinding> bindings)
    {
        var failed = false;
        for (var i = 0; i < bindings.Count; i++)
        {
            try
            {
                bindings[i].Dispose();
            }
            catch (Exception ex)
            {
                failed = true;
                Console.Error.WriteLine($"ERROR: disposing binding[{i}] failed ({Describe(ex)}).");
            }
        }

        return failed;
    }

    private static string FormatVolume(IAudioSessionBinding binding)
    {
        try
        {
            return FormatVolumeValue(binding.Volume);
        }
        catch (Exception ex)
        {
            return $"<error: {Describe(ex)}>";
        }
    }

    private static string FormatOptionalVolume(float? volume)
    {
        return volume.HasValue ? FormatVolumeValue(volume.Value) : "<failed>";
    }

    private static string FormatVolumeValue(float volume)
    {
        return volume.ToString("0.000", CultureInfo.InvariantCulture);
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

    private static void PrintUsage()
    {
        Console.Error.WriteLine("Usage:");
        Console.Error.WriteLine("  AudioProbe --list");
        Console.Error.WriteLine("      Enumerate A2DP sink devices (WinRT), print every active render endpoint and loopback");
        Console.Error.WriteLine("      session with its parsed capture endpoint/topology and mapped A2DP device, then run");
        Console.Error.WriteLine("      CoreAudioSessionSource.Bind for all enumerated A2DP device ids.");
        Console.Error.WriteLine("  AudioProbe --set-volume <device-name-substring> <percent 0-100>");
        Console.Error.WriteLine("      Find the single A2DP device whose name contains the substring (case-insensitive),");
        Console.Error.WriteLine("      bind its loopback session(s), read the initial volume, apply the target percent,");
        Console.Error.WriteLine("      wait 200 ms and read back, restore the initial volume and read back again.");
        Console.Error.WriteLine("      Exits non-zero if no unique device/session is found or apply/readback/restore fails.");
        Console.Error.WriteLine("  AudioProbe --open <device-name-substring> --seconds <N>");
        Console.Error.WriteLine("      Initialize AppLog in a temp folder, create AudioSinkService, enumerate paired A2DP");
        Console.Error.WriteLine("      sink devices for up to 5 s, pick the single device whose name contains the substring,");
        Console.Error.WriteLine("      open its A2DP receive connection, print IsOpened, hold it for N seconds (0-3600) and");
        Console.Error.WriteLine("      disconnect. Prints the probe app log at the end. Exits non-zero unless one device");
        Console.Error.WriteLine("      matched, the connection opened, IsOpened was observed and the disconnect succeeded.");
    }

    private sealed record A2dpDevice(string Id, string Name, bool IsEnabled);
}
