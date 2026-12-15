using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BTAudioBridge.Core.Audio;
using BTAudioBridge.Tests.Fakes;
using static BTAudioBridge.Tests.TestWait;

namespace BTAudioBridge.Tests;

public static class DeviceVolumeServiceTests
{
    // Millisecond timings so the 8 tests stay fast and the waits are not dominated by the 1 s / 10 s defaults.
    private static readonly DeviceVolumeOptions FastOptions = new()
    {
        ScanInterval = TimeSpan.FromMilliseconds(20),
        UnmappedWarningDelay = TimeSpan.FromMilliseconds(60),
    };

    public static void Register(TestRunner t)
    {
        t.Add("volume.applies-desired", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f);
            using var svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, float> { ["dev"] = 0.25f });
            await WaitUntilAsync(() => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f, label: "desired volume applied");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped),
                label: "Mapped event");
            Assert.Near(0.25f, events.First(e => e.State == VolumeMapState.Mapped).AppliedVolume!.Value, 0.001f);
        });

        t.Add("volume.does-not-overwrite-external-mixer", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f);
            using var svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, float> { ["dev"] = 0.25f });
            await WaitUntilAsync(() => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f, label: "desired volume applied");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped),
                label: "first Mapped event");

            var mappedBeforeExternal = events.Count(e => e.State == VolumeMapState.Mapped);
            src.SetExternalVolume("dev", 0.9f);
            await Task.Delay(120);
            Assert.Near(0.9f, src.Volume("dev"), 0.001f); // 外部 mixer 调整不被持续覆盖
            Assert.Equal(mappedBeforeExternal, events.Count(e => e.State == VolumeMapState.Mapped)); // 无需应用时不重复发事件

            svc.SetDesiredVolume("dev", 0.5f);
            await WaitUntilAsync(() => Math.Abs(src.Volume("dev") - 0.5f) < 0.001f, label: "new desired volume applied");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped
                    && e.AppliedVolume is float applied && Math.Abs(applied - 0.5f) < 0.001f),
                label: "Mapped event for the new volume");
            Assert.Near(0.5f, src.Volume("dev"), 0.001f);
        });

        t.Add("volume.unmapped-warning-then-recovery", async () =>
        {
            var src = new FakeAudioSessionSource();
            using var svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, float> { ["dev"] = 0.25f });

            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Unmapped),
                label: "Unmapped event");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Warning),
                label: "Warning event");
            Assert.Equal(1, events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Unmapped));
            Assert.Equal(1, events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Warning));
            Assert.Equal(0, events.Count(e => e.State == VolumeMapState.Mapped));

            src.Add("dev", "s1", 1.0f);
            await WaitUntilAsync(
                () => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f,
                label: "volume applied after the session appears");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped),
                label: "Mapped event after recovery");
            Assert.Near(
                0.25f,
                events.First(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped).AppliedVolume!.Value,
                0.001f);

            await Task.Delay(120); // Longer than UnmappedWarningDelay and several scan intervals.
            Assert.Equal(1, events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Warning));
            Assert.Equal(1, events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Unmapped));
            var recorded = events.ToList();
            var lastWarning = recorded.FindLastIndex(e => e.State == VolumeMapState.Warning);
            var lastMapped = recorded.FindLastIndex(e => e.State == VolumeMapState.Mapped);
            Assert.True(lastMapped > lastWarning, "no Warning should be emitted after recovery");
        });

        t.Add("volume.session-key-change-reapplies", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f);
            using var svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, float> { ["dev"] = 0.25f });
            await WaitUntilAsync(() => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f, label: "initial volume applied");
            await WaitUntilAsync(
                () => events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped) == 1,
                label: "first Mapped event");

            src.ReplaceSession("dev", "s2", 0.9f); // 模拟默认输出切换/会话重建
            await WaitUntilAsync(
                () => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f,
                label: "volume reapplied after the session key changed");
            await WaitUntilAsync(
                () => events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped) >= 2,
                label: "second Mapped event");
            var mapped = events.Where(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped).ToList();
            Assert.Equal(2, mapped.Count);
            Assert.Near(0.25f, mapped[^1].AppliedVolume!.Value, 0.001f);
        });

        t.Add("volume.independent-devices", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("a", "sa", 1.0f);
            src.Add("b", "sb", 1.0f);
            src.Add("inactive", "si", 0.8f);
            using IDeviceVolumeService svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, float> { ["a"] = 0.2f, ["b"] = 0.7f });

            await WaitUntilAsync(
                () => Math.Abs(src.Volume("a") - 0.2f) < 0.001f && Math.Abs(src.Volume("b") - 0.7f) < 0.001f,
                label: "both volumes applied");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "a" && e.State == VolumeMapState.Mapped)
                    && events.Any(e => e.DeviceId == "b" && e.State == VolumeMapState.Mapped),
                label: "Mapped events for both devices");

            Assert.Near(0.2f, src.Volume("a"), 0.001f);
            Assert.Near(0.7f, src.Volume("b"), 0.001f);
            Assert.Near(0.8f, src.Volume("inactive"), 0.001f); // 未活动设备的会话不被触碰
            Assert.SequenceEqual(
                new[] { "a", "b" },
                src.LastRequestedDeviceIds.OrderBy(id => id, StringComparer.Ordinal));
            Assert.False(events.Any(e => e.DeviceId == "inactive"));

            svc.SetDesiredVolume("a", 0.4f);
            await WaitUntilAsync(() => Math.Abs(src.Volume("a") - 0.4f) < 0.001f, label: "device a updated");
            Assert.Near(0.7f, src.Volume("b"), 0.001f); // b 不受 a 的调整影响
            Assert.Near(0.8f, src.Volume("inactive"), 0.001f);
            Assert.Near(
                0.2f,
                events.First(e => e.DeviceId == "a" && e.State == VolumeMapState.Mapped).AppliedVolume!.Value,
                0.001f);
            Assert.Near(
                0.7f,
                events.First(e => e.DeviceId == "b" && e.State == VolumeMapState.Mapped).AppliedVolume!.Value,
                0.001f);
        });

        t.Add("volume.zero-and-full-boundaries", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 0.5f, mute: true);
            using var svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, float> { ["dev"] = 0f });

            await WaitUntilAsync(() => Math.Abs(src.Volume("dev")) < 0.001f, label: "zero volume applied");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped
                    && e.AppliedVolume is float applied && Math.Abs(applied) < 0.001f),
                label: "Mapped event with readback 0");
            Assert.Near(0f, src.Volume("dev"), 0.001f);
            Assert.True(src.Mute("dev"), "applying 0% must not touch the session mute flag");

            svc.SetDesiredVolume("dev", 1f);
            await WaitUntilAsync(() => Math.Abs(src.Volume("dev") - 1f) < 0.001f, label: "full volume applied");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped
                    && e.AppliedVolume is float applied && Math.Abs(applied - 1f) < 0.001f),
                label: "Mapped event with readback 1");
            Assert.Near(1f, src.Volume("dev"), 0.001f);
            Assert.True(src.Mute("dev"), "applying 100% must not touch the session mute flag");
            Assert.False(events.Any(e => e.State != VolumeMapState.Mapped), "only Mapped events are expected");
        });

        t.Add("volume.removed-device-stops", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f);
            using IDeviceVolumeService svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, float> { ["dev"] = 0.25f });
            await WaitUntilAsync(() => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f, label: "initial volume applied");
            await WaitUntilAsync(
                () => events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped) == 1,
                label: "Mapped event");
            await WaitUntilAsync(() => src.BindingDisposeCount > 0, label: "binding disposed at the end of the round");

            svc.RemoveDevice("dev");
            src.SetExternalVolume("dev", 0.9f); // 移除后该设备不再归服务管理
            svc.RemoveDevice("dev"); // 重复移除是空操作
            await Task.Delay(120);
            Assert.Equal(1, events.Count); // 移除本身不产生事件，之后也不再产生事件
            Assert.Near(0.9f, src.Volume("dev"), 0.001f); // 不再应用
            Assert.True(src.BindingDisposeCount > 0);

            var bindCountAtRest = src.BindCount;
            await Task.Delay(100);
            Assert.Equal(bindCountAtRest, src.BindCount); // 没有活动设备时不再扫描
            Assert.Equal(1, events.Count);
        });

        t.Add("volume.dispose-stops-worker", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f);
            using IDeviceVolumeService svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, float> { ["dev"] = 0.25f });
            await WaitUntilAsync(() => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f, label: "initial volume applied");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped),
                label: "Mapped event");

            svc.Dispose();
            Assert.True(src.Disposed, "Dispose must release the session source");
            Assert.Equal(1, src.DisposeCount);

            var bindCountAtDispose = src.BindCount;
            var eventCountAtDispose = events.Count;
            src.SetExternalVolume("dev", 0.9f);
            await Task.Delay(120);
            Assert.Equal(bindCountAtDispose, src.BindCount); // Dispose 后 worker 不再扫描
            Assert.Equal(eventCountAtDispose, events.Count); // Dispose 后不再发事件
            Assert.Near(0.9f, src.Volume("dev"), 0.001f);
            svc.Dispose(); // 幂等，不抛异常，也不重复释放 source
            Assert.Equal(1, src.DisposeCount);
        });
    }
}
