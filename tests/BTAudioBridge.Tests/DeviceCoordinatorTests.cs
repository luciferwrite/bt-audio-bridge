using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BTAudioBridge.Core.Devices;
using BTAudioBridge.Core.Models;
using BTAudioBridge.Tests.Fakes;
using static BTAudioBridge.Tests.TestWait;

namespace BTAudioBridge.Tests;

public static class DeviceCoordinatorTests
{
    private static readonly AutoConnectOptions FastOptions = CreateOptions();

    public static void Register(TestRunner t)
    {
        t.Add("coordinator.auto-connects-on-enumeration", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitForRowAsync(h.Coordinator, "redmi");
            var row = h.Coordinator.Devices.Single();
            await WaitUntilConnectedAsync(h.Coordinator, "redmi");
            Assert.True(row.AutoConnect);
            Assert.Equal(100, row.VolumePercent);
            Assert.Equal(DeviceStatus.Connected, row.Status);
            Assert.Equal(1, h.Audio.ConnectCalls);
            Assert.Equal(1, h.Coordinator.ConnectedCount);
            Assert.Equal("已连接 1 台", h.Coordinator.ConnectedSummary);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.auto-off-not-connected", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Settings.Current.SetAutoConnectEnabled("redmi", false);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitForRowAsync(h.Coordinator, "redmi");
            var row = h.Coordinator.Devices.Single();
            Assert.False(row.AutoConnect);
            await Task.Delay(100);
            Assert.Equal(0, h.Audio.ConnectCalls);
            Assert.Equal(DeviceStatus.Disconnected, row.Status);
            Assert.False(h.Coordinator.CanDisconnectAll);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.manual-disconnect-holds", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitUntilConnectedAsync(h.Coordinator, "redmi");
            var row = h.Coordinator.Devices.Single();

            await h.Coordinator.DisconnectAsync("redmi");
            Assert.Equal(DeviceStatus.ManualDisconnected, row.Status);
            Assert.False(row.IsConnected);
            Assert.False(h.Coordinator.CanDisconnectAll);
            var calls = h.Audio.ConnectCalls;
            await Task.Delay(120); // > LinkedRetryDelays[0] (20 ms): a broken hold would reconnect here
            Assert.Equal(calls, h.Audio.ConnectCalls);
            Assert.Equal(DeviceStatus.ManualDisconnected, row.Status);

            await h.Coordinator.ConnectAsync("redmi");
            Assert.Equal(DeviceStatus.Connected, row.Status);
            Assert.Equal(calls + 1, h.Audio.ConnectCalls);

            // Manual connect cleared the run-scoped hold, so auto-connect works again.
            h.Audio.SimulateUnexpectedClose("redmi");
            await WaitUntilAsync(
                () => row.Status == DeviceStatus.Connected && h.Audio.ConnectCalls == calls + 2,
                TimeSpan.FromSeconds(3),
                "auto reconnect after manual connect");

            // A failed disconnect keeps the row connected, shows the actionable detail and keeps the hold.
            h.Audio.SetDisconnectResult("redmi", succeed: false, failureDetail: "释放失败（连接可能仍在）");
            await h.Coordinator.DisconnectAsync("redmi");
            Assert.Equal(DeviceStatus.DisconnectFailed, row.Status);
            Assert.True(row.IsConnected);
            Assert.Equal("释放失败（连接可能仍在）", row.Detail);
            Assert.Equal("释放失败（连接可能仍在）", row.StatusText);
            Assert.True(h.Coordinator.CanDisconnectAll);
            var callsAfterReconnect = h.Audio.ConnectCalls;
            await Task.Delay(80);
            Assert.Equal(callsAfterReconnect, h.Audio.ConnectCalls);
            Assert.Equal(DeviceStatus.DisconnectFailed, row.Status);

            h.Audio.SetDisconnectResult("redmi", succeed: true);
            await h.Coordinator.DisconnectAsync("redmi");
            Assert.Equal(DeviceStatus.ManualDisconnected, row.Status);
            Assert.False(h.Coordinator.CanDisconnectAll);
            await Task.Delay(80);
            Assert.Equal(callsAfterReconnect, h.Audio.ConnectCalls);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.unexpected-drop-reconnects", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitUntilConnectedAsync(h.Coordinator, "redmi");
            await WaitForActiveAsync(h.Volume, "redmi");
            var row = h.Coordinator.Devices.Single();
            var callsBefore = h.Audio.ConnectCalls;

            h.Audio.SimulateUnexpectedClose("redmi");
            await WaitUntilAsync(
                () => h.Audio.ConnectCalls == callsBefore + 1 && row.Status == DeviceStatus.Connected,
                TimeSpan.FromSeconds(3),
                "auto reconnect after unexpected close");
            await WaitForActiveAsync(h.Volume, "redmi");
            Assert.Equal(callsBefore + 1, h.Audio.ConnectCalls);
            Assert.Equal(DeviceStatus.Connected, row.Status);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.all-disconnect-stops-waiting-device", async () =>
        {
            using var h = TestHarness.Create(CreateOptions(linkedRetryDelay: TimeSpan.FromMilliseconds(250)));
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Audio.SetConnectResult("redmi", opened: false, failureDetail: "设备未在超时时间内响应。");
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitForRowAsync(h.Coordinator, "redmi");
            var row = h.Coordinator.Devices.Single();
            await WaitUntilAsync(() => row.Status == DeviceStatus.Waiting, TimeSpan.FromSeconds(3), "waiting after failed auto attempt");
            var calls = h.Audio.ConnectCalls;
            Assert.True(calls >= 1, "auto connect was attempted");

            await h.Coordinator.DisconnectAllAsync();
            Assert.Equal(DeviceStatus.ManualDisconnected, row.Status);
            Assert.False(h.Coordinator.CanDisconnectAll);
            await Task.Delay(350); // > retry delay (250 ms): the cancelled loop must not fire again
            Assert.Equal(calls, h.Audio.ConnectCalls);
            Assert.Equal(DeviceStatus.ManualDisconnected, row.Status);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.disconnect-all-during-inflight-auto-connect", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Audio.SetConnectResult("redmi", opened: true, block: true);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitForRowAsync(h.Coordinator, "redmi");
            var row = h.Coordinator.Devices.Single();
            await WaitUntilAsync(
                () => row.Status == DeviceStatus.Connecting && h.Audio.ConnectCalls == 1,
                TimeSpan.FromSeconds(3),
                "auto connect blocked in flight");

            var disconnectAll = h.Coordinator.DisconnectAllAsync();
            h.Audio.ReleaseConnect("redmi");
            await disconnectAll;
            await WaitUntilAsync(
                () => row.Status == DeviceStatus.ManualDisconnected,
                TimeSpan.FromSeconds(3),
                "manual disconnect wins over in-flight auto connect");

            Assert.True(h.Audio.DisconnectCalls >= 1, "fake received a disconnect after release");
            Assert.Equal(1, h.Audio.ConnectCalls);
            Assert.False(h.Coordinator.CanDisconnectAll);
            await Task.Delay(120);
            Assert.Equal(1, h.Audio.ConnectCalls);
            Assert.Equal(DeviceStatus.ManualDisconnected, row.Status);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.refresh-preserves-manual-hold", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitUntilConnectedAsync(h.Coordinator, "redmi");
            var row = h.Coordinator.Devices.Single();
            h.Coordinator.SetVolume("redmi", 40);
            await h.Coordinator.DisconnectAsync("redmi");
            Assert.Equal(DeviceStatus.ManualDisconnected, row.Status);
            var calls = h.Audio.ConnectCalls;

            // Device temporarily disappears and comes back: the run-scoped hold must survive.
            h.Audio.RemoveDevice("redmi");
            await WaitUntilAsync(() => h.Coordinator.Devices.Count == 0, TimeSpan.FromSeconds(3), "row removed after DeviceLost");
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            await WaitForRowAsync(h.Coordinator, "redmi");
            var restored = h.Coordinator.Devices.Single();
            Assert.Equal(DeviceStatus.ManualDisconnected, restored.Status);
            Assert.True(restored.AutoConnect);
            Assert.Equal(40, restored.VolumePercent);
            Assert.True(h.Settings.Current.IsAutoConnectEnabled("redmi"));
            Assert.Near(0.4f, h.Settings.Current.GetVolume("redmi"), 0.001f);
            await Task.Delay(120);
            Assert.Equal(calls, h.Audio.ConnectCalls);
            Assert.Equal(DeviceStatus.ManualDisconnected, restored.Status);
            Assert.False(h.Coordinator.CanDisconnectAll);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.volume-and-warning", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitUntilConnectedAsync(h.Coordinator, "redmi");
            await WaitForActiveAsync(h.Volume, "redmi");
            var row = h.Coordinator.Devices.Single();
            Assert.Near(1.0f, h.Volume.Active["redmi"], 0.001f);

            var activeCallsBefore = h.Volume.SetActiveDevicesCalls;
            h.Coordinator.SetVolume("redmi", 30);
            Assert.Near(0.3f, h.Settings.Current.GetVolume("redmi"), 0.001f);
            Assert.Equal(30, row.VolumePercent);
            Assert.Near(0.3f, h.Volume.Desired["redmi"], 0.001f);
            Assert.Near(0.3f, h.Volume.Active["redmi"], 0.001f);
            Assert.Equal(activeCallsBefore, h.Volume.SetActiveDevicesCalls); // volume change only uses SetDesiredVolume
            Assert.True(h.Settings.SaveCount >= 1, "settings saved on volume change");

            h.Volume.RaiseWarning("redmi");
            await WaitUntilAsync(() => row.IsVolumeWarning, TimeSpan.FromSeconds(2), "warning flag set");
            h.Volume.RaiseUnmapped("redmi");
            await Task.Delay(40);
            Assert.True(row.IsVolumeWarning, "Unmapped does not clear or set the warning flag");
            h.Volume.RaiseMapped("redmi", 0.3f);
            await WaitUntilAsync(() => !row.IsVolumeWarning, TimeSpan.FromSeconds(2), "Mapped clears the warning flag");

            // Volume can be preset while disconnected and applies when the device connects again.
            await h.Coordinator.DisconnectAsync("redmi");
            Assert.False(h.Volume.Active.ContainsKey("redmi"));
            h.Coordinator.SetVolume("redmi", 45);
            Assert.Near(0.45f, h.Settings.Current.GetVolume("redmi"), 0.001f);
            Assert.Equal(45, row.VolumePercent);
            Assert.False(h.Volume.Active.ContainsKey("redmi"));
            await h.Coordinator.ConnectAsync("redmi");
            Assert.Equal(DeviceStatus.Connected, row.Status);
            await WaitForActiveAsync(h.Volume, "redmi");
            Assert.Near(0.45f, h.Volume.Active["redmi"], 0.001f);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.reconnect-action", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitUntilConnectedAsync(h.Coordinator, "redmi");
            await WaitForActiveAsync(h.Volume, "redmi");
            var row = h.Coordinator.Devices.Single();
            h.Coordinator.SetVolume("redmi", 40);
            var connects = h.Audio.ConnectCalls;
            var disconnects = h.Audio.DisconnectCalls;

            await h.Coordinator.ReconnectAsync("redmi");
            Assert.Equal(DeviceStatus.Connected, row.Status);
            Assert.Equal(connects + 1, h.Audio.ConnectCalls);
            Assert.Equal(disconnects + 1, h.Audio.DisconnectCalls);
            Assert.True(row.AutoConnect);
            Assert.Equal(40, row.VolumePercent);
            Assert.True(h.Settings.Current.IsAutoConnectEnabled("redmi"));
            Assert.Near(0.4f, h.Settings.Current.GetVolume("redmi"), 0.001f);
            await WaitForActiveAsync(h.Volume, "redmi");
            Assert.Near(0.4f, h.Volume.Active["redmi"], 0.001f);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.auto-toggle", async () =>
        {
            using var h = TestHarness.Create(CreateOptions(linkedRetryDelay: TimeSpan.FromMilliseconds(250)));
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Audio.SetConnectResult("redmi", opened: false, failureDetail: "连接超时");
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitForRowAsync(h.Coordinator, "redmi");
            var row = h.Coordinator.Devices.Single();
            await WaitUntilAsync(() => row.Status == DeviceStatus.Waiting, TimeSpan.FromSeconds(3), "waiting after failed auto attempt");
            var calls = h.Audio.ConnectCalls;

            // Turning auto off cancels the waiting loop and leaves the device disconnected.
            h.Coordinator.SetAutoConnect("redmi", false);
            Assert.False(row.AutoConnect);
            Assert.Equal(DeviceStatus.Disconnected, row.Status);
            Assert.False(h.Settings.Current.IsAutoConnectEnabled("redmi"));
            await Task.Delay(350); // > retry delay (250 ms)
            Assert.Equal(calls, h.Audio.ConnectCalls);
            Assert.Equal(DeviceStatus.Disconnected, row.Status);

            // Turning auto on again restarts auto-connect immediately.
            h.Audio.SetConnectResult("redmi", opened: true);
            h.Coordinator.SetAutoConnect("redmi", true);
            Assert.True(row.AutoConnect);
            Assert.True(h.Settings.Current.IsAutoConnectEnabled("redmi"));
            await WaitUntilAsync(() => row.Status == DeviceStatus.Connected, TimeSpan.FromSeconds(3), "auto restarts after toggling on");
            Assert.Equal(calls + 1, h.Audio.ConnectCalls);

            // Toggling auto off then on clears a run-scoped manual hold and reconnects.
            await h.Coordinator.DisconnectAsync("redmi");
            Assert.Equal(DeviceStatus.ManualDisconnected, row.Status);
            h.Coordinator.SetAutoConnect("redmi", false);
            Assert.Equal(DeviceStatus.Disconnected, row.Status);
            h.Coordinator.SetAutoConnect("redmi", true);
            await WaitUntilAsync(() => row.Status == DeviceStatus.Connected, TimeSpan.FromSeconds(3), "hold cleared by auto on");
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.can-disconnect-all-rules", async () =>
        {
            using var h = TestHarness.Create(CreateOptions(linkedRetryDelay: TimeSpan.FromMilliseconds(250)));
            Assert.False(h.Coordinator.CanDisconnectAll, "empty list");

            h.Audio.AddDevice("a", "Device A", BluetoothLinkState.Linked);
            h.Audio.SetConnectResult("a", opened: false, failureDetail: "连接超时");
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitForRowAsync(h.Coordinator, "a");
            var rowA = h.Coordinator.Devices.Single();
            await WaitUntilAsync(() => rowA.Status == DeviceStatus.Waiting, TimeSpan.FromSeconds(3), "waiting with auto on");
            Assert.True(h.Coordinator.CanDisconnectAll, "auto on and waiting");

            await h.Coordinator.DisconnectAllAsync();
            Assert.Equal(DeviceStatus.ManualDisconnected, rowA.Status);
            Assert.False(h.Coordinator.CanDisconnectAll, "all disconnected");

            h.Coordinator.SetAutoConnect("a", false);
            Assert.Equal(DeviceStatus.Disconnected, rowA.Status);
            Assert.False(h.Coordinator.CanDisconnectAll, "auto off and not connected");

            // A manual connect in flight counts even with auto off.
            h.Audio.SetConnectResult("a", opened: true, block: true);
            var connectTask = h.Coordinator.ConnectAsync("a");
            await WaitUntilAsync(() => rowA.Status == DeviceStatus.Connecting, TimeSpan.FromSeconds(3), "manual connect in flight");
            Assert.True(h.Coordinator.CanDisconnectAll, "connecting even with auto off");
            h.Audio.ReleaseConnect("a");
            await connectTask;
            Assert.Equal(DeviceStatus.Connected, rowA.Status);
            Assert.True(h.Coordinator.CanDisconnectAll, "connected with auto off");
            await h.Coordinator.DisconnectAsync("a");
            Assert.Equal(DeviceStatus.ManualDisconnected, rowA.Status);
            Assert.False(h.Coordinator.CanDisconnectAll, "auto off and manually disconnected");

            // An auto-on Unsupported device alone must not enable the button.
            h.Audio.SetConnectResult("b", opened: false, unsupported: true);
            h.Audio.AddDevice("b", "Device B", BluetoothLinkState.Linked);
            await WaitForRowAsync(h.Coordinator, "b");
            var rowB = h.Coordinator.Devices.Single(r => r.Id == "b");
            await WaitUntilAsync(() => rowB.Status == DeviceStatus.Unsupported, TimeSpan.FromSeconds(3), "unsupported device");
            Assert.False(h.Coordinator.CanDisconnectAll, "only auto-on Unsupported device");
            var calls = h.Audio.ConnectCalls;
            await Task.Delay(120);
            Assert.Equal(calls, h.Audio.ConnectCalls); // Unsupported is not auto-retried
            Assert.Equal(DeviceStatus.Unsupported, rowB.Status);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.enumeration-not-complete-no-connect", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            await WaitForRowAsync(h.Coordinator, "redmi");
            var row = h.Coordinator.Devices.Single();
            await Task.Delay(120);
            Assert.Equal(0, h.Audio.ConnectCalls);
            Assert.Equal(DeviceStatus.Disconnected, row.Status);
            Assert.True(row.AutoConnect);
            Assert.True(h.Coordinator.CanDisconnectAll, "auto on and not connected before enumeration completes");
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.derived-summary", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            Assert.Equal("未连接", h.Coordinator.ConnectedSummary);
            Assert.Equal("蓝牙声桥 · 后台运行中", h.Coordinator.TrayTooltip);
            Assert.False(h.Coordinator.HasDevices);
            Assert.Equal(0, h.Coordinator.ConnectedCount);
            Assert.False(h.Coordinator.CanDisconnectAll);

            var notifications = new ConcurrentQueue<string?>();
            h.Coordinator.PropertyChanged += (_, e) => notifications.Enqueue(e.PropertyName);

            // Keep the device unconnected first so the "device known but not connected" summary is deterministic.
            h.Settings.Current.SetAutoConnectEnabled("redmi", false);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitForRowAsync(h.Coordinator, "redmi");
            await WaitUntilAsync(
                () => h.Coordinator.HasDevices && notifications.Contains(nameof(DeviceCoordinator.HasDevices)),
                TimeSpan.FromSeconds(3),
                "HasDevices notification");
            Assert.True(h.Coordinator.HasDevices);
            Assert.Equal("未连接", h.Coordinator.ConnectedSummary);
            Assert.Equal("蓝牙声桥 · 后台运行中", h.Coordinator.TrayTooltip);
            Assert.Equal(0, h.Coordinator.ConnectedCount);
            Assert.False(h.Coordinator.CanDisconnectAll);

            h.Coordinator.SetAutoConnect("redmi", true);
            await WaitUntilConnectedAsync(h.Coordinator, "redmi");
            await WaitUntilAsync(
                () => h.Coordinator.ConnectedCount == 1
                    && h.Coordinator.ConnectedSummary == "已连接 1 台"
                    && h.Coordinator.TrayTooltip == "蓝牙声桥 · 已连接 1 台"
                    && notifications.Contains(nameof(DeviceCoordinator.ConnectedCount))
                    && notifications.Contains(nameof(DeviceCoordinator.ConnectedSummary))
                    && notifications.Contains(nameof(DeviceCoordinator.TrayTooltip))
                    && notifications.Contains(nameof(DeviceCoordinator.CanDisconnectAll)),
                TimeSpan.FromSeconds(3),
                "derived summary after connection");
            Assert.True(h.Coordinator.HasDevices);
            Assert.True(h.Coordinator.CanDisconnectAll);
            Assert.Equal("已连接 1 台", h.Coordinator.ConnectedSummary);
            Assert.Equal("蓝牙声桥 · 已连接 1 台", h.Coordinator.TrayTooltip);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.manual-hold-is-run-scoped", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitUntilConnectedAsync(h.Coordinator, "redmi");
            await h.Coordinator.DisconnectAsync("redmi");
            var row = h.Coordinator.Devices.Single();
            Assert.Equal(DeviceStatus.ManualDisconnected, row.Status);
            var calls = h.Audio.ConnectCalls;
            await Task.Delay(100);
            Assert.Equal(calls, h.Audio.ConnectCalls);
            // Manual disconnect must not be persisted: auto stays enabled and no disabled id is written.
            Assert.True(h.Settings.Current.IsAutoConnectEnabled("redmi"));
            Assert.Equal(0, h.Settings.Current.AutoConnectDisabledIds.Count);

            await h.Coordinator.ShutdownAsync();
            h.Coordinator.Dispose();

            // A fresh coordinator over the same services/settings simulates an application restart.
            using var restarted = h.Restart(FastOptions);
            restarted.Coordinator.Start();
            await WaitUntilConnectedAsync(restarted.Coordinator, "redmi", TimeSpan.FromSeconds(3));
            Assert.Equal(calls + 1, restarted.Audio.ConnectCalls);
            Assert.True(restarted.Settings.Current.IsAutoConnectEnabled("redmi"));
            Assert.True(restarted.Coordinator.Devices.Single().AutoConnect);
            await restarted.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.two-devices-independent", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.AddDevice("a", "Device A", BluetoothLinkState.Linked);
            h.Audio.AddDevice("b", "Device B", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitForRowAsync(h.Coordinator, "a");
            await WaitForRowAsync(h.Coordinator, "b");
            var rowA = h.Coordinator.Devices.Single(r => r.Id == "a");
            var rowB = h.Coordinator.Devices.Single(r => r.Id == "b");
            await WaitUntilAsync(
                () => rowA.Status == DeviceStatus.Connected && rowB.Status == DeviceStatus.Connected,
                TimeSpan.FromSeconds(3),
                "both devices connected");
            await WaitForActiveAsync(h.Volume, "a", "b");
            Assert.Equal(2, h.Audio.ConnectCalls);

            h.Coordinator.SetVolume("a", 20);
            h.Coordinator.SetVolume("b", 70);
            Assert.Near(0.2f, h.Volume.Desired["a"], 0.001f);
            Assert.Near(0.7f, h.Volume.Desired["b"], 0.001f);
            Assert.Near(0.2f, h.Volume.Active["a"], 0.001f);
            Assert.Near(0.7f, h.Volume.Active["b"], 0.001f);
            Assert.Equal(2, h.Volume.Active.Count);

            await h.Coordinator.DisconnectAsync("a");
            Assert.Equal(DeviceStatus.ManualDisconnected, rowA.Status);
            Assert.Equal(DeviceStatus.Connected, rowB.Status);
            Assert.False(h.Volume.Active.ContainsKey("a"));
            Assert.True(h.Volume.Active.ContainsKey("b"));
            Assert.Near(0.7f, h.Volume.Active["b"], 0.001f);

            h.Coordinator.SetVolume("b", 50);
            Assert.Near(0.5f, h.Volume.Desired["b"], 0.001f);
            Assert.Near(0.5f, h.Volume.Active["b"], 0.001f);
            Assert.Equal(DeviceStatus.Connected, rowB.Status);
            Assert.Equal(DeviceStatus.ManualDisconnected, rowA.Status);

            var calls = h.Audio.ConnectCalls;
            await Task.Delay(120);
            Assert.Equal(calls, h.Audio.ConnectCalls);
            Assert.Equal(DeviceStatus.ManualDisconnected, rowA.Status);
            await h.Coordinator.ShutdownAsync();
        });
    }

    private static AutoConnectOptions CreateOptions(
        TimeSpan? linkedRetryDelay = null,
        TimeSpan? unexpectedDisconnectDelay = null)
    {
        var retry = linkedRetryDelay ?? TimeSpan.FromMilliseconds(20);
        return new AutoConnectOptions
        {
            LinkedRetryDelays = new[] { retry, retry },
            WakeRetryDelays = new[] { TimeSpan.FromMilliseconds(10) },
            MaxWakeAttempts = 3,
            NotLinkedPollInterval = TimeSpan.FromMilliseconds(10),
            NotLinkedWakeInterval = TimeSpan.FromMilliseconds(50),
            UnexpectedDisconnectDelay = unexpectedDisconnectDelay ?? TimeSpan.FromMilliseconds(20),
            OpenedConfirmDelay = TimeSpan.FromMilliseconds(5),
        };
    }

    private static async Task WaitForRowAsync(DeviceCoordinator coordinator, string id)
    {
        await WaitUntilAsync(
            () => coordinator.Devices.Any(row => row.Id == id),
            TimeSpan.FromSeconds(3),
            $"row for device '{id}'");
    }

    private static async Task WaitUntilConnectedAsync(DeviceCoordinator coordinator, string id, TimeSpan? timeout = null)
    {
        await WaitUntilAsync(
            () => coordinator.Devices.Any(row => row.Id == id && row.Status == DeviceStatus.Connected),
            timeout ?? TimeSpan.FromSeconds(3),
            $"device '{id}' connected");
    }

    private static async Task WaitForActiveAsync(FakeDeviceVolumeService volume, params string[] ids)
    {
        await WaitUntilAsync(
            () =>
            {
                var active = volume.Active;
                return ids.All(active.ContainsKey);
            },
            TimeSpan.FromSeconds(3),
            $"volume active set [{string.Join(", ", ids)}]");
    }

    /// <summary>Wires the fakes, an <see cref="InlineDispatcher"/> and a coordinator; can restart over the same services.</summary>
    private sealed class TestHarness : IDisposable
    {
        private TestHarness(
            AutoConnectOptions options,
            FakeAudioSinkService? audio = null,
            FakeDeviceVolumeService? volume = null,
            FakeSettingsStore? settings = null)
        {
            Audio = audio ?? new FakeAudioSinkService();
            Volume = volume ?? new FakeDeviceVolumeService();
            Settings = settings ?? new FakeSettingsStore();
            Dispatcher = new InlineDispatcher();
            Coordinator = new DeviceCoordinator(Audio, Volume, Settings, Dispatcher, options, Log);
        }

        public FakeAudioSinkService Audio { get; }

        public FakeDeviceVolumeService Volume { get; }

        public FakeSettingsStore Settings { get; }

        public InlineDispatcher Dispatcher { get; }

        public DeviceCoordinator Coordinator { get; }

        public List<string> Logs { get; } = new();

        public static TestHarness Create(AutoConnectOptions options) => new(options);

        /// <summary>Creates a second coordinator over the same fake services and settings.</summary>
        public TestHarness Restart(AutoConnectOptions options) => new(options, Audio, Volume, Settings);

        public void Dispose()
        {
            Coordinator.Dispose();
        }

        private void Log(string message)
        {
            lock (Logs)
            {
                Logs.Add(message);
            }
        }
    }
}
