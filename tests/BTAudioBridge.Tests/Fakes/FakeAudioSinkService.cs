using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BTAudioBridge.Core.Devices;
using BTAudioBridge.Core.Models;

namespace BTAudioBridge.Tests.Fakes;

/// <summary>
/// In-memory <see cref="IAudioSinkService"/> for coordinator tests. It behaves like the real watcher
/// in the ways the coordinator depends on: <see cref="AddDevice"/> before <see cref="Start"/> is
/// replayed as <see cref="DeviceFound"/> on start; <see cref="CompleteEnumeration"/> marks the end of
/// enumeration; <see cref="Start"/> on an already-enumerated fake replays the devices and completion
/// so a new coordinator can simulate an application restart. Events are raised outside the internal
/// lock on the calling thread, and every <see cref="ConnectAsync"/> outcome is configurable.
/// </summary>
public sealed class FakeAudioSinkService : IAudioSinkService
{
    private readonly object _sync = new();
    private readonly Dictionary<string, DeviceState> _devices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingConnectConfig> _pendingConnects = new(StringComparer.Ordinal);
    private bool _started;
    private bool _enumerationCompleted;
    private int _connectCalls;
    private int _disconnectCalls;
    private int _disconnectAllCalls;
    private int _linkQueryCalls;
    private int _disposeCount;

    /// <inheritdoc />
    public event Action<string, string>? DeviceFound;

    /// <inheritdoc />
    public event Action<string>? DeviceLost;

    /// <inheritdoc />
    public event Action<ConnectionStateChange>? ConnectionChanged;

    /// <inheritdoc />
    public event Action? EnumerationCompleted;

    /// <summary>Number of <see cref="ConnectAsync"/> calls received.</summary>
    public int ConnectCalls
    {
        get
        {
            lock (_sync)
            {
                return _connectCalls;
            }
        }
    }

    /// <summary>Number of <see cref="Disconnect"/> calls received (including those made by <see cref="DisconnectAll"/>).</summary>
    public int DisconnectCalls
    {
        get
        {
            lock (_sync)
            {
                return _disconnectCalls;
            }
        }
    }

    /// <summary>Number of <see cref="DisconnectAll"/> calls received.</summary>
    public int DisconnectAllCalls
    {
        get
        {
            lock (_sync)
            {
                return _disconnectAllCalls;
            }
        }
    }

    /// <summary>Number of <see cref="QueryLinkAsync"/> calls received.</summary>
    public int LinkQueryCalls
    {
        get
        {
            lock (_sync)
            {
                return _linkQueryCalls;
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

    /// <summary>
    /// Optional test hook invoked at the start of <see cref="IsOpened"/>; a non-null return value
    /// overrides the real state for that call. Used by coordinator tests to inject a close exactly
    /// during the post-connect confirmation check.
    /// </summary>
    public Func<string, bool?>? IsOpenedHook { get; set; }

    /// <summary>
    /// When true, a successful <see cref="ConnectAsync"/> does not raise
    /// <see cref="ConnectionChanged"/> (<see cref="DeviceStatus.Connected"/>), so tests can keep the row
    /// in Connecting while exercising a close that races the post-connect confirmation.
    /// </summary>
    public bool SuppressConnectedEvents { get; set; }

    /// <summary>
    /// Adds (or replaces) a paired device. If the fake has already been started, <see cref="DeviceFound"/>
    /// is raised immediately; otherwise the device is announced by the next <see cref="Start"/>.
    /// </summary>
    public void AddDevice(string id, string name, BluetoothLinkState link)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(name);
        bool announce;
        lock (_sync)
        {
            _devices[id] = new DeviceState { Name = name, Link = link };
            if (_pendingConnects.Remove(id, out var pending))
            {
                ApplyConnectConfig(_devices[id], pending);
            }

            announce = _started;
        }

        if (announce)
        {
            DeviceFound?.Invoke(id, name);
        }
    }

    /// <summary>
    /// Removes a device like the watcher does on unpair/interface removal: raises <see cref="DeviceLost"/>
    /// and then a <see cref="DeviceStatus.Removed"/> connection change.
    /// </summary>
    public void RemoveDevice(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        bool existed;
        lock (_sync)
        {
            existed = _devices.Remove(id);
        }

        if (!existed)
        {
            return;
        }

        DeviceLost?.Invoke(id);
        ConnectionChanged?.Invoke(new ConnectionStateChange(id, false, DeviceStatus.Removed, null));
    }

    /// <summary>Changes the Bluetooth link state returned by <see cref="QueryLinkAsync"/>.</summary>
    public void SetLink(string id, BluetoothLinkState state)
    {
        lock (_sync)
        {
            if (!_devices.TryGetValue(id, out var device))
            {
                throw new InvalidOperationException($"No fake device for '{id}'.");
            }

            device.Link = state;
        }
    }

    /// <summary>
    /// Configures the outcome of subsequent <see cref="ConnectAsync"/> attempts. Defaults are
    /// <paramref name="opened"/> = true (success), no failure detail, no block and no Unsupported.
    /// <paramref name="block"/> blocks only the next attempt until <see cref="ReleaseConnect"/> is called.
    /// <paramref name="unsupported"/> makes the attempt emit <see cref="DeviceStatus.Unsupported"/> instead
    /// of <see cref="DeviceStatus.ConnectFailed"/>.
    /// </summary>
    public void SetConnectResult(
        string id,
        bool opened,
        bool block = false,
        bool unsupported = false,
        string? failureDetail = null)
    {
        var config = new PendingConnectConfig
        {
            Opened = opened,
            Unsupported = unsupported,
            FailureDetail = failureDetail,
            Block = block,
            Gate = block ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) : null,
        };

        lock (_sync)
        {
            if (_devices.TryGetValue(id, out var device))
            {
                ApplyConnectConfig(device, config);
                return;
            }

            // 允许在 AddDevice 之前配置：设备出现时自动套用（测试里避免“先加设备后被默认成功连上”的竞态）。
            _pendingConnects[id] = config;
        }
    }

    /// <summary>Unblocks the connect attempt started with <see cref="SetConnectResult"/>'s block flag.</summary>
    public void ReleaseConnect(string id)
    {
        TaskCompletionSource<bool>? gate = null;
        lock (_sync)
        {
            if (_devices.TryGetValue(id, out var device))
            {
                gate = device.ConnectGate;
                device.ConnectGate = null;
            }
        }

        gate?.TrySetResult(true);
    }

    /// <summary>
    /// Configures whether subsequent <see cref="Disconnect"/> calls succeed. A failing disconnect emits
    /// <see cref="DeviceStatus.DisconnectFailed"/> (with <paramref name="failureDetail"/>), drops the fake's
    /// connection state like the real service does after releasing the session, and returns false.
    /// </summary>
    public void SetDisconnectResult(string id, bool succeed, string? failureDetail = null)
    {
        lock (_sync)
        {
            if (!_devices.TryGetValue(id, out var device))
            {
                throw new InvalidOperationException($"No fake device for '{id}'.");
            }

            device.DisconnectSucceeds = succeed;
            device.DisconnectFailureDetail = failureDetail;
        }
    }

    /// <summary>Marks enumeration complete and raises <see cref="EnumerationCompleted"/>.</summary>
    public void CompleteEnumeration()
    {
        lock (_sync)
        {
            _enumerationCompleted = true;
        }

        EnumerationCompleted?.Invoke();
    }

    /// <summary>
    /// Simulates the system closing an already-opened connection: the connection object may still exist
    /// (<see cref="IsConnected"/> stays true), but the sink is no longer opened and a
    /// <see cref="DeviceStatus.Disconnected"/> change is emitted, like the real service does on StateChanged.
    /// </summary>
    public void SimulateUnexpectedClose(string id)
    {
        lock (_sync)
        {
            if (!_devices.TryGetValue(id, out var device))
            {
                throw new InvalidOperationException($"No fake device for '{id}'.");
            }

            device.Opened = false;
        }

        ConnectionChanged?.Invoke(new ConnectionStateChange(id, false, DeviceStatus.Disconnected, null));
    }

    /// <inheritdoc />
    public void Start()
    {
        List<(string Id, string Name)> devices;
        bool completed;
        lock (_sync)
        {
            _started = true;
            devices = _devices.Select(pair => (pair.Key, pair.Value.Name)).ToList();
            completed = _enumerationCompleted;
        }

        foreach (var device in devices)
        {
            DeviceFound?.Invoke(device.Id, device.Name);
        }

        if (completed)
        {
            EnumerationCompleted?.Invoke();
        }
    }

    /// <inheritdoc />
    public void Refresh()
    {
        List<(string Id, string Name)> devices;
        lock (_sync)
        {
            devices = _devices.Select(pair => (pair.Key, pair.Value.Name)).ToList();
        }

        foreach (var device in devices)
        {
            DeviceFound?.Invoke(device.Id, device.Name);
        }
    }

    /// <inheritdoc />
    public bool IsConnected(string deviceId)
    {
        lock (_sync)
        {
            return _devices.TryGetValue(deviceId, out var device) && device.Connected;
        }
    }

    /// <inheritdoc />
    public bool IsOpened(string deviceId)
    {
        var hook = IsOpenedHook;
        if (hook is not null)
        {
            var overridden = hook(deviceId);
            if (overridden.HasValue)
            {
                return overridden.Value;
            }
        }

        lock (_sync)
        {
            return _devices.TryGetValue(deviceId, out var device) && device.Opened;
        }
    }

    /// <inheritdoc />
    public Task<BluetoothLinkState> QueryLinkAsync(string deviceId)
    {
        lock (_sync)
        {
            _linkQueryCalls++;
            return Task.FromResult(_devices.TryGetValue(deviceId, out var device)
                ? device.Link
                : BluetoothLinkState.Unknown);
        }
    }

    /// <inheritdoc />
    public async Task<bool> ConnectAsync(string deviceId)
    {
        TaskCompletionSource<bool>? gate = null;
        bool opened = false;
        bool unsupported = false;
        string? failureDetail = null;
        lock (_sync)
        {
            _connectCalls++;
            if (_devices.TryGetValue(deviceId, out var device))
            {
                opened = device.ConnectOpened;
                unsupported = device.ConnectUnsupported;
                failureDetail = device.ConnectFailureDetail;
                if (device.BlockNextConnect)
                {
                    device.BlockNextConnect = false;
                    gate = device.ConnectGate;
                }
            }
            else
            {
                failureDetail = "未知设备";
            }
        }

        if (gate is not null)
        {
            await gate.Task.ConfigureAwait(false);
        }

        if (unsupported)
        {
            SetClosed(deviceId);
            ConnectionChanged?.Invoke(new ConnectionStateChange(
                deviceId,
                false,
                DeviceStatus.Unsupported,
                "此设备不支持音频接收"));
            return false;
        }

        if (!opened)
        {
            SetClosed(deviceId);
            ConnectionChanged?.Invoke(new ConnectionStateChange(
                deviceId,
                false,
                DeviceStatus.ConnectFailed,
                failureDetail ?? "连接失败"));
            return false;
        }

        lock (_sync)
        {
            if (_devices.TryGetValue(deviceId, out var device))
            {
                device.Opened = true;
                device.Connected = true;
            }
        }

        if (!SuppressConnectedEvents)
        {
            ConnectionChanged?.Invoke(new ConnectionStateChange(deviceId, true, DeviceStatus.Connected, null));
        }

        return true;
    }

    /// <inheritdoc />
    public bool Disconnect(string deviceId, out string detail)
    {
        bool wasConnected;
        bool succeed = true;
        string? failureDetail = null;
        lock (_sync)
        {
            _disconnectCalls++;
            if (_devices.TryGetValue(deviceId, out var existing))
            {
                wasConnected = existing.Opened || existing.Connected;
                succeed = existing.DisconnectSucceeds;
                failureDetail = existing.DisconnectFailureDetail;
                existing.Opened = false;
                existing.Connected = false;
            }
            else
            {
                wasConnected = false;
            }
        }

        if (!succeed)
        {
            detail = failureDetail ?? "断开失败（连接可能仍在）";
            ConnectionChanged?.Invoke(new ConnectionStateChange(deviceId, true, DeviceStatus.DisconnectFailed, detail));
            return false;
        }

        detail = wasConnected ? "已断开" : "未连接";
        ConnectionChanged?.Invoke(new ConnectionStateChange(deviceId, false, DeviceStatus.Disconnected, null));
        return true;
    }

    /// <inheritdoc />
    public int DisconnectAll()
    {
        List<string> ids;
        lock (_sync)
        {
            _disconnectAllCalls++;
            ids = _devices
                .Where(pair => pair.Value.Opened || pair.Value.Connected)
                .Select(pair => pair.Key)
                .ToList();
        }

        var closed = 0;
        foreach (var id in ids)
        {
            if (Disconnect(id, out _))
            {
                closed++;
            }
        }

        return closed;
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

    private void SetClosed(string deviceId)
    {
        lock (_sync)
        {
            if (_devices.TryGetValue(deviceId, out var device))
            {
                device.Opened = false;
                device.Connected = false;
            }
        }
    }

    private static void ApplyConnectConfig(DeviceState device, PendingConnectConfig config)
    {
        device.ConnectOpened = config.Opened;
        device.ConnectUnsupported = config.Unsupported;
        device.ConnectFailureDetail = config.FailureDetail;
        device.BlockNextConnect = config.Block;
        device.ConnectGate = config.Gate;
    }

    private sealed class DeviceState
    {
        public required string Name { get; init; }

        public BluetoothLinkState Link { get; set; }

        public bool Opened { get; set; }

        public bool Connected { get; set; }

        public bool ConnectOpened { get; set; } = true;

        public bool ConnectUnsupported { get; set; }

        public string? ConnectFailureDetail { get; set; }

        public bool BlockNextConnect { get; set; }

        public TaskCompletionSource<bool>? ConnectGate { get; set; }

        public bool DisconnectSucceeds { get; set; } = true;

        public string? DisconnectFailureDetail { get; set; }
    }

    private sealed class PendingConnectConfig
    {
        public bool Opened { get; init; }

        public bool Unsupported { get; init; }

        public string? FailureDetail { get; init; }

        public bool Block { get; init; }

        public TaskCompletionSource<bool>? Gate { get; init; }
    }
}
