using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTAudioBridge.Core.Audio;
using BTAudioBridge.Core.Devices;
using BTAudioBridge.Core.Models;
using BTAudioBridge.Core.Settings;
using BTAudioBridge.Core.Text;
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
            Assert.Equal("音量/增益暂未生效，正在重试", UiText.VolumeWarning);
            Assert.True(
                h.LogsSnapshot.Any(message => message.Contains(UiText.VolumeWarning, StringComparison.Ordinal)),
                "warning log uses the generic UiText warning text");
            h.Volume.RaiseUnmapped("redmi");
            await Task.Delay(40);
            Assert.True(row.IsVolumeWarning, "Unmapped does not clear or set the warning flag");

            // The mapped-apply-failure warning arrives through the same Warning state and keeps the same
            // generic row warning; only a later Mapped clears it.
            h.Volume.RaiseWarning("redmi", "loopback session mapped but volume/gain apply failed; retrying");
            await WaitUntilAsync(
                () => h.LogsSnapshot.Any(message => message.Contains(
                    "loopback session mapped but volume/gain apply failed",
                    StringComparison.Ordinal)),
                TimeSpan.FromSeconds(2),
                "apply-failure warning logged");
            Assert.True(row.IsVolumeWarning, "apply-failure warning keeps the row warning set");

            h.Volume.RaiseMapped("redmi", 0.3f, 8.5f);
            await WaitUntilAsync(() => !row.IsVolumeWarning, TimeSpan.FromSeconds(2), "Mapped clears the warning flag");
            await WaitUntilAsync(
                () => h.LogsSnapshot.Any(message => message.Contains("音量/增益已映射", StringComparison.Ordinal)
                    && message.Contains("8.5 dB", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(2),
                "Mapped log includes the read-back gain");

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

        t.Add("coordinator.gain-set-normalizes-updates-row-and-active", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitUntilConnectedAsync(h.Coordinator, "redmi");
            await WaitForActiveAsync(h.Volume, "redmi");
            var row = h.Coordinator.Devices.Single();
            Assert.Equal(0d, row.GainDb);
            Assert.Near(0f, h.Volume.ActiveGains["redmi"], 0.01f);

            var activeCallsBefore = h.Volume.SetActiveDevicesCalls;
            var savesBefore = h.Settings.SaveCount;

            h.Coordinator.SetGain("redmi", 8.3d);
            Assert.Equal(8.5d, row.GainDb);
            Assert.Equal(8.5d, h.Settings.Current.GetGain("redmi"));
            Assert.Equal(8.5d, h.Settings.Current.Gains["redmi"]);
            Assert.Near(8.5f, h.Volume.DesiredGains["redmi"], 0.01f);
            Assert.Near(8.5f, h.Volume.ActiveGains["redmi"], 0.01f);
            Assert.Near(1.0f, h.Volume.Active["redmi"], 0.001f); // gain change keeps the loopback volume
            Assert.Equal(1, h.Volume.SetDesiredGainCalls);
            Assert.Equal(activeCallsBefore, h.Volume.SetActiveDevicesCalls); // gain change only uses SetDesiredGain
            Assert.Equal(savesBefore + 1, h.Settings.SaveCount); // settings saved on gain change
            Assert.True(
                h.LogsSnapshot.Any(message => message.Contains("设置增益", StringComparison.Ordinal)
                    && message.Contains("8.5", StringComparison.Ordinal)),
                "gain change logged");

            // Invalid, out-of-range and off-step input is normalized before it reaches settings/row/service.
            var cases = new (double Input, double Expected)[]
            {
                (24.7d, 24d),
                (-1d, 0d),
                (double.NaN, 0d),
                (double.PositiveInfinity, 0d),
                (7.3d, 7.5d),
                (0.25d, 0.5d),
                (12d, 12d),
            };
            foreach (var c in cases)
            {
                h.Coordinator.SetGain("redmi", c.Input);
                Assert.Equal(c.Expected, row.GainDb, $"row gain for input {c.Input}");
                Assert.Equal(c.Expected, h.Settings.Current.GetGain("redmi"), $"stored gain for input {c.Input}");
                Assert.Near((float)c.Expected, h.Volume.ActiveGains["redmi"], 0.01f, $"active gain for input {c.Input}");
                Assert.Near((float)c.Expected, h.Volume.DesiredGains["redmi"], 0.01f, $"desired gain for input {c.Input}");
                Assert.Near(1.0f, h.Volume.Active["redmi"], 0.001f);
            }

            // Unknown devices are ignored: no setting, no save, no service call.
            var savesBeforeUnknown = h.Settings.SaveCount;
            var desiredCallsBeforeUnknown = h.Volume.SetDesiredGainCalls;
            h.Coordinator.SetGain("unknown", 8.5d);
            Assert.Equal(savesBeforeUnknown, h.Settings.SaveCount);
            Assert.Equal(desiredCallsBeforeUnknown, h.Volume.SetDesiredGainCalls);
            Assert.False(h.Settings.Current.Gains.ContainsKey("unknown"));
            Assert.True(h.LogsSnapshot.Any(message => message.Contains("设置增益：未知设备", StringComparison.Ordinal)));
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.gain-disconnected-preset-applies-on-reconnect", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitUntilConnectedAsync(h.Coordinator, "redmi");
            await WaitForActiveAsync(h.Volume, "redmi");
            var row = h.Coordinator.Devices.Single();
            h.Coordinator.SetGain("redmi", 8.5d);

            await h.Coordinator.DisconnectAsync("redmi");
            Assert.False(h.Volume.Active.ContainsKey("redmi"));
            Assert.False(h.Volume.ActiveGains.ContainsKey("redmi"));
            var desiredCallsBefore = h.Volume.SetDesiredGainCalls;
            var activeCallsBefore = h.Volume.SetActiveDevicesCalls;
            var savesBefore = h.Settings.SaveCount;

            // Editing the gain while disconnected only stores it and updates the row; the device must not
            // become active or be pushed to the service.
            h.Coordinator.SetGain("redmi", 12d);
            Assert.Equal(12d, row.GainDb);
            Assert.Equal(12d, h.Settings.Current.GetGain("redmi"));
            Assert.Equal(savesBefore + 1, h.Settings.SaveCount);
            Assert.Equal(desiredCallsBefore, h.Volume.SetDesiredGainCalls);
            Assert.Equal(activeCallsBefore, h.Volume.SetActiveDevicesCalls);
            Assert.False(h.Volume.Active.ContainsKey("redmi"));
            Assert.False(h.Volume.ActiveGains.ContainsKey("redmi"));

            // Reconnecting publishes the saved gain with the row's volume.
            await h.Coordinator.ConnectAsync("redmi");
            Assert.Equal(DeviceStatus.Connected, row.Status);
            await WaitForActiveAsync(h.Volume, "redmi");
            Assert.Near(12f, h.Volume.ActiveGains["redmi"], 0.01f);
            Assert.Near(1.0f, h.Volume.Active["redmi"], 0.001f);
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.gain-two-devices-independent-and-reconnect", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.AddDevice("a", "Device A", BluetoothLinkState.Linked);
            h.Audio.AddDevice("b", "Device B", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitUntilAsync(
                () => h.Coordinator.Devices.Count == 2
                    && h.Coordinator.Devices.All(r => r.Status == DeviceStatus.Connected),
                TimeSpan.FromSeconds(3),
                "both devices connected");
            await WaitForActiveAsync(h.Volume, "a", "b");
            var rowA = h.Coordinator.Devices.Single(r => r.Id == "a");
            var rowB = h.Coordinator.Devices.Single(r => r.Id == "b");

            h.Coordinator.SetGain("a", 8.5d);
            h.Coordinator.SetGain("b", 12d);
            Assert.Near(8.5f, h.Volume.ActiveGains["a"], 0.01f);
            Assert.Near(12f, h.Volume.ActiveGains["b"], 0.01f);
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);

            // Changing one device's gain must not touch the other device.
            h.Coordinator.SetGain("a", 20.2d); // normalized to 20.0
            Assert.Equal(20d, rowA.GainDb);
            Assert.Equal(12d, rowB.GainDb);
            Assert.Near(20f, h.Volume.ActiveGains["a"], 0.01f);
            Assert.Near(12f, h.Volume.ActiveGains["b"], 0.01f);

            // Disconnecting A removes only A from the active targets; B keeps its gain, A's preset is kept.
            await h.Coordinator.DisconnectAsync("a");
            Assert.False(h.Volume.Active.ContainsKey("a"));
            Assert.False(h.Volume.ActiveGains.ContainsKey("a"));
            Assert.Near(12f, h.Volume.ActiveGains["b"], 0.01f);
            Assert.Equal(20d, h.Settings.Current.GetGain("a"));
            Assert.Equal(12d, h.Settings.Current.GetGain("b"));
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);

            // Reconnecting A applies its saved gain again and leaves B untouched.
            await h.Coordinator.ConnectAsync("a");
            await WaitForActiveAsync(h.Volume, "a", "b");
            Assert.Near(20f, h.Volume.ActiveGains["a"], 0.01f);
            Assert.Near(12f, h.Volume.ActiveGains["b"], 0.01f);
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);

            // A full reconnect (↻) of B re-applies its saved gain as well.
            await h.Coordinator.ReconnectAsync("b");
            await WaitForActiveAsync(h.Volume, "a", "b");
            Assert.Near(12f, h.Volume.ActiveGains["b"], 0.01f);
            Assert.Near(20f, h.Volume.ActiveGains["a"], 0.01f);
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);

            await h.Coordinator.ShutdownAsync();
            Assert.Equal(0, h.Volume.Active.Count);
            Assert.Equal(0, h.Volume.ActiveGains.Count);
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);
        });

        t.Add("coordinator.gain-loaded-from-settings-at-startup", async () =>
        {
            // Old settings (no gains entry): the row defaults to 0 dB and the active target carries 0 dB.
            using (var h = TestHarness.Create(FastOptions))
            {
                Assert.Equal(0, h.Settings.Current.Gains.Count);
                h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
                h.Coordinator.Start();
                h.Audio.CompleteEnumeration();
                await WaitUntilConnectedAsync(h.Coordinator, "redmi");
                await WaitForActiveAsync(h.Volume, "redmi");
                Assert.Equal(0d, h.Coordinator.Devices.Single().GainDb);
                Assert.Near(0f, h.Volume.ActiveGains["redmi"], 0.01f);
                AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);
                await h.Coordinator.ShutdownAsync();
            }

            // New settings with a saved gain: the row shows it and the active target carries it on connect.
            using (var h = TestHarness.Create(FastOptions))
            {
                h.Settings.Current.SetGain("redmi", 12.5d);
                h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
                h.Coordinator.Start();
                h.Audio.CompleteEnumeration();
                await WaitUntilConnectedAsync(h.Coordinator, "redmi");
                await WaitForActiveAsync(h.Volume, "redmi");
                var row = h.Coordinator.Devices.Single();
                Assert.Equal(12.5d, row.GainDb);
                Assert.Near(12.5f, h.Volume.ActiveGains["redmi"], 0.01f);
                Assert.Near(1.0f, h.Volume.Active["redmi"], 0.001f);
                AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);
                await h.Coordinator.ShutdownAsync();
            }
        });

        t.Add("coordinator.gain-persisted-json-and-restart", async () =>
        {
            using var dir = new TestTempDir();
            var settingsPath = Path.Combine(dir.Path, JsonSettingsStore.FileName);

            // Legacy settings.json without a gains field must load; the row starts at 0 dB.
            File.WriteAllText(
                settingsPath,
                "{\"schemaVersion\":1,\"startWithWindows\":true,\"autoConnectDisabledIds\":[],\"volumes\":{\"redmi\":0.4}}");
            var logs = new ConcurrentQueue<string>();
            var store = new JsonSettingsStore(dir.Path);
            var audio = new FakeAudioSinkService();
            audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            var volume = new FakeDeviceVolumeService();
            using (var coordinator = new DeviceCoordinator(
                audio, volume, store, new InlineDispatcher(), FastOptions, logs.Enqueue))
            {
                coordinator.Start();
                audio.CompleteEnumeration();
                await WaitUntilConnectedAsync(coordinator, "redmi");
                await WaitForActiveAsync(volume, "redmi");
                var row = coordinator.Devices.Single();
                Assert.Equal(0d, row.GainDb);
                Assert.Equal(40, row.VolumePercent);
                Assert.Near(0f, volume.ActiveGains["redmi"], 0.01f);

                coordinator.SetGain("redmi", 8.3d);
                Assert.Equal(8.5d, row.GainDb);
                Assert.Near(8.5f, volume.ActiveGains["redmi"], 0.01f);
                Assert.Near(0.4f, volume.Active["redmi"], 0.001f);
                AssertActiveTargetsMatchConnectedRows(coordinator, volume);
                await coordinator.ShutdownAsync();
            }

            var json = File.ReadAllText(settingsPath);
            Assert.Contains("\"gains\"", json);
            Assert.Contains("\"redmi\": 8.5", json);
            Assert.Contains("\"schemaVersion\": 1", json);
            var reloaded = new JsonSettingsStore(dir.Path);
            Assert.Equal(8.5d, reloaded.Current.GetGain("redmi"));
            Assert.Equal(1, reloaded.Current.SchemaVersion);

            // A restarted coordinator (fresh services, reloaded settings) shows and applies the saved gain.
            var restartedAudio = new FakeAudioSinkService();
            restartedAudio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            var restartedVolume = new FakeDeviceVolumeService();
            using (var restarted = new DeviceCoordinator(
                restartedAudio, restartedVolume, reloaded, new InlineDispatcher(), FastOptions, logs.Enqueue))
            {
                restarted.Start();
                restartedAudio.CompleteEnumeration();
                await WaitUntilConnectedAsync(restarted, "redmi");
                await WaitForActiveAsync(restartedVolume, "redmi");
                Assert.Equal(8.5d, restarted.Devices.Single().GainDb);
                Assert.Near(8.5f, restartedVolume.ActiveGains["redmi"], 0.01f);
                Assert.Near(0.4f, restartedVolume.Active["redmi"], 0.001f);
                AssertActiveTargetsMatchConnectedRows(restarted, restartedVolume);
                await restarted.ShutdownAsync();
            }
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

        t.Add("coordinator.deferred-dispatcher-disconnect-all-inflight-opened", async () =>
        {
            // Real events arrive on background threads and are posted to the UI thread. The deferred
            // dispatcher keeps the late Opened event queued while DisconnectAllAsync sets the hold, then
            // drains the queue in controlled order.
            var ui = new DeferredDispatcher();
            using var h = TestHarness.Create(FastOptions, ui);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Audio.SetConnectResult("redmi", opened: true, block: true);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();

            await PumpUntilAsync(ui, () => h.Coordinator.Devices.Count == 1, label: "device row created");
            var row = h.Coordinator.Devices.Single();
            await PumpUntilAsync(
                ui,
                () => row.Status == DeviceStatus.Connecting && h.Audio.ConnectCalls == 1,
                label: "auto connect blocked in flight");

            var disconnectAll = h.Coordinator.DisconnectAllAsync();
            h.Audio.ReleaseConnect("redmi");
            await PumpUntilCompletedAsync(ui, disconnectAll, "DisconnectAllAsync completes");
            await PumpUntilAsync(
                ui,
                () => row.Status == DeviceStatus.ManualDisconnected,
                label: "late Opened did not win over the hold");

            Assert.True(h.Audio.DisconnectCalls >= 1, "fake received the cleanup disconnect");
            Assert.Equal(1, h.Audio.ConnectCalls);
            Assert.False(h.Coordinator.CanDisconnectAll);
            await PumpForAsync(ui, TimeSpan.FromMilliseconds(120)); // > retry delay (20 ms)
            Assert.Equal(1, h.Audio.ConnectCalls);
            Assert.Equal(DeviceStatus.ManualDisconnected, row.Status);
            await PumpUntilCompletedAsync(ui, h.Coordinator.ShutdownAsync(), "ShutdownAsync completes");
        });

        t.Add("coordinator.deferred-dispatcher-connect-failed-and-unsupported", async () =>
        {
            var ui = new DeferredDispatcher();
            using var h = TestHarness.Create(FastOptions, ui);
            h.Settings.Current.SetAutoConnectEnabled("a", false);
            h.Audio.AddDevice("a", "Device A", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await PumpUntilAsync(ui, () => h.Coordinator.Devices.Count == 1, label: "row a created");
            var rowA = h.Coordinator.Devices.Single();

            // Manual connect fails; the event detail is delivered by the queued ConnectFailed event.
            h.Audio.SetConnectResult("a", opened: false, failureDetail: "设备未在超时时间内响应。");
            await h.Coordinator.ConnectAsync("a");
            await PumpUntilAsync(
                ui,
                () => rowA.Status == DeviceStatus.ConnectFailed && rowA.Detail == "设备未在超时时间内响应。",
                label: "ConnectFailed detail from the deferred event");
            Assert.Equal("设备未在超时时间内响应。", rowA.StatusText);
            Assert.Equal("重试", rowA.PrimaryActionText);
            Assert.Equal(1, h.Audio.ConnectCalls);

            // Unsupported is preserved even when the queued event is handled after the command
            // continuation already wrote ConnectFailed; it is never turned into a retry.
            h.Audio.SetConnectResult("a", opened: false, unsupported: true);
            await h.Coordinator.ConnectAsync("a");
            await PumpUntilAsync(
                ui,
                () => rowA.Status == DeviceStatus.Unsupported,
                label: "Unsupported from the deferred event");
            await PumpForAsync(ui, TimeSpan.FromMilliseconds(80));
            Assert.Equal(2, h.Audio.ConnectCalls);
            Assert.Equal(DeviceStatus.Unsupported, rowA.Status);
            Assert.False(h.Coordinator.CanDisconnectAll);

            // Auto-on Unsupported device discovered later: the queued Unsupported event cancels the
            // loop and no auto retry follows.
            h.Audio.SetConnectResult("b", opened: false, unsupported: true);
            h.Audio.AddDevice("b", "Device B", BluetoothLinkState.Linked);
            await PumpUntilAsync(
                ui,
                () => h.Coordinator.Devices.Any(r => r.Id == "b"),
                label: "row b created");
            var rowB = h.Coordinator.Devices.Single(r => r.Id == "b");
            await PumpUntilAsync(
                ui,
                () => rowB.Status == DeviceStatus.Unsupported,
                label: "auto Unsupported from the deferred event");
            var callsAfterB = h.Audio.ConnectCalls;
            Assert.Equal(3, callsAfterB);
            await PumpForAsync(ui, TimeSpan.FromMilliseconds(120));
            Assert.Equal(callsAfterB, h.Audio.ConnectCalls);
            Assert.Equal(DeviceStatus.Unsupported, rowB.Status);
            Assert.False(h.Coordinator.CanDisconnectAll);
            await PumpUntilCompletedAsync(ui, h.Coordinator.ShutdownAsync(), "ShutdownAsync completes");
        });

        t.Add("coordinator.close-during-auto-confirm-reconnects", async () =>
        {
            // Regression for the auto-reconnect guarantee: a close can race the post-connect
            // confirmation while the row is still Connecting (so the Close event is ignored), and the
            // loop's success write can land after that event. The final re-check must downgrade the stale
            // Connected and the pending reconnect must be replayed once the exiting loop cleaned up.
            var ui = new DeferredDispatcher();
            using var h = TestHarness.Create(FastOptions, ui);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Audio.SuppressConnectedEvents = true;
            var openedChecks = 0;
            h.Audio.IsOpenedHook = id =>
            {
                if (id != "redmi")
                {
                    return null;
                }

                if (Interlocked.Increment(ref openedChecks) != 1)
                {
                    return null;
                }

                // First call is the loop's confirmation check: report "opened" and queue a close event
                // while the row is still Connecting; later calls report the real (closed) state.
                h.Audio.SimulateUnexpectedClose("redmi");
                return true;
            };
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();

            await PumpUntilAsync(ui, () => h.Coordinator.Devices.Count == 1, label: "device row created");
            var row = h.Coordinator.Devices.Single();
            await PumpUntilAsync(
                ui,
                () => h.Audio.ConnectCalls >= 2
                    && row.Status == DeviceStatus.Connected
                    && Volatile.Read(ref openedChecks) >= 4,
                TimeSpan.FromSeconds(5),
                "auto reconnect after a close during confirmation");

            Assert.Equal(2, h.Audio.ConnectCalls);
            Assert.Equal(4, openedChecks);
            Assert.Equal(DeviceStatus.Connected, row.Status);
            await PumpUntilCompletedAsync(ui, h.Coordinator.ShutdownAsync(), "ShutdownAsync completes");
        });

        t.Add("coordinator.notlinked-wake-poll-then-linked", async () =>
        {
            var options = new AutoConnectOptions
            {
                LinkedRetryDelays = new[] { TimeSpan.FromMilliseconds(150) },
                WakeRetryDelays = new[] { TimeSpan.FromMilliseconds(25) },
                MaxWakeAttempts = 2,
                NotLinkedPollInterval = TimeSpan.FromMilliseconds(10),
                NotLinkedWakeInterval = TimeSpan.FromMilliseconds(300),
                UnexpectedDisconnectDelay = TimeSpan.FromMilliseconds(20),
                OpenedConfirmDelay = TimeSpan.FromMilliseconds(5),
            };
            using var h = TestHarness.Create(options);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.NotLinked);
            h.Audio.SetConnectResult("redmi", opened: false, failureDetail: "未链接");
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitForRowAsync(h.Coordinator, "redmi");
            var row = h.Coordinator.Devices.Single();

            // NotLinked: wake attempts run with WakeRetryDelays while showing BluetoothNotConnected.
            await WaitUntilAsync(
                () => row.Status == DeviceStatus.BluetoothNotConnected && h.Audio.ConnectCalls >= 1,
                TimeSpan.FromSeconds(3),
                "first wake attempt");
            // 自动重试失败会把事件里的原因带到 BluetoothNotConnected（不再只显示笼统等待文案）。
            Assert.Equal("未链接", row.Detail);
            Assert.Equal("未链接", row.StatusText);
            Assert.Equal("连接", row.PrimaryActionText);
            await WaitUntilAsync(() => h.Audio.ConnectCalls >= 2, TimeSpan.FromSeconds(3), "second wake attempt");

            // Wake attempts exhausted: fall back to polling the link; no ConnectAsync during polling.
            var queriesAtTwo = h.Audio.LinkQueryCalls;
            await WaitUntilAsync(
                () => h.Audio.LinkQueryCalls >= queriesAtTwo + 3,
                TimeSpan.FromSeconds(3),
                "link polling after wake attempts");
            Assert.Equal(2, h.Audio.ConnectCalls);

            // After NotLinkedWakeInterval exactly one extra wake is allowed (call 3), then polling resumes.
            await WaitUntilAsync(() => h.Audio.ConnectCalls >= 3, TimeSpan.FromSeconds(3), "extra wake after NotLinkedWakeInterval");
            await WaitUntilAsync(
                () => row.Status == DeviceStatus.BluetoothNotConnected,
                TimeSpan.FromSeconds(3),
                "BluetoothNotConnected after the extra wake");
            var queriesAtThree = h.Audio.LinkQueryCalls;
            await WaitUntilAsync(
                () => h.Audio.LinkQueryCalls >= queriesAtThree + 3,
                TimeSpan.FromSeconds(3),
                "polling after the extra wake");
            Assert.Equal(3, h.Audio.ConnectCalls);

            // Link becomes Linked while connect still fails: the normal retry path shows Waiting.
            h.Audio.SetLink("redmi", BluetoothLinkState.Linked);
            await WaitUntilAsync(
                () => row.Status == DeviceStatus.Waiting && h.Audio.ConnectCalls >= 4,
                TimeSpan.FromSeconds(3),
                "linked attempt after polling");
            Assert.Equal(4, h.Audio.ConnectCalls);

            // Back to NotLinked: a Linked/Unknown iteration reset the wake counter, so two wake attempts
            // are allowed again (calls 5 and 6).
            h.Audio.SetLink("redmi", BluetoothLinkState.NotLinked);
            await WaitUntilAsync(() => h.Audio.ConnectCalls >= 6, TimeSpan.FromSeconds(3), "two wake attempts after the Linked reset");
            Assert.Equal(6, h.Audio.ConnectCalls);
            await WaitUntilAsync(
                () => row.Status == DeviceStatus.BluetoothNotConnected,
                TimeSpan.FromSeconds(3),
                "BluetoothNotConnected after the reset wakes");

            // Link up and connect succeeds: the loop ends Connected.
            h.Audio.SetLink("redmi", BluetoothLinkState.Linked);
            h.Audio.SetConnectResult("redmi", opened: true);
            await WaitUntilAsync(() => row.Status == DeviceStatus.Connected, TimeSpan.FromSeconds(3), "connected once the link is up");
            Assert.Equal(7, h.Audio.ConnectCalls);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.reconnect-failure-rearms-auto", async () =>
        {
            var ui = new DeferredDispatcher();
            using var h = TestHarness.Create(FastOptions, ui);
            h.Settings.Current.SetAutoConnectEnabled("redmi", false);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await PumpUntilAsync(ui, () => h.Coordinator.Devices.Count == 1, label: "row created");
            var row = h.Coordinator.Devices.Single();
            await h.Coordinator.ConnectAsync("redmi");
            ui.PumpAll(); // drain the queued Connected event
            Assert.Equal(DeviceStatus.Connected, row.Status);
            h.Coordinator.SetAutoConnect("redmi", true);
            h.Coordinator.SetVolume("redmi", 40);
            Assert.True(row.AutoConnect);

            // Reconnect fails: the row shows ConnectFailed with the event's detail while auto-connect
            // stays on and the loop is re-armed for a background retry. Pump one action at a time so the
            // queued ConnectFailed event is handled before the re-armed loop's next transition.
            h.Audio.SetConnectResult("redmi", opened: false, failureDetail: "连接超时");
            await h.Coordinator.ReconnectAsync("redmi");
            await PumpOneUntilAsync(
                ui,
                () => row.Status == DeviceStatus.ConnectFailed && row.Detail == "连接超时",
                label: "ConnectFailed detail for the reconnect failure");
            Assert.Equal("连接超时", row.StatusText);
            Assert.Equal("重试", row.PrimaryActionText);
            Assert.True(row.AutoConnect);
            Assert.Equal(40, row.VolumePercent);
            Assert.True(h.Settings.Current.IsAutoConnectEnabled("redmi"));
            Assert.Near(0.4f, h.Settings.Current.GetVolume("redmi"), 0.001f);

            var callsAfterFailure = h.Audio.ConnectCalls;
            await PumpUntilAsync(
                ui,
                () => h.Audio.ConnectCalls > callsAfterFailure,
                TimeSpan.FromSeconds(3),
                "auto loop re-armed after the reconnect failure");
            h.Audio.SetConnectResult("redmi", opened: true);
            await PumpUntilAsync(
                ui,
                () => row.Status == DeviceStatus.Connected,
                TimeSpan.FromSeconds(3),
                "auto retry reconnects after the reconnect failure");
            Assert.True(h.Audio.ConnectCalls >= callsAfterFailure + 1);
            Assert.True(row.AutoConnect);
            Assert.Equal(40, row.VolumePercent);
            await PumpUntilCompletedAsync(ui, h.Coordinator.ShutdownAsync(), "ShutdownAsync completes");
        });

        t.Add("coordinator.shutdown-and-dispose-leave-services-to-the-app", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitUntilConnectedAsync(h.Coordinator, "redmi");

            await h.Coordinator.ShutdownAsync();
            Assert.Equal(0, h.Audio.DisposeCount);
            Assert.Equal(0, h.Volume.DisposeCount);

            h.Coordinator.Dispose();
            Assert.Equal(0, h.Audio.DisposeCount);
            Assert.Equal(0, h.Volume.DisposeCount);
        });

        t.Add("coordinator.auto-retry-shows-failure-detail", async () =>
        {
            using var h = TestHarness.Create(CreateOptions(linkedRetryDelay: TimeSpan.FromMilliseconds(300)));
            const string reason = "设备未在超时时间内响应。请在设备端确认连接，或在其蓝牙设备列表中选择本机。";
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
            h.Audio.SetConnectResult("redmi", opened: false, failureDetail: reason);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitForRowAsync(h.Coordinator, "redmi");
            var row = h.Coordinator.Devices.Single();

            // Auto retry used to replace ConnectFailed with a detail-less Waiting; the reason must survive.
            await WaitUntilAsync(
                () => row.Status == DeviceStatus.Waiting && row.Detail == reason,
                TimeSpan.FromSeconds(3),
                "Waiting carries the event detail");
            Assert.Equal(reason, row.StatusText);
            Assert.Equal("连接", row.PrimaryActionText);
            Assert.True(row.CanUsePrimaryAction);
            Assert.False(row.IsBusy);
            Assert.False(row.IsConnected);

            // The next attempt starts as Connecting and clears the old reason; block it so this is observable.
            h.Audio.SetConnectResult("redmi", opened: false, block: true, failureDetail: reason);
            await WaitUntilAsync(
                () => row.Status == DeviceStatus.Connecting && row.Detail == null,
                TimeSpan.FromSeconds(3),
                "next auto attempt clears the previous detail");
            Assert.Equal("正在连接…", row.StatusText);
            Assert.Equal("连接中…", row.PrimaryActionText);
            Assert.False(row.CanUsePrimaryAction);
            h.Audio.ReleaseConnect("redmi");
            await WaitUntilAsync(
                () => row.Status == DeviceStatus.Waiting && row.Detail == reason,
                TimeSpan.FromSeconds(3),
                "blocked attempt fails with the detail again");

            // No event detail at all: fall back to the mapped retry explanation rather than dropping the reason.
            h.Audio.SuppressConnectFailureEvents = true;
            h.Audio.SetConnectResult("redmi", opened: false);
            await WaitUntilAsync(
                () => row.Status == DeviceStatus.Waiting && row.Detail == "连接超时 · 稍后自动重试",
                TimeSpan.FromSeconds(3),
                "mapped fallback detail when no event reason arrives");
            Assert.Equal("连接超时 · 稍后自动重试", row.StatusText);
            Assert.Equal("连接", row.PrimaryActionText);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.notlinked-wake-failure-shows-detail", async () =>
        {
            var options = new AutoConnectOptions
            {
                LinkedRetryDelays = new[] { TimeSpan.FromMilliseconds(20) },
                WakeRetryDelays = new[] { TimeSpan.FromMilliseconds(20) },
                MaxWakeAttempts = 1,
                NotLinkedPollInterval = TimeSpan.FromMilliseconds(10),
                NotLinkedWakeInterval = TimeSpan.FromMilliseconds(600),
                UnexpectedDisconnectDelay = TimeSpan.FromMilliseconds(20),
                OpenedConfirmDelay = TimeSpan.FromMilliseconds(5),
            };
            using var h = TestHarness.Create(options);
            const string reason = "设备未在超时时间内响应。";
            h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.NotLinked);
            h.Audio.SetConnectResult("redmi", opened: false, failureDetail: reason);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitForRowAsync(h.Coordinator, "redmi");
            var row = h.Coordinator.Devices.Single();

            await WaitUntilAsync(
                () => row.Status == DeviceStatus.BluetoothNotConnected && row.Detail == reason,
                TimeSpan.FromSeconds(3),
                "NotLinked wake failure keeps the event detail");
            Assert.Equal(reason, row.StatusText);
            Assert.Equal("连接", row.PrimaryActionText);
            Assert.True(row.CanUsePrimaryAction);

            // Polling between wake attempts must not wipe the reason.
            var queriesBefore = h.Audio.LinkQueryCalls;
            await WaitUntilAsync(
                () => h.Audio.LinkQueryCalls >= queriesBefore + 3,
                TimeSpan.FromSeconds(3),
                "link polling after the wake attempt");
            Assert.Equal(1, h.Audio.ConnectCalls);
            Assert.Equal(DeviceStatus.BluetoothNotConnected, row.Status);
            Assert.Equal(reason, row.Detail);
            Assert.Equal(reason, row.StatusText);

            // The next allowed wake has no event detail: mapped fallback, then success clears the detail.
            h.Audio.SuppressConnectFailureEvents = true;
            await WaitUntilAsync(
                () => row.Status == DeviceStatus.BluetoothNotConnected
                    && row.Detail == "等待手机蓝牙连接 · 将自动重试",
                TimeSpan.FromSeconds(3),
                "mapped fallback detail for a wake failure without an event reason");
            Assert.Equal("等待手机蓝牙连接 · 将自动重试", row.StatusText);
            Assert.Equal(2, h.Audio.ConnectCalls);

            h.Audio.SetLink("redmi", BluetoothLinkState.Linked);
            h.Audio.SetConnectResult("redmi", opened: true);
            await WaitUntilAsync(
                () => row.Status == DeviceStatus.Connected,
                TimeSpan.FromSeconds(3),
                "connected once the link is up");
            Assert.Equal(3, h.Audio.ConnectCalls);
            Assert.Null(row.Detail);
            Assert.Equal("已连接 · 独立音量", row.StatusText);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.cascade-restore-keeps-other-connected", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.CascadeRestoreEnabled = true;
            h.Audio.CascadeRestoreDelay = TimeSpan.FromMilliseconds(20);
            h.Audio.AddDevice("a", "Device A", BluetoothLinkState.Linked);
            h.Audio.AddDevice("b", "Device B", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitUntilAsync(
                () => h.Coordinator.Devices.Count == 2 && h.Coordinator.Devices.All(r => r.Status == DeviceStatus.Connected),
                TimeSpan.FromSeconds(3),
                "both devices connected");
            await WaitForActiveAsync(h.Volume, "a", "b");
            var rowA = h.Coordinator.Devices.Single(r => r.Id == "a");
            var rowB = h.Coordinator.Devices.Single(r => r.Id == "b");
            var connects = h.Audio.ConnectCalls;

            await h.Coordinator.DisconnectAsync("a");
            Assert.Equal(DeviceStatus.ManualDisconnected, rowA.Status);
            Assert.Equal(DeviceStatus.Connected, rowB.Status); // no Closed event while the fake restores B

            await WaitUntilAsync(
                () => h.Audio.CascadeReopensSucceeded == 1 && h.Audio.IsOpened("b"),
                TimeSpan.FromSeconds(3),
                "cascade restore reopens B");
            Assert.False(h.Audio.IsOpened("a"));
            Assert.Equal(1, h.Audio.CascadeRestoresScheduled);
            Assert.Equal(1, h.Audio.CascadeRestoreAttempts);
            Assert.Equal(1, h.Audio.CascadeReopensSucceeded);
            Assert.Equal(0, h.Audio.CascadeReopenFailures);
            Assert.Equal(connects, h.Audio.ConnectCalls);
            Assert.Equal(DeviceStatus.Connected, rowB.Status);
            Assert.Equal(DeviceStatus.ManualDisconnected, rowA.Status);
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);
            Assert.True(h.Volume.Active.ContainsKey("b"));
            Assert.False(h.Volume.Active.ContainsKey("a"));
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.cascade-restore-failure-downgrades-and-auto-recovers", async () =>
        {
            using var h = TestHarness.Create(CreateOptions(unexpectedDisconnectDelay: TimeSpan.FromMilliseconds(200)));
            h.Audio.CascadeRestoreEnabled = true;
            h.Audio.CascadeRestoreDelay = TimeSpan.FromMilliseconds(20);
            h.Audio.CascadeReopenSucceeds = false;
            const string reason = "联动恢复失败：设备未响应。";
            h.Audio.CascadeReopenFailureDetail = reason;
            h.Audio.AddDevice("a", "Device A", BluetoothLinkState.Linked);
            h.Audio.AddDevice("b", "Device B", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitUntilAsync(
                () => h.Coordinator.Devices.Count == 2 && h.Coordinator.Devices.All(r => r.Status == DeviceStatus.Connected),
                TimeSpan.FromSeconds(3),
                "both devices connected");
            await WaitForActiveAsync(h.Volume, "a", "b");
            var rowA = h.Coordinator.Devices.Single(r => r.Id == "a");
            var rowB = h.Coordinator.Devices.Single(r => r.Id == "b");

            await h.Coordinator.DisconnectAsync("a");
            await WaitUntilAsync(
                () => h.Audio.CascadeReopenFailures == 1
                    && rowB.Status == DeviceStatus.Disconnected
                    && rowB.Detail == reason,
                TimeSpan.FromSeconds(3),
                "failed cascade restore downgrades B with the reason");
            Assert.Equal(reason, rowB.StatusText);
            Assert.False(rowB.IsConnected);
            Assert.False(h.Audio.IsOpened("b"));
            Assert.False(h.Volume.Active.ContainsKey("b"));
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);
            Assert.Equal(DeviceStatus.ManualDisconnected, rowA.Status);

            await WaitUntilAsync(
                () => rowB.Status == DeviceStatus.Connected
                    && h.Audio.ConnectCalls >= 3
                    && h.Audio.IsOpened("b"),
                TimeSpan.FromSeconds(3),
                "auto-connect retries and recovers B");
            Assert.Equal(3, h.Audio.ConnectCalls);
            Assert.Null(rowB.Detail);
            Assert.Equal("已连接 · 独立音量", rowB.StatusText);
            Assert.True(h.Volume.Active.ContainsKey("b"));
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);
            Assert.Equal(DeviceStatus.ManualDisconnected, rowA.Status);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.disconnect-all-suppresses-cascade-restore", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.CascadeRestoreEnabled = true;
            h.Audio.CascadeRestoreDelay = TimeSpan.FromMilliseconds(30);
            h.Audio.AddDevice("a", "Device A", BluetoothLinkState.Linked);
            h.Audio.AddDevice("b", "Device B", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitUntilAsync(
                () => h.Coordinator.Devices.Count == 2 && h.Coordinator.Devices.All(r => r.Status == DeviceStatus.Connected),
                TimeSpan.FromSeconds(3),
                "both devices connected");
            await WaitForActiveAsync(h.Volume, "a", "b");
            var connects = h.Audio.ConnectCalls;

            await h.Coordinator.DisconnectAllAsync();
            Assert.True(h.Coordinator.Devices.All(r => r.Status == DeviceStatus.ManualDisconnected));
            Assert.False(h.Coordinator.CanDisconnectAll);
            Assert.Equal(0, h.Volume.Active.Count);
            Assert.False(h.Audio.IsOpened("a"));
            Assert.False(h.Audio.IsOpened("b"));
            Assert.Equal(0, h.Audio.CascadeRestoresScheduled);
            Assert.Equal(0, h.Audio.CascadeRestoreAttempts);

            await Task.Delay(120); // > cascade delay (30 ms) and retry delay (20 ms)
            Assert.Equal(0, h.Audio.CascadeRestoresScheduled);
            Assert.Equal(0, h.Audio.CascadeRestoreAttempts);
            Assert.False(h.Audio.IsOpened("a"));
            Assert.False(h.Audio.IsOpened("b"));
            Assert.Equal(connects, h.Audio.ConnectCalls);
            Assert.True(h.Coordinator.Devices.All(r => r.Status == DeviceStatus.ManualDisconnected));
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.disconnect-all-during-inflight-cascade-restore", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.CascadeRestoreEnabled = true;
            h.Audio.CascadeRestoreDelay = TimeSpan.FromMilliseconds(10);
            h.Audio.BlockCascadeReopen = true;
            h.Audio.AddDevice("a", "Device A", BluetoothLinkState.Linked);
            h.Audio.AddDevice("b", "Device B", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitUntilAsync(
                () => h.Coordinator.Devices.Count == 2 && h.Coordinator.Devices.All(r => r.Status == DeviceStatus.Connected),
                TimeSpan.FromSeconds(3),
                "both devices connected");
            await WaitForActiveAsync(h.Volume, "a", "b");
            var rowA = h.Coordinator.Devices.Single(r => r.Id == "a");
            var rowB = h.Coordinator.Devices.Single(r => r.Id == "b");
            var connects = h.Audio.ConnectCalls;

            await h.Coordinator.DisconnectAsync("a");
            Assert.Equal(DeviceStatus.ManualDisconnected, rowA.Status);
            await WaitUntilAsync(
                () => h.Audio.CascadeReopenWaiting == 1,
                TimeSpan.FromSeconds(3),
                "cascade restore is in flight past its alive check");
            Assert.Equal(DeviceStatus.Connected, rowB.Status);
            Assert.False(h.Audio.IsOpened("b")); // the system closed it; the fake is about to reopen it

            var disconnectAll = h.Coordinator.DisconnectAllAsync();
            h.Audio.ReleaseCascadeReopen();
            await disconnectAll;
            await WaitUntilAsync(
                () => h.Audio.CascadeReopensSucceeded == 1
                    && rowA.Status == DeviceStatus.ManualDisconnected
                    && rowB.Status == DeviceStatus.ManualDisconnected
                    && !h.Audio.IsOpened("b"),
                TimeSpan.FromSeconds(3),
                "in-flight cascade reopen is cleaned up under the all-disconnect hold");
            await Task.Delay(120);
            Assert.False(h.Audio.IsOpened("a"));
            Assert.False(h.Audio.IsOpened("b"));
            Assert.Equal(DeviceStatus.ManualDisconnected, rowA.Status);
            Assert.Equal(DeviceStatus.ManualDisconnected, rowB.Status);
            Assert.Equal(connects, h.Audio.ConnectCalls);
            Assert.False(h.Coordinator.CanDisconnectAll);
            Assert.Equal(0, h.Volume.Active.Count);
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);
            Assert.Equal(1, h.Audio.CascadeRestoresScheduled);
            Assert.Equal(1, h.Audio.CascadeReopensSucceeded);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.manual-hold-during-inflight-cascade-restore", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.CascadeRestoreEnabled = true;
            h.Audio.CascadeRestoreDelay = TimeSpan.FromMilliseconds(10);
            h.Audio.BlockCascadeReopen = true;
            h.Audio.AddDevice("a", "Device A", BluetoothLinkState.Linked);
            h.Audio.AddDevice("b", "Device B", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitUntilAsync(
                () => h.Coordinator.Devices.Count == 2 && h.Coordinator.Devices.All(r => r.Status == DeviceStatus.Connected),
                TimeSpan.FromSeconds(3),
                "both devices connected");
            await WaitForActiveAsync(h.Volume, "a", "b");
            var rowA = h.Coordinator.Devices.Single(r => r.Id == "a");
            var rowB = h.Coordinator.Devices.Single(r => r.Id == "b");
            var connects = h.Audio.ConnectCalls;

            await h.Coordinator.DisconnectAsync("a");
            await WaitUntilAsync(
                () => h.Audio.CascadeReopenWaiting == 1,
                TimeSpan.FromSeconds(3),
                "cascade restore is in flight");
            Assert.Equal(DeviceStatus.Connected, rowB.Status);

            // User manually disconnects B while the restore is in flight; the restore still reopens it
            // after release, and the hold safety net must close it again and keep the row manual-disconnected.
            await h.Coordinator.DisconnectAsync("b");
            Assert.Equal(DeviceStatus.ManualDisconnected, rowB.Status);
            Assert.False(h.Audio.IsOpened("b"));
            h.Audio.ReleaseCascadeReopen();
            await WaitUntilAsync(
                () => h.Audio.CascadeReopensSucceeded == 1
                    && rowB.Status == DeviceStatus.ManualDisconnected
                    && !h.Audio.IsOpened("b"),
                TimeSpan.FromSeconds(3),
                "late cascade reopen under a manual hold is disconnected again");
            await Task.Delay(100);
            Assert.Equal(DeviceStatus.ManualDisconnected, rowB.Status);
            Assert.Equal(DeviceStatus.ManualDisconnected, rowA.Status);
            Assert.False(h.Audio.IsOpened("a"));
            Assert.False(h.Audio.IsOpened("b"));
            Assert.Equal(connects, h.Audio.ConnectCalls);
            Assert.False(h.Coordinator.CanDisconnectAll);
            Assert.Equal(0, h.Volume.Active.Count);
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);
            await h.Coordinator.ShutdownAsync();
        });

        t.Add("coordinator.active-target-set-matches-connected-rows", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Settings.Current.SetAutoConnectEnabled("a", false);
            h.Settings.Current.SetAutoConnectEnabled("b", false);
            h.Audio.AddDevice("a", "Device A", BluetoothLinkState.Linked);
            h.Audio.AddDevice("b", "Device B", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitForRowAsync(h.Coordinator, "a");
            await WaitForRowAsync(h.Coordinator, "b");
            var rowA = h.Coordinator.Devices.Single(r => r.Id == "a");
            var rowB = h.Coordinator.Devices.Single(r => r.Id == "b");
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);

            await h.Coordinator.ConnectAsync("a");
            await h.Coordinator.ConnectAsync("b");
            Assert.Equal(DeviceStatus.Connected, rowA.Status);
            Assert.Equal(DeviceStatus.Connected, rowB.Status);
            h.Coordinator.SetGain("a", 8.5d);
            h.Coordinator.SetGain("b", 12d);
            Assert.Near(8.5f, h.Volume.ActiveGains["a"], 0.01f);
            Assert.Near(12f, h.Volume.ActiveGains["b"], 0.01f);
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);
            Assert.True(h.Volume.Active.ContainsKey("a"));
            Assert.True(h.Volume.Active.ContainsKey("b"));

            // While Reconnect is blocked after releasing its old connection, the row is not connected
            // and must not remain in the active volume set.
            h.Audio.SetConnectResult("a", opened: true, block: true);
            var reconnectTask = h.Coordinator.ReconnectAsync("a");
            await WaitUntilAsync(
                () => rowA.Status == DeviceStatus.Reconnecting && h.Audio.ConnectCalls >= 3,
                TimeSpan.FromSeconds(3),
                "reconnect blocked after its old connection was released");
            Assert.False(rowA.IsConnected);
            Assert.False(h.Volume.Active.ContainsKey("a"));
            Assert.False(h.Volume.ActiveGains.ContainsKey("a"));
            Assert.True(h.Volume.Active.ContainsKey("b"));
            Assert.Near(12f, h.Volume.ActiveGains["b"], 0.01f);
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);
            h.Audio.ReleaseConnect("a");
            await reconnectTask;
            Assert.Equal(DeviceStatus.Connected, rowA.Status);
            Assert.Near(8.5f, h.Volume.ActiveGains["a"], 0.01f);
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);
            Assert.True(h.Volume.Active.ContainsKey("a"));

            // A failed Reconnect leaves A on ConnectFailed; the active set must drop A and keep B.
            h.Audio.SetConnectResult("a", opened: false, failureDetail: "连接超时");
            await h.Coordinator.ReconnectAsync("a");
            Assert.Equal(DeviceStatus.ConnectFailed, rowA.Status);
            Assert.False(rowA.IsConnected);
            Assert.False(h.Volume.Active.ContainsKey("a"));
            Assert.False(h.Volume.ActiveGains.ContainsKey("a"));
            Assert.True(h.Volume.Active.ContainsKey("b"));
            Assert.Near(12f, h.Volume.ActiveGains["b"], 0.01f);
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);

            // A successful retry and a single disconnect keep the invariant as well.
            h.Audio.SetConnectResult("a", opened: true);
            await h.Coordinator.ReconnectAsync("a");
            Assert.Equal(DeviceStatus.Connected, rowA.Status);
            Assert.Near(8.5f, h.Volume.ActiveGains["a"], 0.01f);
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);
            await h.Coordinator.DisconnectAsync("b");
            Assert.Equal(DeviceStatus.ManualDisconnected, rowB.Status);
            Assert.False(h.Volume.Active.ContainsKey("b"));
            Assert.False(h.Volume.ActiveGains.ContainsKey("b"));
            Assert.True(h.Volume.Active.ContainsKey("a"));
            Assert.Near(8.5f, h.Volume.ActiveGains["a"], 0.01f);
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);
            await h.Coordinator.ShutdownAsync();
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);
        });

        t.Add("coordinator.shutdown-late-cascade-reopen-is-disconnected", async () =>
        {
            using var h = TestHarness.Create(FastOptions);
            h.Audio.CascadeRestoreEnabled = true;
            h.Audio.CascadeRestoreDelay = TimeSpan.FromMilliseconds(10);
            h.Audio.BlockCascadeReopen = true;
            h.Audio.AddDevice("a", "Device A", BluetoothLinkState.Linked);
            h.Audio.AddDevice("b", "Device B", BluetoothLinkState.Linked);
            h.Coordinator.Start();
            h.Audio.CompleteEnumeration();
            await WaitUntilAsync(
                () => h.Coordinator.Devices.Count == 2 && h.Coordinator.Devices.All(r => r.Status == DeviceStatus.Connected),
                TimeSpan.FromSeconds(3),
                "both devices connected");
            var rowA = h.Coordinator.Devices.Single(r => r.Id == "a");
            var rowB = h.Coordinator.Devices.Single(r => r.Id == "b");
            var connects = h.Audio.ConnectCalls;

            await h.Coordinator.DisconnectAsync("a");
            await WaitUntilAsync(
                () => h.Audio.CascadeReopenWaiting == 1,
                TimeSpan.FromSeconds(3),
                "cascade restore is in flight");
            Assert.Equal(DeviceStatus.Connected, rowB.Status);

            // Shutdown disconnects B and suppresses new restores; the already in-flight restore still
            // reopens B after release, and the shutdown safety net must disconnect it again.
            var shutdown = h.Coordinator.ShutdownAsync();
            h.Audio.ReleaseCascadeReopen();
            await shutdown;
            await WaitUntilAsync(
                () => h.Audio.CascadeReopensSucceeded == 1
                    && rowA.Status == DeviceStatus.Disconnected
                    && rowB.Status == DeviceStatus.Disconnected
                    && !h.Audio.IsOpened("b"),
                TimeSpan.FromSeconds(3),
                "late cascade reopen after shutdown is disconnected");
            await Task.Delay(100);
            Assert.Equal(DeviceStatus.Disconnected, rowA.Status);
            Assert.Equal(DeviceStatus.Disconnected, rowB.Status);
            Assert.False(h.Audio.IsOpened("a"));
            Assert.False(h.Audio.IsOpened("b"));
            Assert.Equal(connects, h.Audio.ConnectCalls);
            Assert.Equal(0, h.Volume.Active.Count);
            AssertActiveTargetsMatchConnectedRows(h.Coordinator, h.Volume);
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

    /// <summary>
    /// Invariant: the fake volume service's active target set (volumes and gains) equals the currently
    /// connected rows.
    /// </summary>
    private static void AssertActiveTargetsMatchConnectedRows(DeviceCoordinator coordinator, FakeDeviceVolumeService volume)
    {
        var expected = coordinator.Devices
            .Where(row => row.IsConnected)
            .ToDictionary(
                row => row.Id,
                row => new DeviceAudioTarget(row.VolumePercent / 100f, (float)row.GainDb),
                StringComparer.Ordinal);
        var active = volume.Active;
        var activeGains = volume.ActiveGains;
        Assert.Equal(expected.Count, active.Count, "active volume set count");
        Assert.Equal(expected.Count, activeGains.Count, "active gain set count");
        foreach (var pair in expected)
        {
            Assert.True(active.TryGetValue(pair.Key, out var value), $"active volume set missing '{pair.Key}'");
            Assert.Near(pair.Value.Volume, value, 0.001f, $"active volume for '{pair.Key}'");
            Assert.True(activeGains.TryGetValue(pair.Key, out var gain), $"active gain set missing '{pair.Key}'");
            Assert.Near(pair.Value.GainDb, gain, 0.01f, $"active gain for '{pair.Key}'");
        }
    }

    /// <summary>
    /// Pumps the deferred dispatcher until <paramref name="condition"/> holds. Queue order is fully
    /// controlled by the test thread; the short poll only waits for background loop threads to post work.
    /// </summary>
    private static async Task PumpUntilAsync(
        DeferredDispatcher dispatcher,
        Func<bool> condition,
        TimeSpan? timeout = null,
        string? label = null)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(condition);
        var limit = timeout ?? TimeSpan.FromSeconds(3);
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            dispatcher.PumpAll();
            if (condition())
            {
                return;
            }

            if (stopwatch.Elapsed >= limit)
            {
                throw new AssertException(
                    $"Timed out after {limit.TotalMilliseconds:0} ms waiting for {label ?? "condition"} while pumping the deferred dispatcher.");
            }

            await Task.Delay(5);
        }
    }

    /// <summary>Pumps one queued UI action at a time until <paramref name="condition"/> holds.</summary>
    private static async Task PumpOneUntilAsync(
        DeferredDispatcher dispatcher,
        Func<bool> condition,
        TimeSpan? timeout = null,
        string? label = null)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(condition);
        var limit = timeout ?? TimeSpan.FromSeconds(3);
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            if (condition())
            {
                return;
            }

            if (stopwatch.Elapsed >= limit)
            {
                throw new AssertException(
                    $"Timed out after {limit.TotalMilliseconds:0} ms waiting for {label ?? "condition"} while pumping one deferred action at a time.");
            }

            if (dispatcher.PumpOne() == 0)
            {
                await Task.Delay(5);
            }
        }
    }

    /// <summary>Pumps the deferred dispatcher until <paramref name="task"/> completes, then awaits it.</summary>
    private static async Task PumpUntilCompletedAsync(
        DeferredDispatcher dispatcher,
        Task task,
        string label,
        TimeSpan? timeout = null)
    {
        await PumpUntilAsync(dispatcher, () => task.IsCompleted, timeout, label);
        await task;
    }

    /// <summary>Keeps pumping for a bounded negative assertion (e.g. "no reconnect within N ms").</summary>
    private static async Task PumpForAsync(DeferredDispatcher dispatcher, TimeSpan duration)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            dispatcher.PumpAll();
            if (stopwatch.Elapsed >= duration)
            {
                return;
            }

            await Task.Delay(5);
        }
    }

    /// <summary>
    /// Queueing dispatcher that behaves like WPF's <c>Dispatcher.BeginInvoke</c>: <see cref="Post"/> only
    /// enqueues, and the test thread drains the queue explicitly. This exercises the real marshalled
    /// event path (events are not executed inline on the raising thread) with deterministic ordering.
    /// </summary>
    private sealed class DeferredDispatcher : IUiDispatcher
    {
        private readonly ConcurrentQueue<Action> _queue = new();

        public int PendingCount => _queue.Count;

        public void Post(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            _queue.Enqueue(action);
        }

        public int PumpOne()
        {
            if (!_queue.TryDequeue(out var action))
            {
                return 0;
            }

            action();
            return 1;
        }

        public int PumpAll()
        {
            var pumped = 0;
            while (_queue.TryDequeue(out var action))
            {
                action();
                pumped++;
            }

            return pumped;
        }
    }

    /// <summary>Wires the fakes, an <see cref="InlineDispatcher"/> and a coordinator; can restart over the same services.</summary>
    private sealed class TestHarness : IDisposable
    {
        private TestHarness(
            AutoConnectOptions options,
            IUiDispatcher? dispatcher = null,
            FakeAudioSinkService? audio = null,
            FakeDeviceVolumeService? volume = null,
            FakeSettingsStore? settings = null)
        {
            Audio = audio ?? new FakeAudioSinkService();
            Volume = volume ?? new FakeDeviceVolumeService();
            Settings = settings ?? new FakeSettingsStore();
            Dispatcher = dispatcher ?? new InlineDispatcher();
            Coordinator = new DeviceCoordinator(Audio, Volume, Settings, Dispatcher, options, Log);
        }

        public FakeAudioSinkService Audio { get; }

        public FakeDeviceVolumeService Volume { get; }

        public FakeSettingsStore Settings { get; }

        public IUiDispatcher Dispatcher { get; }

        public DeviceCoordinator Coordinator { get; }

        public List<string> Logs { get; } = new();

        public string[] LogsSnapshot
        {
            get
            {
                lock (Logs)
                {
                    return Logs.ToArray();
                }
            }
        }

        public static TestHarness Create(AutoConnectOptions options, IUiDispatcher? dispatcher = null) => new(options, dispatcher);

        /// <summary>Creates a second coordinator over the same fake services and settings.</summary>
        public TestHarness Restart(AutoConnectOptions options) => new(options, audio: Audio, volume: Volume, settings: Settings);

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
