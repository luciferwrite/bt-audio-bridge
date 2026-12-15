using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTAudioBridge.Core.Audio;
using BTAudioBridge.Core.Models;
using BTAudioBridge.Core.Settings;
using BTAudioBridge.Core.Text;

namespace BTAudioBridge.Core.Devices;

/// <summary>
/// Single owner of the device list, connection lifecycle and auto-connect loops. Audio/volume events
/// are marshalled onto the UI thread through <see cref="IUiDispatcher"/>; user commands are expected
/// to be called on the UI thread. Every connect/disconnect/reconnect for one device is serialized by
/// a per-device <see cref="SemaphoreSlim"/>, and a run-scoped manual-disconnect hold (never persisted)
/// always wins over auto-connect: a late <c>Opened</c> event cannot flip a row back to connected while
/// a hold is set. The coordinator does not own the services: the app disposes the audio/volume
/// services, <see cref="ShutdownAsync"/> only cancels loops, disconnects and clears active audio targets
/// (loopback volume and endpoint gain).
/// </summary>
public sealed class DeviceCoordinator : INotifyPropertyChanged, IDisposable
{
    private const int ShutdownLoopWaitMs = 2000;

    private readonly object _sync = new();

    private readonly IAudioSinkService _audio;
    private readonly IDeviceVolumeService _volume;
    private readonly ISettingsStore _settings;
    private readonly IUiDispatcher _ui;
    private readonly Action<string>? _log;

    private readonly TimeSpan _unexpectedDisconnectDelay;
    private readonly TimeSpan _openedConfirmDelay;
    private readonly TimeSpan[] _linkedRetryDelays;
    private readonly TimeSpan[] _wakeRetryDelays;
    private readonly int _maxWakeAttempts;
    private readonly TimeSpan _notLinkedPollInterval;
    private readonly TimeSpan _notLinkedWakeInterval;

    private readonly ObservableCollection<DeviceRowViewModel> _devices = new();
    private readonly Dictionary<string, DeviceRowViewModel> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _manualDisconnects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LoopState> _loops = new(StringComparer.Ordinal);
    private readonly List<Task> _loopTasks = new();
    private readonly HashSet<string> _pendingReconnects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FailureRecord> _lastFailures = new(StringComparer.Ordinal);
    private Dictionary<string, DeviceAudioTarget> _publishedActive = new(StringComparer.Ordinal);

    private bool _started;
    private bool _enumerationDone;
    private bool _shuttingDown;
    private bool _disposed;

    private bool _canDisconnectAll;
    private int _connectedCount;
    private string _connectedSummary = UiText.ConnectedSummaryNone;
    private string _trayTooltip = UiText.TrayTooltipIdle;
    private bool _hasDevices;

    /// <summary>
    /// Creates a coordinator over the real (or fake) services. All arguments except
    /// <paramref name="options"/> and <paramref name="log"/> are required.
    /// </summary>
    public DeviceCoordinator(
        IAudioSinkService audio,
        IDeviceVolumeService volume,
        ISettingsStore settings,
        IUiDispatcher ui,
        AutoConnectOptions? options = null,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(volume);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(ui);

        _audio = audio;
        _volume = volume;
        _settings = settings;
        _ui = ui;
        _log = log;

        var effective = options ?? new AutoConnectOptions();
        _unexpectedDisconnectDelay = NormalizeDelay(effective.UnexpectedDisconnectDelay);
        _openedConfirmDelay = NormalizeDelay(effective.OpenedConfirmDelay);
        _linkedRetryDelays = NormalizeDelays(effective.LinkedRetryDelays);
        _wakeRetryDelays = NormalizeDelays(effective.WakeRetryDelays);
        _maxWakeAttempts = Math.Max(0, effective.MaxWakeAttempts);
        _notLinkedPollInterval = NormalizeDelay(effective.NotLinkedPollInterval);
        _notLinkedWakeInterval = NormalizeDelay(effective.NotLinkedWakeInterval);
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The device rows in discovery order, bound by the settings window.</summary>
    public ObservableCollection<DeviceRowViewModel> Devices => _devices;

    /// <summary>
    /// Whether "disconnect all" is currently meaningful: some row is connected/connecting/reconnecting,
    /// or some row has auto-connect on and is not manually held or unsupported.
    /// </summary>
    public bool CanDisconnectAll => _canDisconnectAll;

    /// <summary>Number of rows whose connection currently exists (including failed disconnects).</summary>
    public int ConnectedCount => _connectedCount;

    /// <summary>"已连接 N 台" or "未连接".</summary>
    public string ConnectedSummary => _connectedSummary;

    /// <summary>"蓝牙声桥 · 已连接 N 台" or "蓝牙声桥 · 后台运行中".</summary>
    public string TrayTooltip => _trayTooltip;

    /// <summary>Whether at least one paired A2DP sink device is known.</summary>
    public bool HasDevices => _hasDevices;

    /// <summary>
    /// Subscribes to the audio/volume events and starts both services. Safe to call more than once;
    /// after <see cref="Dispose"/> it does nothing.
    /// </summary>
    public void Start()
    {
        lock (_sync)
        {
            if (_disposed || _started)
            {
                return;
            }

            _started = true;
        }

        _audio.DeviceFound += OnDeviceFound;
        _audio.DeviceLost += OnDeviceLost;
        _audio.ConnectionChanged += OnConnectionChanged;
        _audio.EnumerationCompleted += OnEnumerationCompleted;
        _volume.Changed += OnVolumeChanged;

        try
        {
            _audio.Start();
        }
        catch (Exception ex)
        {
            Log($"启动设备枚举失败：{ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            _volume.Start();
        }
        catch (Exception ex)
        {
            Log($"启动音量服务失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Restarts device enumeration without changing existing connections, manual-disconnect holds,
    /// auto-connect switches or volumes.
    /// </summary>
    public void RefreshDevices()
    {
        lock (_sync)
        {
            if (_disposed || _shuttingDown)
            {
                return;
            }
        }

        Log("刷新设备列表");
        try
        {
            _audio.Refresh();
        }
        catch (Exception ex)
        {
            Log($"刷新设备列表失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Manual connect: clears the run-scoped hold, cancels the auto loop, then opens the sink through
    /// the per-device gate. A failure is shown as <see cref="DeviceStatus.ConnectFailed"/> with the
    /// event's actionable detail; the auto loop is re-armed when auto-connect is on. Unsupported is
    /// preserved and never auto-retried. If a hold is set while the connect is in flight (for example
    /// "disconnect all"), the late connection is disconnected again and the row ends manually
    /// disconnected.
    /// </summary>
    public async Task ConnectAsync(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        DeviceRowViewModel? row;
        lock (_sync)
        {
            if (_disposed || _shuttingDown)
            {
                return;
            }

            if (!_byId.TryGetValue(id, out row))
            {
                Log($"手动连接：未知设备 '{id}'");
                return;
            }

            if (row.Status == DeviceStatus.Unsupported)
            {
                return;
            }

            _manualDisconnects.Remove(id);
            CancelAutoLoopLocked(id);
        }

        var gate = GateFor(id);
        await gate.WaitAsync();

        try
        {
            var proceed = false;
            lock (_sync)
            {
                if (_disposed || _shuttingDown)
                {
                    return;
                }

                if (!_byId.TryGetValue(id, out row))
                {
                    return;
                }

                if (row.Status == DeviceStatus.Unsupported)
                {
                    return;
                }

                if (_manualDisconnects.Contains(id))
                {
                    // 全部断开在等门期间重新立了 hold：手动连接让位，保持手动断开。
                    row.ApplyStatus(DeviceStatus.ManualDisconnected);
                    RefreshDerivedLocked();
                    return;
                }

                if (row.IsConnected)
                {
                    return;
                }

                _lastFailures.Remove(id);
                row.ApplyStatus(DeviceStatus.Connecting);
                RefreshDerivedLocked();
                proceed = true;
            }

            if (!proceed)
            {
                return;
            }

            if (IsAudioOpened(id))
            {
                // 底层已经打开、只是界面还停在未连接：直接同步为已连接，避免重复 OpenAsync。
                lock (_sync)
                {
                    if (!_disposed
                        && _byId.TryGetValue(id, out var current)
                        && current.Status != DeviceStatus.Unsupported)
                    {
                        current.ApplyStatus(DeviceStatus.Connected);
                    }

                    PublishActiveVolumesLocked();
                    RefreshDerivedLocked();
                }

                VerifyManualConnected(row);
                return;
            }

            // 连接、确认、结果落盘（Connected/ConnectFailed/Unsupported）、hold 清理、自动重试
            // 与“确认后再次核对”都走与 ReconnectAsync 相同的共享解析器。
            await CompleteManualConnectAsync(row);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Manual disconnect: sets the run-scoped hold first, cancels the auto loop, then disconnects under
    /// the per-device gate. A row that was not connected becomes <see cref="DeviceStatus.ManualDisconnected"/>
    /// without touching the audio service. A failed disconnect keeps the connection and shows
    /// <see cref="DeviceStatus.DisconnectFailed"/> with the reason; the hold stays either way.
    /// </summary>
    public async Task DisconnectAsync(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        DeviceRowViewModel? row;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            if (!_byId.TryGetValue(id, out row))
            {
                Log($"手动断开：未知设备 '{id}'");
                return;
            }

            if (row.Status == DeviceStatus.Unsupported)
            {
                return;
            }

            _manualDisconnects.Add(id);
            CancelAutoLoopLocked(id);
        }

        await DisconnectRowCoreAsync(row, isShutdown: false);
    }

    /// <summary>
    /// "Disconnect all": sets a run-scoped hold and cancels the auto loop for every non-Unsupported
    /// row (Unsupported rows are left untouched), then disconnects connected/connecting rows through
    /// their gates and marks the remaining rows manually disconnected. In-flight connects are waited
    /// for and disconnected afterwards, so a late Opened cannot win.
    /// </summary>
    public async Task DisconnectAllAsync()
    {
        var gateRows = new List<DeviceRowViewModel>();

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            foreach (var row in _devices.ToArray())
            {
                if (row.Status == DeviceStatus.Unsupported)
                {
                    continue;
                }

                _manualDisconnects.Add(row.Id);
                CancelAutoLoopLocked(row.Id);
                if (NeedsGateForDisconnect(row))
                {
                    gateRows.Add(row);
                }
                else
                {
                    row.ApplyStatus(DeviceStatus.ManualDisconnected);
                }
            }

            RefreshDerivedLocked();
        }

        // 全部断开：在整个逐设备断开阶段抑制服务的级联恢复，避免断开 A 时为 B 安排恢复、
        // 而用户其实要求所有设备都断开。作用域覆盖门禁等待与所有逐行 Disconnect。
        using var cascadeScope = _audio.SuspendCascadeRestore();

        if (gateRows.Count > 0)
        {
            await Task.WhenAll(gateRows.Select(row => DisconnectRowCoreAsync(row, isShutdown: false)));
        }

        lock (_sync)
        {
            if (!_disposed)
            {
                RefreshDerivedLocked();
            }
        }
    }

    /// <summary>
    /// Reconnect (↻): clears the hold, cancels the auto loop, shows <see cref="DeviceStatus.Reconnecting"/>,
    /// disconnects the old connection (result ignored), opens a new one and confirms it. Auto-connect
    /// switch and volume are untouched; on failure the row shows the event's reason and auto-connect
    /// is re-armed when enabled.
    /// </summary>
    public async Task ReconnectAsync(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        DeviceRowViewModel? row;
        lock (_sync)
        {
            if (_disposed || _shuttingDown)
            {
                return;
            }

            if (!_byId.TryGetValue(id, out row))
            {
                Log($"重新连接：未知设备 '{id}'");
                return;
            }

            if (row.Status == DeviceStatus.Unsupported)
            {
                return;
            }

            _manualDisconnects.Remove(id);
            CancelAutoLoopLocked(id);
            row.ApplyStatus(DeviceStatus.Reconnecting);
            // Reconnecting 不算已连接：立即从活动音量集合移除，避免界面显示重连中而音量服务仍把它当活动设备。
            PublishActiveVolumesLocked();
            RefreshDerivedLocked();
        }

        var gate = GateFor(id);
        await gate.WaitAsync();

        try
        {
            lock (_sync)
            {
                if (_disposed || _shuttingDown)
                {
                    return;
                }

                if (!_byId.TryGetValue(id, out row) || row.Status == DeviceStatus.Unsupported)
                {
                    return;
                }

                if (_manualDisconnects.Contains(id))
                {
                    row.ApplyStatus(DeviceStatus.ManualDisconnected);
                    RefreshDerivedLocked();
                    return;
                }

                _lastFailures.Remove(id);
            }

            // 旧连接能断就断；不存在或失败都直接尝试重新打开。hold 已清，Reconnecting 状态由本流程负责。
            CallDisconnect(id);
            lock (_sync)
            {
                if (_disposed || _shuttingDown)
                {
                    return;
                }

                if (!_byId.TryGetValue(id, out row) || row.Status == DeviceStatus.Unsupported)
                {
                    return;
                }

                if (_manualDisconnects.Contains(id))
                {
                    // 断开旧连接期间“全部断开”立了 hold：让位，保持手动断开。
                    row.ApplyStatus(DeviceStatus.ManualDisconnected);
                    RefreshDerivedLocked();
                    return;
                }

                _lastFailures.Remove(id);
            }

            // 与手动 ConnectAsync 共用同一套结果解析：Unsupported/hold/退出/Connected/ConnectFailed、
            // 清理断开、失败后重新拉起自动循环，以及确认后的链路复核。
            await CompleteManualConnectAsync(row);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Toggles auto-connect for one device and saves the setting. Turning it off cancels the auto loop
    /// and leaves an existing connection alone (a disconnected row becomes <see cref="DeviceStatus.Disconnected"/>);
    /// a manual-disconnect hold is not cleared. Turning it on clears the hold and, when disconnected,
    /// immediately restarts the auto loop.
    /// </summary>
    public void SetAutoConnect(string id, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        lock (_sync)
        {
            if (_disposed || _shuttingDown)
            {
                return;
            }

            if (!_byId.TryGetValue(id, out var row))
            {
                Log($"设置自动连接：未知设备 '{id}'");
                return;
            }

            _settings.Current.SetAutoConnectEnabled(id, enabled);
            row.SetAutoConnect(enabled);

            if (!enabled)
            {
                CancelAutoLoopLocked(id);
                if (!row.IsConnected && row.Status != DeviceStatus.Unsupported)
                {
                    row.ApplyStatus(DeviceStatus.Disconnected);
                }
            }
            else
            {
                _manualDisconnects.Remove(id);
                if (!row.IsConnected && row.Status != DeviceStatus.Unsupported)
                {
                    EnsureAutoLoopLocked(row);
                }
            }

            RefreshDerivedLocked();
            Log($"自动连接开关：{row.Name} → {(enabled ? "开" : "关")}");
        }

        SaveSettings();
    }

    /// <summary>
    /// Sets the desired volume in percent (clamped 0..100), persists it, updates the row and - when the
    /// device is connected - calls <see cref="IDeviceVolumeService.SetDesiredVolume"/> while keeping the
    /// row's gain in the active target set. A disconnected device keeps the value for the next
    /// connection; no <c>SetActiveDevices</c> call is made here.
    /// </summary>
    public void SetVolume(string id, int percent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var clamped = Math.Clamp(percent, 0, 100);

        lock (_sync)
        {
            if (_disposed || _shuttingDown)
            {
                return;
            }

            if (!_byId.TryGetValue(id, out var row))
            {
                Log($"设置音量：未知设备 '{id}'");
                return;
            }

            _settings.Current.SetVolume(id, clamped / 100f);
            row.SetVolumePercent(clamped);

            if (row.IsConnected)
            {
                if (!_publishedActive.ContainsKey(id))
                {
                    PublishActiveVolumesLocked();
                }

                try
                {
                    _volume.SetDesiredVolume(id, clamped / 100f);
                }
                catch (Exception ex)
                {
                    Log($"设置音量失败：{row.Name}：{ex.GetType().Name}: {ex.Message}");
                }

                if (_publishedActive.ContainsKey(id))
                {
                    _publishedActive[id] = _publishedActive[id] with { Volume = clamped / 100f };
                }
            }
        }

        SaveSettings();
    }

    /// <summary>
    /// Sets the desired A2DP endpoint gain in dB (normalized through <see cref="AudioGain.Normalize"/> to
    /// 0..24 dB in 0.5 dB steps), persists it, updates the row and - when the device is connected -
    /// calls <see cref="IDeviceVolumeService.SetDesiredGain"/> while keeping the row's volume and gain in
    /// the active target set. A disconnected device only stores the value and updates its row for the
    /// next connection; no <c>SetActiveDevices</c>/<c>SetDesiredGain</c> call is made for it.
    /// </summary>
    public void SetGain(string id, double gainDb)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var normalized = AudioGain.Normalize(gainDb);

        lock (_sync)
        {
            if (_disposed || _shuttingDown)
            {
                return;
            }

            if (!_byId.TryGetValue(id, out var row))
            {
                Log($"设置增益：未知设备 '{id}'");
                return;
            }

            _settings.Current.SetGain(id, normalized);
            row.SetGainDb(normalized);

            var pushed = false;
            if (row.IsConnected)
            {
                if (!_publishedActive.ContainsKey(id))
                {
                    PublishActiveVolumesLocked();
                }

                try
                {
                    _volume.SetDesiredGain(id, (float)normalized);
                    pushed = true;
                }
                catch (Exception ex)
                {
                    Log($"设置增益失败：{row.Name}：{ex.GetType().Name}: {ex.Message}");
                }

                if (_publishedActive.ContainsKey(id))
                {
                    _publishedActive[id] = _publishedActive[id] with { GainDb = (float)normalized };
                }
            }

            if (!row.IsConnected || pushed)
            {
                Log($"设置增益：{row.Name} → {AudioGain.Format(normalized)} dB");
            }
        }

        SaveSettings();
    }

    /// <summary>
    /// Shuts the coordinator down: marks it as shutting down, cancels every auto loop, disconnects all
    /// rows (waiting for in-flight connects through their gates), waits for the loops best-effort and
    /// clears the active volume set. Safe to call more than once; does not dispose the services.
    /// </summary>
    public async Task ShutdownAsync()
    {
        var gateRows = new List<DeviceRowViewModel>();
        List<Task> loopTasks;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _shuttingDown = true;
            CancelAllAutoLoopsLocked();
            loopTasks = _loopTasks.ToList();

            foreach (var row in _devices.ToArray())
            {
                if (row.Status == DeviceStatus.Unsupported)
                {
                    continue;
                }

                if (NeedsGateForDisconnect(row))
                {
                    gateRows.Add(row);
                }
                else
                {
                    row.ApplyStatus(DeviceStatus.Disconnected);
                }
            }

            RefreshDerivedLocked();
        }

        // 退出同样等价于“全部断开”：抑制级联恢复，避免退出过程中有设备被后台重开；真正的
        // 在途恢复由 Connected 安全网（CleanupLateOpenedAsync）收尾。
        using var cascadeScope = _audio.SuspendCascadeRestore();

        if (gateRows.Count > 0)
        {
            await Task.WhenAll(gateRows.Select(row => DisconnectRowCoreAsync(row, isShutdown: true)));
        }

        if (loopTasks.Count > 0)
        {
            using var waitCts = new CancellationTokenSource();
            var timeout = Task.Delay(ShutdownLoopWaitMs, waitCts.Token);
            await Task.WhenAny(Task.WhenAll(loopTasks), timeout);
            waitCts.Cancel();
        }

        lock (_sync)
        {
            if (!_disposed)
            {
                PublishActiveVolumesLocked();
                RefreshDerivedLocked();
            }
        }
    }

    /// <summary>
    /// Cancels/releases the auto loops and unsubscribes from the services and rows. Idempotent; does not
    /// dispose the audio/volume services (the app owns them) and does not itself disconnect anything
    /// (call <see cref="ShutdownAsync"/> for an orderly exit).
    /// </summary>
    public void Dispose()
    {
        List<LoopState> loops;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _shuttingDown = true;
            loops = _loops.Values.ToList();
            _loops.Clear();
            _pendingReconnects.Clear();
            foreach (var loop in loops)
            {
                try
                {
                    loop.Cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            foreach (var row in _devices)
            {
                row.PropertyChanged -= OnRowPropertyChanged;
            }
        }

        _audio.DeviceFound -= OnDeviceFound;
        _audio.DeviceLost -= OnDeviceLost;
        _audio.ConnectionChanged -= OnConnectionChanged;
        _audio.EnumerationCompleted -= OnEnumerationCompleted;
        _volume.Changed -= OnVolumeChanged;

        // 正在退出的循环会在 finally 里释放自己的 CTS；已结束的循环在这里兜底释放。
        foreach (var loop in loops)
        {
            if (loop.Task is { IsCompleted: true })
            {
                try
                {
                    loop.Cts.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    // ---------------------------------------------------------------------
    // Event marshalling
    // ---------------------------------------------------------------------

    private void OnDeviceFound(string id, string name)
    {
        PostToUi(() => HandleDeviceFoundLocked(id, name));
    }

    private void OnDeviceLost(string id)
    {
        PostToUi(() => HandleDeviceLostLocked(id));
    }

    private void OnConnectionChanged(ConnectionStateChange change)
    {
        PostToUi(() => HandleConnectionChangedLocked(change));
    }

    private void OnEnumerationCompleted()
    {
        PostToUi(HandleEnumerationCompletedLocked);
    }

    private void OnVolumeChanged(DeviceVolumeEvent change)
    {
        PostToUi(() => HandleVolumeChangedLocked(change));
    }

    private void PostToUi(Action action)
    {
        try
        {
            _ui.Post(() =>
            {
                try
                {
                    lock (_sync)
                    {
                        action();
                    }
                }
                catch (Exception ex)
                {
                    Log($"事件处理失败：{ex.GetType().Name}: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            Log($"调度 UI 更新失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------------
    // Event handlers (always run under _sync, on the UI thread in the app)
    // ---------------------------------------------------------------------

    private void HandleDeviceFoundLocked(string id, string name)
    {
        if (_disposed || _shuttingDown)
        {
            return;
        }

        if (_byId.ContainsKey(id))
        {
            // 已有行：刷新/重复的 DeviceFound 不动当前状态、自动开关和音量。
            return;
        }

        var autoConnect = _settings.Current.IsAutoConnectEnabled(id);
        var volumePercent = ToPercent(_settings.Current.GetVolume(id));
        var gainDb = _settings.Current.GetGain(id);
        var row = new DeviceRowViewModel(id, name, autoConnect, volumePercent, gainDb);
        row.PropertyChanged += OnRowPropertyChanged;
        _byId[id] = row;
        _devices.Add(row);
        _lastFailures.Remove(id);

        row.ApplyStatus(_manualDisconnects.Contains(id)
            ? DeviceStatus.ManualDisconnected
            : DeviceStatus.Disconnected);

        PublishActiveVolumesLocked();
        RefreshDerivedLocked();
        Log($"发现设备：{name}（自动连接{(autoConnect ? "开" : "关")}）");

        EnsureAutoLoopLocked(row);
    }

    private void HandleDeviceLostLocked(string id)
    {
        if (_disposed)
        {
            return;
        }

        if (!_byId.TryGetValue(id, out var row))
        {
            return;
        }

        CancelAutoLoopLocked(id);
        _pendingReconnects.Remove(id);
        row.PropertyChanged -= OnRowPropertyChanged;
        _byId.Remove(id);
        _devices.Remove(row);
        _lastFailures.Remove(id);
        // _manualDisconnects 故意保留：手动断开按设备 ID 在本次运行内有效，设备临时消失再出现仍压住自动连接。

        PublishActiveVolumesLocked();
        RefreshDerivedLocked();
        Log($"设备已移除：{row.Name}");
    }

    private void HandleEnumerationCompletedLocked()
    {
        if (_disposed || _shuttingDown)
        {
            return;
        }

        _enumerationDone = true;
        foreach (var row in _devices.ToArray())
        {
            EnsureAutoLoopLocked(row);
        }

        RefreshDerivedLocked();
    }

    private void HandleConnectionChangedLocked(ConnectionStateChange change)
    {
        if (_disposed)
        {
            return;
        }

        if (!_byId.TryGetValue(change.DeviceId, out var row))
        {
            return;
        }

        if (change.Status == DeviceStatus.Unsupported)
        {
            ApplyUnsupportedLocked(row, change.Detail);
            return;
        }

        if (change.Status == DeviceStatus.ConnectFailed)
        {
            RecordFailureLocked(row.Id, change);
            if (row.Status != DeviceStatus.Unsupported
                && (row.Status == DeviceStatus.Connecting
                    || row.Status == DeviceStatus.Reconnecting
                    || row.Status == DeviceStatus.ConnectFailed))
            {
                row.ApplyStatus(DeviceStatus.ConnectFailed, change.Detail);
            }
            else if (row.Status == DeviceStatus.Connected || row.Status == DeviceStatus.DisconnectFailed)
            {
                // 级联恢复或其它后台重开失败时，行可能仍显示“已连接”，但底层会话已经不在。
                // 锁内不能调用音频层，交给异步核对：IsOpened 为 false 就降级并允许自动重连。
                _ = VerifyFailedRestoreAsync(row, change.Detail);
            }

            RefreshDerivedLocked();
            return;
        }

        if (change.Status == DeviceStatus.DisconnectFailed)
        {
            RecordFailureLocked(row.Id, change);
            if (row.Status != DeviceStatus.Unsupported
                && (row.Status == DeviceStatus.Connected || row.Status == DeviceStatus.DisconnectFailed))
            {
                row.ApplyStatus(DeviceStatus.DisconnectFailed, change.Detail);
            }

            RefreshDerivedLocked();
            return;
        }

        if (change.Status == DeviceStatus.Removed)
        {
            HandleDeviceLostLocked(change.DeviceId);
            return;
        }

        if (change.IsConnected)
        {
            if (row.Status == DeviceStatus.Unsupported)
            {
                return;
            }

            if (_manualDisconnects.Contains(row.Id) || _shuttingDown)
            {
                // 手动断开/全部断开已经立了 hold（或正在退出）：晚到的 Opened 不能把界面变回已连接。
                // 级联恢复或其它绕过协调器路径的打开不一定有连接流程负责收尾，因此立即走每设备
                // 门禁断开并保持手动断开/已断开。
                Log($"忽略晚到的已连接事件：{row.Name}（{(_manualDisconnects.Contains(row.Id) ? "手动断开进行中" : "正在退出")}）");
                _ = CleanupLateOpenedAsync(row);
                return;
            }

            row.ApplyStatus(DeviceStatus.Connected);
            _lastFailures.Remove(row.Id);
            PublishActiveVolumesLocked();
            RefreshDerivedLocked();
            return;
        }

        // 其余断开事件（真实服务在 StateChanged→Closed 时发 Disconnected）：只有此前确实已连接
        // （或断开失败但可能仍连着）且没有 hold、未在退出时，才视为意外掉线并延迟重连。
        // Connecting/Reconnecting/ManualDisconnected 等状态由命令流程负责，不在这里覆盖。
        if (change.Status == DeviceStatus.Disconnected
            && (row.Status == DeviceStatus.Connected || row.Status == DeviceStatus.DisconnectFailed)
            && !_manualDisconnects.Contains(row.Id)
            && !_shuttingDown)
        {
            row.ApplyStatus(DeviceStatus.Disconnected);
            PublishActiveVolumesLocked();
            RefreshDerivedLocked();
            Log($"意外断开：{row.Name}，稍后自动重连");
            ScheduleUnexpectedReconnectLocked(row);
        }
    }

    private void HandleVolumeChangedLocked(DeviceVolumeEvent change)
    {
        if (_disposed || _shuttingDown)
        {
            return;
        }

        if (!_byId.TryGetValue(change.DeviceId, out var row))
        {
            return;
        }

        switch (change.State)
        {
            case VolumeMapState.Warning:
                if (!row.IsConnected)
                {
                    return;
                }

                row.SetVolumeWarning(true);
                Log($"{UiText.VolumeWarning}：{row.Name}：{change.Detail ?? "无匹配会话"}");
                break;

            case VolumeMapState.Mapped:
                row.SetVolumeWarning(false);
                var readback = change.AppliedVolume.HasValue
                    ? string.Format(CultureInfo.InvariantCulture, "{0:0}%", change.AppliedVolume.Value * 100f)
                    : "未知";
                var readbackGain = change.AppliedGainDb.HasValue
                    ? string.Format(CultureInfo.InvariantCulture, "{0:0.0} dB", change.AppliedGainDb.Value)
                    : "未知";
                Log($"音量/增益已映射：{row.Name} 读回 {readback}，增益 {readbackGain}"
                    + (string.IsNullOrWhiteSpace(change.Detail) ? string.Empty : $"（{change.Detail}）"));
                break;

            case VolumeMapState.Unmapped:
                // Unmapped 只是“还没会话”，不设置警告；警告只在超时或映射后的应用失败时由 Warning 置位。
                Log($"音量/增益未映射：{row.Name}：{change.Detail ?? "无匹配会话"}");
                break;
        }
    }

    private void ApplyUnsupportedLocked(DeviceRowViewModel row, string? detail)
    {
        RecordFailureLocked(row.Id, new ConnectionStateChange(row.Id, false, DeviceStatus.Unsupported, detail));
        row.ApplyStatus(DeviceStatus.Unsupported, detail);
        CancelAutoLoopLocked(row.Id);
        PublishActiveVolumesLocked();
        RefreshDerivedLocked();
        Log($"设备不支持音频接收：{row.Name}（不再自动重试）");
    }

    private void RecordFailureLocked(string id, ConnectionStateChange change)
    {
        _lastFailures[id] = new FailureRecord(change.Status, change.Detail);
    }

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            RefreshDerivedLocked();
        }
    }

    // ---------------------------------------------------------------------
    // Auto-connect loops
    // ---------------------------------------------------------------------

    private bool IsAutoEligible(DeviceRowViewModel row)
    {
        lock (_sync)
        {
            return IsAutoEligibleLocked(row);
        }
    }

    private bool IsAutoEligibleLocked(DeviceRowViewModel row)
    {
        return !_disposed
            && !_shuttingDown
            && _enumerationDone
            && _byId.TryGetValue(row.Id, out var current)
            && ReferenceEquals(current, row)
            && row.AutoConnect
            && !_manualDisconnects.Contains(row.Id)
            && !row.IsConnected
            && row.Status != DeviceStatus.Unsupported;
    }

    private void EnsureAutoLoopLocked(DeviceRowViewModel row)
    {
        if (!IsAutoEligibleLocked(row) || _loops.ContainsKey(row.Id))
        {
            return;
        }

        StartAutoLoopLocked(row, TimeSpan.Zero);
    }

    private void ScheduleUnexpectedReconnectLocked(DeviceRowViewModel row)
    {
        if (!IsAutoEligibleLocked(row))
        {
            return;
        }

        if (_loops.ContainsKey(row.Id))
        {
            // 一个已决定收尾的自动循环还在退出（例如它刚写入 Connected，或正在做最后的确认）：
            // 这时候不能直接丢请求，记下来由 CleanupLoop 在循环真正退出后补一次延迟重连。
            _pendingReconnects.Add(row.Id);
            return;
        }

        StartAutoLoopLocked(row, _unexpectedDisconnectDelay);
    }

    /// <summary>Starts a loop while the caller holds <see cref="_sync"/>; one loop per device.</summary>
    private void StartAutoLoopLocked(DeviceRowViewModel row, TimeSpan initialDelay)
    {
        // 新循环本身就承载了重连需求，清掉可能残留的延迟重连请求。
        _pendingReconnects.Remove(row.Id);
        var state = new LoopState(new CancellationTokenSource());
        var task = Task.Run(() => AutoLoopAsync(row, initialDelay, state));
        state.Task = task;
        _loops[row.Id] = state;
        _loopTasks.Add(task);
    }

    private void CancelAutoLoopLocked(string id)
    {
        _pendingReconnects.Remove(id);
        if (_loops.Remove(id, out var state))
        {
            try
            {
                state.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void CancelAllAutoLoopsLocked()
    {
        _pendingReconnects.Clear();
        if (_loops.Count == 0)
        {
            return;
        }

        var states = _loops.Values.ToArray();
        _loops.Clear();
        foreach (var state in states)
        {
            try
            {
                state.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task AutoLoopAsync(DeviceRowViewModel row, TimeSpan initialDelay, LoopState state)
    {
        var id = row.Id;
        var ct = state.Cts.Token;

        try
        {
            if (!await DelayAsync(initialDelay, ct))
            {
                return;
            }

            var wakeAttempts = 0;
            long lastWakeTimestamp = 0;
            var linkedRetryIndex = 0;

            while (true)
            {
                if (ct.IsCancellationRequested || !IsAutoEligible(row))
                {
                    return;
                }

                BluetoothLinkState link;
                try
                {
                    link = await _audio.QueryLinkAsync(id);
                }
                catch (Exception ex)
                {
                    Log($"查询蓝牙链路失败：{row.Name}：{ex.GetType().Name}: {ex.Message}");
                    link = BluetoothLinkState.Unknown;
                }

                if (ct.IsCancellationRequested || !IsAutoEligible(row))
                {
                    return;
                }

                if (link == BluetoothLinkState.NotLinked)
                {
                    linkedRetryIndex = 0;
                    var wakeAllowed = wakeAttempts < _maxWakeAttempts;
                    if (!wakeAllowed
                        && _notLinkedWakeInterval > TimeSpan.Zero
                        && lastWakeTimestamp != 0
                        && Stopwatch.GetElapsedTime(lastWakeTimestamp) >= _notLinkedWakeInterval)
                    {
                        // 轮询期间每隔 NotLinkedWakeInterval 允许再唤醒一次（只放行一次）。
                        wakeAttempts = Math.Max(0, _maxWakeAttempts - 1);
                        wakeAllowed = true;
                    }

                    if (wakeAllowed)
                    {
                        wakeAttempts++;
                        lastWakeTimestamp = Stopwatch.GetTimestamp();
                        var outcome = await TryAutoConnectAsync(row, DeviceStatus.BluetoothNotConnected, ct);
                        if (outcome != AttemptOutcome.Retry)
                        {
                            return;
                        }

                        TimeSpan delay;
                        if (wakeAttempts < _maxWakeAttempts && _wakeRetryDelays.Length > 0)
                        {
                            delay = _wakeRetryDelays[Math.Min(wakeAttempts - 1, _wakeRetryDelays.Length - 1)];
                        }
                        else
                        {
                            delay = _notLinkedPollInterval;
                        }

                        if (!await DelayAsync(delay, ct))
                        {
                            return;
                        }
                    }
                    else
                    {
                        // 唤醒次数耗尽：报告蓝牙未连接，按 NotLinkedPollInterval 轮询链路。
                        if (!await SetAutoStatusAsync(row, DeviceStatus.BluetoothNotConnected, ct))
                        {
                            return;
                        }

                        if (!await DelayAsync(_notLinkedPollInterval, ct))
                        {
                            return;
                        }
                    }

                    continue;
                }

                // Linked / Unknown：链路已通（或未知不拦），按退避节奏尝试连接。
                wakeAttempts = 0;
                var linkedOutcome = await TryAutoConnectAsync(row, DeviceStatus.Waiting, ct);
                if (linkedOutcome != AttemptOutcome.Retry)
                {
                    return;
                }

                var retryDelay = _linkedRetryDelays.Length == 0
                    ? _notLinkedPollInterval
                    : _linkedRetryDelays[Math.Min(linkedRetryIndex, _linkedRetryDelays.Length - 1)];
                linkedRetryIndex++;
                if (!await DelayAsync(retryDelay, ct))
                {
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            Log($"自动连接循环异常：{row.Name}：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            CleanupLoop(row, state);
        }
    }

    private void CleanupLoop(DeviceRowViewModel row, LoopState state)
    {
        lock (_sync)
        {
            if (_loops.TryGetValue(row.Id, out var current) && ReferenceEquals(current, state))
            {
                _loops.Remove(row.Id);
            }

            if (state.Task is not null)
            {
                _loopTasks.Remove(state.Task);
            }

            // 若意外掉线发生在该循环退出前（_loops 仍登记着它），这里补上被延迟的自动重连。
            // 只有当前没有别的循环、且自动连接资格仍成立（自动开、未被手动按住、未退出、
            // 设备仍在且未连接）时才启动；手动连接/自动关闭/全部断开等已覆盖该请求。
            if (_pendingReconnects.Remove(row.Id)
                && !_loops.ContainsKey(row.Id)
                && IsAutoEligibleLocked(row))
            {
                StartAutoLoopLocked(row, _unexpectedDisconnectDelay);
            }
        }

        state.Cts.Dispose();
    }

    private async Task<bool> SetAutoStatusAsync(DeviceRowViewModel row, DeviceStatus status, CancellationToken ct)
    {
        var ok = false;
        await RunOnUiAsync(() =>
        {
            if (ct.IsCancellationRequested || !IsAutoEligibleLocked(row))
            {
                return;
            }

            // 轮询只更新“蓝牙未连接”状态时保留最近一次失败原因（直到下一次尝试开始才清空），
            // 避免每次轮询都把界面上可操作的原因冲掉。
            row.ApplyStatus(status, row.Status == status ? row.Detail : null);
            RefreshDerivedLocked();
            ok = true;
        });
        return ok;
    }

    /// <summary>Runs one auto-connect attempt under the per-device gate. Returns Retry on an eligible failure.</summary>
    private async Task<AttemptOutcome> TryAutoConnectAsync(DeviceRowViewModel row, DeviceStatus failureStatus, CancellationToken ct)
    {
        var id = row.Id;
        var gate = GateFor(id);
        try
        {
            await gate.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return AttemptOutcome.Stop;
        }

        try
        {
            if (ct.IsCancellationRequested)
            {
                return AttemptOutcome.Stop;
            }

            var started = false;
            await RunOnUiAsync(() =>
            {
                if (ct.IsCancellationRequested || !IsAutoEligibleLocked(row))
                {
                    return;
                }

                _lastFailures.Remove(id);
                row.ApplyStatus(DeviceStatus.Connecting);
                started = true;
            });

            if (!started)
            {
                return AttemptOutcome.Stop;
            }

            var connectResult = false;
            string? errorDetail = null;
            try
            {
                connectResult = await _audio.ConnectAsync(id);
            }
            catch (Exception ex)
            {
                errorDetail = $"{ex.GetType().Name}: {ex.Message}";
                Log($"连接 {row.Name} 时出错：{errorDetail}");
            }

            return await ResolveAutoAttemptAsync(row, connectResult, errorDetail, failureStatus, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<AttemptOutcome> ResolveAutoAttemptAsync(
        DeviceRowViewModel row,
        bool connectResult,
        string? errorDetail,
        DeviceStatus failureStatus,
        CancellationToken ct)
    {
        var id = row.Id;
        var opened = false;
        if (connectResult)
        {
            if (_openedConfirmDelay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(_openedConfirmDelay, ct);
                }
                catch (OperationCanceledException)
                {
                    // 被取消（手动断开/关闭自动/退出）时仍按结果收尾：已打开就先断开。
                }
            }

            opened = IsAudioOpened(id);
        }

        var audioConnected = opened || IsAudioConnected(id);

        // 以下状态在 UI 线程上决定；若需要断开，断开动作在锁外执行。
        var outcome = AttemptOutcome.Stop;
        var disconnectFirst = false;
        var setManualAfter = false;
        var setDisconnectedAfter = false;
        var appliedConnected = false;

        await RunOnUiAsync(() =>
        {
            if (_disposed)
            {
                disconnectFirst = audioConnected;
                outcome = AttemptOutcome.Stop;
                return;
            }

            if (!_byId.TryGetValue(id, out var current) || !ReferenceEquals(current, row))
            {
                disconnectFirst = audioConnected;
                outcome = AttemptOutcome.Stop;
                return;
            }

            if (opened)
            {
                if (_manualDisconnects.Contains(id))
                {
                    // hold 优先：连接虽已打开，但要断掉并保持手动断开。
                    disconnectFirst = true;
                    setManualAfter = true;
                    outcome = AttemptOutcome.Stop;
                    return;
                }

                if (_shuttingDown)
                {
                    disconnectFirst = audioConnected;
                    setDisconnectedAfter = true;
                    outcome = AttemptOutcome.Stop;
                    return;
                }

                // 自动开/关、手动连接/重连取消自动循环都无妨：底层已打开就如实显示已连接
                // （关闭自动连接不主动断开已连接设备）。
                row.ApplyStatus(DeviceStatus.Connected);
                PublishActiveVolumesLocked();
                appliedConnected = true;
                outcome = AttemptOutcome.Stop;
                return;
            }

            _lastFailures.TryGetValue(id, out var failure);
            if (row.Status == DeviceStatus.Unsupported || failure?.Status == DeviceStatus.Unsupported)
            {
                if (row.Status != DeviceStatus.Unsupported)
                {
                    row.ApplyStatus(DeviceStatus.Unsupported, failure?.Detail);
                }

                CancelAutoLoopLocked(id);
                PublishActiveVolumesLocked();
                outcome = AttemptOutcome.Stop;
                return;
            }

            if (_manualDisconnects.Contains(id))
            {
                disconnectFirst = audioConnected;
                setManualAfter = true;
                outcome = AttemptOutcome.Stop;
                return;
            }

            if (_shuttingDown)
            {
                disconnectFirst = audioConnected;
                setDisconnectedAfter = true;
                outcome = AttemptOutcome.Stop;
                return;
            }

            if (!row.AutoConnect)
            {
                // 自动连接在尝试期间被关掉：SetAutoConnect(false) 已把未连接行设为 Disconnected。
                if (row.Status != DeviceStatus.Disconnected && row.Status != DeviceStatus.Unsupported)
                {
                    row.ApplyStatus(DeviceStatus.Disconnected);
                }

                outcome = AttemptOutcome.Stop;
                return;
            }

            if (ct.IsCancellationRequested || !IsAutoEligibleLocked(row))
            {
                // 手动连接/重连/其他流程接管：状态由命令流程负责，这里不覆盖。
                outcome = AttemptOutcome.Stop;
                return;
            }

            // 自动重试同样要把失败原因带到 Waiting / BluetoothNotConnected：真实事件通常带
            // 中文原因；没有事件原因时给出可操作的重试说明，不能让界面只显示笼统的等待文案。
            var detail = failure?.Detail;
            if (string.IsNullOrWhiteSpace(detail))
            {
                detail = errorDetail;
            }

            if (string.IsNullOrWhiteSpace(detail))
            {
                detail = failureStatus == DeviceStatus.Waiting
                    ? UiText.AutoRetryWaitingDetail
                    : UiText.AutoRetryBluetoothNotConnectedDetail;
            }

            row.ApplyStatus(failureStatus, detail);
            outcome = AttemptOutcome.Retry;
        });

        var disconnectSucceeded = true;
        string? disconnectDetail = null;
        if (disconnectFirst)
        {
            (disconnectSucceeded, disconnectDetail) = DisconnectAudioWithResult(id);
        }

        if (setManualAfter || setDisconnectedAfter)
        {
            await RunOnUiAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (!_byId.TryGetValue(id, out var current) || !ReferenceEquals(current, row))
                {
                    PublishActiveVolumesLocked();
                    return;
                }

                if (row.Status == DeviceStatus.Unsupported)
                {
                    RefreshDerivedLocked();
                    return;
                }

                if (setManualAfter)
                {
                    // hold 优先：断开成功才是手动断开；断开失败说明连接可能仍在，保留失败状态与 hold。
                    if (disconnectSucceeded)
                    {
                        row.ApplyStatus(DeviceStatus.ManualDisconnected);
                    }
                    else
                    {
                        row.ApplyStatus(DeviceStatus.DisconnectFailed, disconnectDetail);
                    }
                }
                else
                {
                    row.ApplyStatus(DeviceStatus.Disconnected);
                }

                PublishActiveVolumesLocked();
            });
        }
        else if (disconnectFirst)
        {
            await RunOnUiAsync(PublishActiveVolumesLocked);
        }

        // 最终复核：确认窗口里（或写入 Connected 的瞬间）链路可能已经断开，而那时的 Disconnected
        // 事件因为行还停在 Connecting/Reconnecting 被忽略了。此时降级为 Disconnected 并补一次延迟
        // 重连；如果当前循环还登记在 _loops，请求会由 CleanupLoop 补发，不会丢。
        if (appliedConnected && !IsAudioOpened(id))
        {
            await RunOnUiAsync(() => HandleStaleConnectedLocked(row));
        }

        return outcome;
    }

    /// <summary>
    /// Shared post-attempt resolver for manual <see cref="ConnectAsync"/> and <see cref="ReconnectAsync"/>.
    /// The caller already holds the per-device gate and has put the row in Connecting/Reconnecting with
    /// stale failure details cleared. This method calls <c>ConnectAsync</c>, confirms <c>IsOpened</c>,
    /// applies Unsupported / hold / shutdown / Connected / ConnectFailed, cleans up a connection that
    /// must not survive (ManualDisconnected, DisconnectFailed on a failed disconnect, or Disconnected on
    /// shutdown), re-arms auto-connect on failure, and re-verifies a freshly written Connected so a close
    /// that raced the confirmation cannot leave a stale Connected row.
    /// </summary>
    private async Task CompleteManualConnectAsync(DeviceRowViewModel row)
    {
        var id = row.Id;
        var connectResult = false;
        string? errorDetail = null;
        try
        {
            connectResult = await _audio.ConnectAsync(id);
        }
        catch (Exception ex)
        {
            errorDetail = $"{ex.GetType().Name}: {ex.Message}";
            Log($"连接 {row.Name} 时出错：{errorDetail}");
        }

        var opened = false;
        if (connectResult)
        {
            await DelayQuietlyAsync(_openedConfirmDelay);
            opened = IsAudioOpened(id);
        }

        var audioConnected = opened || IsAudioConnected(id);
        var needDisconnect = false;
        var appliedConnected = false;

        lock (_sync)
        {
            if (_disposed || !_byId.TryGetValue(id, out var current) || !ReferenceEquals(current, row))
            {
                needDisconnect = audioConnected;
            }
            else
            {
                _lastFailures.TryGetValue(id, out var failure);
                var unsupported = row.Status == DeviceStatus.Unsupported
                    || failure?.Status == DeviceStatus.Unsupported;
                if (unsupported)
                {
                    if (row.Status != DeviceStatus.Unsupported)
                    {
                        row.ApplyStatus(DeviceStatus.Unsupported, failure?.Detail);
                    }

                    CancelAutoLoopLocked(id);
                    PublishActiveVolumesLocked();
                    RefreshDerivedLocked();
                }
                else if (_manualDisconnects.Contains(id) || _shuttingDown)
                {
                    needDisconnect = audioConnected;
                    row.ApplyStatus(_manualDisconnects.Contains(id)
                        ? DeviceStatus.ManualDisconnected
                        : DeviceStatus.Disconnected);
                    RefreshDerivedLocked();
                }
                else if (opened)
                {
                    row.ApplyStatus(DeviceStatus.Connected);
                    PublishActiveVolumesLocked();
                    RefreshDerivedLocked();
                    appliedConnected = true;
                }
                else
                {
                    row.ApplyStatus(DeviceStatus.ConnectFailed, failure?.Detail ?? errorDetail);
                    PublishActiveVolumesLocked();
                    RefreshDerivedLocked();
                }
            }
        }

        if (needDisconnect)
        {
            var (disconnectSucceeded, disconnectDetail) = DisconnectAudioWithResult(id);
            lock (_sync)
            {
                if (!_disposed
                    && _byId.TryGetValue(id, out var current)
                    && ReferenceEquals(current, row)
                    && row.Status != DeviceStatus.Unsupported)
                {
                    if (_manualDisconnects.Contains(id))
                    {
                        if (disconnectSucceeded)
                        {
                            row.ApplyStatus(DeviceStatus.ManualDisconnected);
                        }
                        else
                        {
                            row.ApplyStatus(DeviceStatus.DisconnectFailed, disconnectDetail);
                        }
                    }
                    else
                    {
                        row.ApplyStatus(DeviceStatus.Disconnected);
                    }
                }

                PublishActiveVolumesLocked();
                RefreshDerivedLocked();
            }
        }

        // 失败且自动开时，把自动循环重新拉起来在后台重试；hold/Unsupported/已连接/退出时不启动。
        lock (_sync)
        {
            TryArmAutoLoopLocked(id, row);
        }

        if (appliedConnected)
        {
            VerifyManualConnected(row);
        }

        // 收尾再对齐一次活动音量集合：无论成功、失败还是 hold/退出收尾，Active 必须等于当前
        // 已连接行集合（失败分支不重发集合时，之前 Connected/Reconnecting 的残留会被留下）。
        lock (_sync)
        {
            PublishActiveVolumesLocked();
        }
    }

    /// <summary>
    /// Starts the auto loop for a failed manual attempt when eligible (auto on, not held, not
    /// Unsupported, not connected, not shutting down, row still current). Caller holds <see cref="_sync"/>.
    /// </summary>
    private bool TryArmAutoLoopLocked(string id, DeviceRowViewModel row)
    {
        if (_disposed || _shuttingDown
            || !_byId.TryGetValue(id, out var current)
            || !ReferenceEquals(current, row)
            || !row.AutoConnect
            || _manualDisconnects.Contains(id)
            || row.Status == DeviceStatus.Unsupported
            || row.IsConnected)
        {
            return false;
        }

        EnsureAutoLoopLocked(row);
        return true;
    }

    /// <summary>
    /// Re-verifies a Connected status written by a manual attempt against the audio layer. A close that
    /// raced the confirmation (and was therefore ignored while the row was Connecting/Reconnecting) is
    /// downgraded here; auto-connect is re-scheduled when enabled.
    /// </summary>
    private void VerifyManualConnected(DeviceRowViewModel row)
    {
        if (IsAudioOpened(row.Id))
        {
            return;
        }

        lock (_sync)
        {
            HandleStaleConnectedLocked(row);
        }
    }

    /// <summary>
    /// Handles a connection that closed between the confirmation check and the Connected write (or
    /// immediately after): downgrades a still-Connected row and schedules/defers auto-reconnect when
    /// auto-connect is on. Used by the auto loop and manual attempts. Caller holds <see cref="_sync"/>.
    /// </summary>
    private void HandleStaleConnectedLocked(DeviceRowViewModel row)
    {
        if (_disposed || _shuttingDown)
        {
            return;
        }

        var id = row.Id;
        if (!_byId.TryGetValue(id, out var current) || !ReferenceEquals(current, row))
        {
            return;
        }

        if (_manualDisconnects.Contains(id) || row.Status == DeviceStatus.Unsupported)
        {
            return;
        }

        if (row.Status == DeviceStatus.Connected)
        {
            row.ApplyStatus(DeviceStatus.Disconnected);
            PublishActiveVolumesLocked();
            RefreshDerivedLocked();
            Log($"连接确认后链路已断开：{row.Name}"
                + (row.AutoConnect ? "，稍后自动重连" : string.Empty));
        }

        if (row.Status == DeviceStatus.Disconnected && row.AutoConnect)
        {
            // Auto on: the normal unexpected-disconnect path. If a loop is still winding down (e.g., the
            // auto loop that just wrote Connected), ScheduleUnexpectedReconnectLocked defers this request
            // to CleanupLoop; otherwise it starts a new delayed loop immediately.
            ScheduleUnexpectedReconnectLocked(row);
        }
    }

    /// <summary>
    /// Safety net for a late Opened/Connected event while the row is under a run-scoped manual hold or the
    /// coordinator is shutting down. Such opens can bypass the coordinator's connect flows (notably the
    /// audio service's cascade restore); immediately disconnect through the per-device gate and keep the
    /// row manually disconnected (or disconnected during shutdown). A failed disconnect keeps the hold and
    /// surfaces DisconnectFailed with the reason.
    /// </summary>
    private async Task CleanupLateOpenedAsync(DeviceRowViewModel row)
    {
        try
        {
            // Leave the event handler's _sync critical section before touching the audio layer.
            await Task.Yield();

            var id = row.Id;
            var gate = GateFor(id);
            await gate.WaitAsync();
            try
            {
                bool held;
                bool shuttingDown;
                lock (_sync)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    if (!_byId.TryGetValue(id, out var current) || !ReferenceEquals(current, row))
                    {
                        return;
                    }

                    if (row.Status == DeviceStatus.Unsupported)
                    {
                        return;
                    }

                    held = _manualDisconnects.Contains(id);
                    shuttingDown = _shuttingDown;
                    if (!held && !shuttingDown)
                    {
                        // 用户已重新点连接/自动开已恢复：由对应流程接管，不要误断。
                        return;
                    }
                }

                var audioPresent = IsAudioOpened(id) || IsAudioConnected(id);
                var disconnectSucceeded = true;
                string? disconnectDetail = null;
                if (audioPresent)
                {
                    (disconnectSucceeded, disconnectDetail) = DisconnectAudioWithResult(id);
                }

                lock (_sync)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    if (!_byId.TryGetValue(id, out var current) || !ReferenceEquals(current, row))
                    {
                        return;
                    }

                    if (row.Status == DeviceStatus.Unsupported)
                    {
                        return;
                    }

                    if (held)
                    {
                        if (audioPresent)
                        {
                            if (disconnectSucceeded)
                            {
                                row.ApplyStatus(DeviceStatus.ManualDisconnected);
                            }
                            else
                            {
                                row.ApplyStatus(DeviceStatus.DisconnectFailed, disconnectDetail);
                            }
                        }
                        else if (row.Status != DeviceStatus.DisconnectFailed)
                        {
                            // Nothing left to disconnect; keep the hold visible as manually disconnected.
                            row.ApplyStatus(DeviceStatus.ManualDisconnected);
                        }
                    }
                    else if (shuttingDown)
                    {
                        row.ApplyStatus(DeviceStatus.Disconnected);
                    }
                    else if (row.IsConnected)
                    {
                        // Hold/shutdown was lifted while the cleanup was running; it still disconnected a
                        // connection that opened under the hold, so do not leave a stale Connected row.
                        row.ApplyStatus(DeviceStatus.Disconnected);
                    }

                    PublishActiveVolumesLocked();
                    RefreshDerivedLocked();
                }
            }
            finally
            {
                gate.Release();
            }
        }
        catch (Exception ex)
        {
            Log($"清理晚到的连接失败：{row.Name}：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Verifies a ConnectFailed event that arrived while the row still displayed Connected/DisconnectFailed
    /// (for example the audio service's cascade restore failed after the system closed the session). If
    /// the audio layer has no open session, downgrades the row, republishes active volumes and lets
    /// auto-connect retry per eligibility (auto on, not held, not shutting down).
    /// </summary>
    private async Task VerifyFailedRestoreAsync(DeviceRowViewModel row, string? detail)
    {
        try
        {
            await Task.Yield();

            var id = row.Id;
            if (IsAudioOpened(id))
            {
                return;
            }

            var stillConnected = IsAudioConnected(id);
            await RunOnUiAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (!_byId.TryGetValue(id, out var current) || !ReferenceEquals(current, row))
                {
                    return;
                }

                if (row.Status == DeviceStatus.Unsupported)
                {
                    return;
                }

                if (row.Status != DeviceStatus.Connected && row.Status != DeviceStatus.DisconnectFailed)
                {
                    return;
                }

                if (stillConnected)
                {
                    // 连接对象还在但已不是 Opened：保持“断开失败”的不确定状态，不自动重开。
                    row.ApplyStatus(DeviceStatus.DisconnectFailed, detail);
                    PublishActiveVolumesLocked();
                    RefreshDerivedLocked();
                    Log($"联动恢复失败，连接对象仍在：{row.Name}");
                    return;
                }

                row.ApplyStatus(DeviceStatus.Disconnected, detail);
                PublishActiveVolumesLocked();
                RefreshDerivedLocked();
                Log($"联动恢复失败，已降级为未连接：{row.Name}");

                // Respects auto-off, holds, shutdown, enumeration and Unsupported. If a loop is still
                // registered in _loops the request is deferred to CleanupLoop.
                ScheduleUnexpectedReconnectLocked(row);
            });
        }
        catch (Exception ex)
        {
            Log($"核对失败的联动恢复时出错：{row.Name}：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the UI thread under <see cref="_sync"/> and waits for it.
    /// Only called from auto-loop/background continuations, never from a command already on the UI
    /// thread, so the WPF dispatcher can always drain the posted work. When the coordinator is already
    /// disposed (including a dispatcher that may be shutting down) the action runs inline so loops can
    /// still exit.
    /// </summary>
    private async Task RunOnUiAsync(Action action)
    {
        bool disposed;
        lock (_sync)
        {
            disposed = _disposed;
        }

        if (disposed)
        {
            lock (_sync)
            {
                action();
            }

            return;
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.Post(() =>
        {
            try
            {
                lock (_sync)
                {
                    action();
                }

                completion.TrySetResult(true);
            }
            catch (Exception ex)
            {
                Log($"UI 更新失败：{ex.GetType().Name}: {ex.Message}");
                completion.TrySetResult(false);
            }
        });

        await completion.Task;
    }

    // ---------------------------------------------------------------------
    // Shared helpers
    // ---------------------------------------------------------------------

    private async Task DisconnectRowCoreAsync(DeviceRowViewModel row, bool isShutdown)
    {
        var id = row.Id;
        var gate = GateFor(id);
        await gate.WaitAsync();

        try
        {
            bool rowConnected;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                if (!_byId.TryGetValue(id, out var current) || !ReferenceEquals(current, row))
                {
                    return;
                }

                if (row.Status == DeviceStatus.Unsupported)
                {
                    return;
                }

                rowConnected = row.IsConnected;
            }

            var shouldDisconnect = rowConnected || IsAudioOpened(id) || IsAudioConnected(id);
            var result = true;
            string? detail = null;
            if (shouldDisconnect)
            {
                try
                {
                    result = _audio.Disconnect(id, out var outDetail);
                    detail = outDetail;
                }
                catch (Exception ex)
                {
                    result = false;
                    detail = $"{ex.GetType().Name}: {ex.Message}";
                    Log($"断开 {row.Name} 失败：{detail}");
                }
            }

            lock (_sync)
            {
                if (_disposed)
                {
                    PublishActiveVolumesLocked();
                    return;
                }

                if (!_byId.TryGetValue(id, out var current) || !ReferenceEquals(current, row))
                {
                    PublishActiveVolumesLocked();
                    return;
                }

                if (row.Status == DeviceStatus.Unsupported)
                {
                    RefreshDerivedLocked();
                    return;
                }

                if (isShutdown)
                {
                    row.ApplyStatus(DeviceStatus.Disconnected);
                }
                else if (result)
                {
                    row.ApplyStatus(DeviceStatus.ManualDisconnected);
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(detail) && _lastFailures.TryGetValue(id, out var failure))
                    {
                        detail = failure.Detail;
                    }

                    row.ApplyStatus(DeviceStatus.DisconnectFailed, detail);
                }

                PublishActiveVolumesLocked();
                RefreshDerivedLocked();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private void PublishActiveVolumesLocked()
    {
        var active = new Dictionary<string, DeviceAudioTarget>(StringComparer.Ordinal);
        foreach (var row in _devices)
        {
            if (row.IsConnected)
            {
                active[row.Id] = new DeviceAudioTarget(row.VolumePercent / 100f, (float)row.GainDb);
            }
            else if (row.IsVolumeWarning)
            {
                // 断开后旧会话的警告不再适用；下次连接重新开始。
                row.SetVolumeWarning(false);
            }
        }

        if (ActiveSetsEqual(active, _publishedActive))
        {
            return;
        }

        try
        {
            _volume.SetActiveDevices(active);
            _publishedActive = active;
        }
        catch (Exception ex)
        {
            Log($"更新活动音量/增益集合失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void RefreshDerivedLocked()
    {
        var hasDevices = _devices.Count > 0;
        var connectedCount = 0;
        var canDisconnectAll = false;

        foreach (var row in _devices)
        {
            if (row.IsConnected)
            {
                connectedCount++;
            }

            if (row.IsConnected
                || row.Status == DeviceStatus.Connecting
                || row.Status == DeviceStatus.Reconnecting
                || (row.AutoConnect
                    && row.Status != DeviceStatus.ManualDisconnected
                    && row.Status != DeviceStatus.Unsupported))
            {
                canDisconnectAll = true;
            }
        }

        var summary = connectedCount > 0
            ? string.Format(CultureInfo.InvariantCulture, UiText.ConnectedSummaryFormat, connectedCount)
            : UiText.ConnectedSummaryNone;
        var tooltip = connectedCount > 0
            ? string.Format(CultureInfo.InvariantCulture, UiText.TrayTooltipConnectedFormat, connectedCount)
            : UiText.TrayTooltipIdle;

        SetProperty(ref _canDisconnectAll, canDisconnectAll, nameof(CanDisconnectAll));
        SetProperty(ref _connectedCount, connectedCount, nameof(ConnectedCount));
        SetProperty(ref _connectedSummary, summary, nameof(ConnectedSummary));
        SetProperty(ref _trayTooltip, tooltip, nameof(TrayTooltip));
        SetProperty(ref _hasDevices, hasDevices, nameof(HasDevices));
    }

    private void SetProperty<T>(ref T field, T value, string propertyName)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private static bool NeedsGateForDisconnect(DeviceRowViewModel row)
    {
        return row.IsConnected
            || row.Status == DeviceStatus.Connecting
            || row.Status == DeviceStatus.Reconnecting;
    }

    private static bool ActiveSetsEqual(Dictionary<string, DeviceAudioTarget> left, Dictionary<string, DeviceAudioTarget> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var pair in left)
        {
            if (!right.TryGetValue(pair.Key, out var value) || value != pair.Value)
            {
                return false;
            }
        }

        return true;
    }

    private SemaphoreSlim GateFor(string id)
    {
        lock (_sync)
        {
            if (!_gates.TryGetValue(id, out var gate))
            {
                gate = new SemaphoreSlim(1, 1);
                _gates.Add(id, gate);
            }

            return gate;
        }
    }

    private (bool Success, string? Detail) DisconnectAudioWithResult(string id)
    {
        try
        {
            var success = _audio.Disconnect(id, out var detail);
            return (success, detail);
        }
        catch (Exception ex)
        {
            var detail = $"{ex.GetType().Name}: {ex.Message}";
            Log($"断开 '{id}' 时出错：{detail}");
            return (false, detail);
        }
    }

    private void CallDisconnect(string id)
    {
        _ = DisconnectAudioWithResult(id);
    }

    private bool IsAudioOpened(string id)
    {
        try
        {
            return _audio.IsOpened(id);
        }
        catch (Exception ex)
        {
            Log($"查询已打开状态失败：'{id}'：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private bool IsAudioConnected(string id)
    {
        try
        {
            return _audio.IsConnected(id);
        }
        catch (Exception ex)
        {
            Log($"查询连接状态失败：'{id}'：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static async Task DelayQuietlyAsync(TimeSpan delay)
    {
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay);
        }
    }

    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return false;
        }

        if (delay <= TimeSpan.Zero)
        {
            await Task.Yield();
            return !ct.IsCancellationRequested;
        }

        try
        {
            await Task.Delay(delay, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static int ToPercent(float volume)
    {
        return Math.Clamp((int)Math.Round(volume * 100d, MidpointRounding.AwayFromZero), 0, 100);
    }

    private static TimeSpan NormalizeDelay(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var max = TimeSpan.FromMilliseconds(int.MaxValue);
        return delay > max ? max : delay;
    }

    private static TimeSpan[] NormalizeDelays(IReadOnlyList<TimeSpan>? delays)
    {
        if (delays is null || delays.Count == 0)
        {
            return Array.Empty<TimeSpan>();
        }

        var result = new TimeSpan[delays.Count];
        for (var i = 0; i < delays.Count; i++)
        {
            result[i] = NormalizeDelay(delays[i]);
        }

        return result;
    }

    private void SaveSettings()
    {
        try
        {
            _settings.Save();
        }
        catch (Exception ex)
        {
            Log($"保存设置失败：{ex.GetType().Name}: {ex.Message}");
        }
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
            // 日志尽力而为：记录器异常不能影响协调器。
        }
    }

    private enum AttemptOutcome
    {
        Retry,
        Stop,
    }

    private sealed class LoopState
    {
        public LoopState(CancellationTokenSource cts)
        {
            Cts = cts;
        }

        public CancellationTokenSource Cts { get; }

        public Task? Task { get; set; }
    }

    private sealed record FailureRecord(DeviceStatus Status, string? Detail);
}
