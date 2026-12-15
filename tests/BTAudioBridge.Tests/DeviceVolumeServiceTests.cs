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
    // Millisecond timings so the tests stay fast and the waits are not dominated by the 1 s / 10 s defaults.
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
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 0f) });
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
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 0f) });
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
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 0f) });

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
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 0f) });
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
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget>
            {
                ["a"] = new(0.2f, 0f),
                ["b"] = new(0.7f, 0f),
            });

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
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0f, 0f) });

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
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 0f) });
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
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 0f) });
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

        t.Add("volume.gain-applies-and-reads-back", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f);
            var logs = new List<string>();
            using var svc = new DeviceVolumeService(src, FastOptions, message =>
            {
                lock (logs)
                {
                    logs.Add(message);
                }
            });
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 8.5f) });

            await WaitUntilAsync(
                () => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f && Math.Abs(src.Gain("dev") - 8.5f) < 0.01f,
                label: "volume and gain applied");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped),
                label: "Mapped event");
            var mapped = events.First(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped);
            Assert.Near(0.25f, mapped.AppliedVolume!.Value, 0.001f);
            Assert.Near(8.5f, mapped.AppliedGainDb!.Value, 0.01f);

            List<string> logSnapshot;
            lock (logs)
            {
                logSnapshot = logs.ToList();
            }

            // The worker logs both the target and the readback for the applied device.
            Assert.True(
                logSnapshot.Any(message => message.Contains("device 'dev'", StringComparison.Ordinal)
                    && message.Contains("target", StringComparison.Ordinal)
                    && message.Contains("readback", StringComparison.Ordinal)
                    && message.Contains("8.5", StringComparison.Ordinal)),
                "expected an apply log with target and readback gain");
        });

        t.Add("volume.gain-change-only-rewrites", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f);
            using var svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 8.5f) });
            await WaitUntilAsync(
                () => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f && Math.Abs(src.Gain("dev") - 8.5f) < 0.01f,
                label: "initial volume and gain applied");
            await WaitUntilAsync(
                () => events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped) == 1,
                label: "first Mapped event");

            // Change both values behind the scheduler's back, then move only the gain target. The rewrite
            // must re-apply the volume target too.
            src.SetExternalVolume("dev", 0.9f);
            src.SetExternalGain("dev", 3.0f);
            svc.SetDesiredGain("dev", 12f);

            await WaitUntilAsync(
                () => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f && Math.Abs(src.Gain("dev") - 12f) < 0.01f,
                label: "volume and gain reapplied after a gain-only change");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped
                    && e.AppliedGainDb is float gain && Math.Abs(gain - 12f) < 0.01f),
                label: "Mapped event with the new gain");
            var mapped = events.Where(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped).ToList();
            Assert.Equal(2, mapped.Count);
            Assert.Near(0.25f, mapped[^1].AppliedVolume!.Value, 0.001f);
            Assert.Near(12f, mapped[^1].AppliedGainDb!.Value, 0.01f);
        });

        t.Add("volume.volume-change-only-rewrites-gain", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f);
            using var svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 8.5f) });
            await WaitUntilAsync(
                () => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f && Math.Abs(src.Gain("dev") - 8.5f) < 0.01f,
                label: "initial volume and gain applied");
            await WaitUntilAsync(
                () => events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped) == 1,
                label: "first Mapped event");

            src.SetExternalGain("dev", 3.0f);
            svc.SetDesiredVolume("dev", 0.5f);

            await WaitUntilAsync(
                () => Math.Abs(src.Volume("dev") - 0.5f) < 0.001f && Math.Abs(src.Gain("dev") - 8.5f) < 0.01f,
                label: "gain and volume reapplied after a volume-only change");
            await WaitUntilAsync(
                () => events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped) == 2,
                label: "second Mapped event");
            var mapped = events.Where(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped).ToList();
            Assert.Near(0.5f, mapped[^1].AppliedVolume!.Value, 0.001f);
            Assert.Near(8.5f, mapped[^1].AppliedGainDb!.Value, 0.01f); // gain target was rewritten from 3.0
        });

        t.Add("volume.unchanged-targets-do-not-rewrite-gain", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f);
            using var svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 8.5f) });
            await WaitUntilAsync(
                () => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f && Math.Abs(src.Gain("dev") - 8.5f) < 0.01f,
                label: "initial volume and gain applied");
            await WaitUntilAsync(
                () => events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped) == 1,
                label: "first Mapped event");

            var mappedBefore = events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped);
            src.SetExternalVolume("dev", 0.9f);
            src.SetExternalGain("dev", 3.0f);
            await Task.Delay(120);
            Assert.Near(0.9f, src.Volume("dev"), 0.001f); // external volume change is preserved
            Assert.Near(3.0f, src.Gain("dev"), 0.01f); // external gain change is preserved
            Assert.Equal(mappedBefore, events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped));

            // Re-sending the same normalized values is not a target change either.
            svc.SetDesiredVolume("dev", 0.25f);
            svc.SetDesiredGain("dev", 8.5f);
            await Task.Delay(80);
            Assert.Near(0.9f, src.Volume("dev"), 0.001f);
            Assert.Near(3.0f, src.Gain("dev"), 0.01f);
            Assert.Equal(mappedBefore, events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped));
        });

        t.Add("volume.gain-write-failure-retries", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f);
            src.FailGainWrites("dev");
            var logs = new List<string>();
            using var svc = new DeviceVolumeService(src, FastOptions, message =>
            {
                lock (logs)
                {
                    logs.Add(message);
                }
            });
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 8.5f) });

            await WaitUntilAsync(
                () =>
                {
                    lock (logs)
                    {
                        return logs.Count(m => m.Contains("gain write failed", StringComparison.Ordinal)) >= 3;
                    }
                },
                label: "at least three failed gain write attempts");

            // A gain write failure must not skip the independent session-volume write.
            Assert.Near(0.25f, src.Volume("dev"), 0.001f);
            Assert.Near(0f, src.Gain("dev"), 0.01f);

            // A matching session exists, so the failure is reported once as an apply-failure warning
            // (never as Unmapped and never with the "no matching loopback session" timer).
            var warnings = events.Where(e => e.DeviceId == "dev" && e.State == VolumeMapState.Warning).ToList();
            Assert.Equal(1, warnings.Count, "exactly one deduplicated apply-failure warning");
            Assert.Null(warnings[0].AppliedVolume);
            Assert.Null(warnings[0].AppliedGainDb);
            Assert.Contains("loopback session mapped but volume/gain apply failed; retrying", warnings[0].Detail);
            Assert.False(events.Any(e => e.State == VolumeMapState.Unmapped), "no Unmapped event while the session exists");
            Assert.False(events.Any(e => e.State == VolumeMapState.Mapped), "no Mapped event while gain is not applied");

            // Longer than UnmappedWarningDelay: the unmapped timer must not have been started.
            await Task.Delay(90);
            Assert.Equal(1, events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Warning));
            Assert.False(events.Any(e => e.Detail is string detail
                && detail.Contains("no matching loopback session", StringComparison.Ordinal)));

            src.FailGainWrites("dev", fail: false);
            await WaitUntilAsync(
                () => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f && Math.Abs(src.Gain("dev") - 8.5f) < 0.01f,
                label: "volume and gain applied once the gain write succeeds");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped
                    && e.AppliedVolume is float volume && Math.Abs(volume - 0.25f) < 0.001f
                    && e.AppliedGainDb is float gain && Math.Abs(gain - 8.5f) < 0.01f),
                label: "Mapped event after the retry succeeded");
            Assert.Equal(1, events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Warning));

            // Mapped clears the dedupe: a later failure while a mapped session exists warns again.
            src.FailGainWrites("dev");
            svc.SetDesiredGain("dev", 12f);
            await WaitUntilAsync(
                () => events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Warning) == 2,
                label: "a new apply failure after Mapped warns again");
            Assert.Near(0.25f, src.Volume("dev"), 0.001f); // the independent volume write still targets 0.25
            Assert.Near(8.5f, src.Gain("dev"), 0.01f); // the failed write leaves the previous gain in place

            src.FailGainWrites("dev", fail: false);
            await WaitUntilAsync(
                () => Math.Abs(src.Gain("dev") - 12f) < 0.01f,
                label: "new gain applied after the second recovery");
            await WaitUntilAsync(
                () => events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped) == 2,
                label: "second Mapped event after the second recovery");
            Assert.Equal(2, events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Warning));
        });

        t.Add("volume.volume-write-failure-still-applies-gain", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f);
            src.FailVolumeWrites("dev");
            var logs = new List<string>();
            using var svc = new DeviceVolumeService(src, FastOptions, message =>
            {
                lock (logs)
                {
                    logs.Add(message);
                }
            });
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 8.5f) });

            await WaitUntilAsync(
                () =>
                {
                    lock (logs)
                    {
                        return logs.Count(m => m.Contains("volume apply: write failed", StringComparison.Ordinal)) >= 2;
                    }
                },
                label: "at least two failed session-volume write attempts");

            // A session-volume write failure must not skip the independent endpoint-gain write.
            Assert.Near(8.5f, src.Gain("dev"), 0.01f);
            Assert.Near(1.0f, src.Volume("dev"), 0.001f); // the session volume write failed, so it is unchanged
            var warnings = events.Where(e => e.DeviceId == "dev" && e.State == VolumeMapState.Warning).ToList();
            Assert.Equal(1, warnings.Count, "exactly one deduplicated apply-failure warning");
            Assert.Null(warnings[0].AppliedVolume);
            Assert.Null(warnings[0].AppliedGainDb);
            Assert.Contains("loopback session mapped but volume/gain apply failed; retrying", warnings[0].Detail);
            Assert.False(events.Any(e => e.State == VolumeMapState.Mapped), "no Mapped event while volume is not applied");
            Assert.False(events.Any(e => e.State == VolumeMapState.Unmapped), "no Unmapped event while the session exists");

            src.FailVolumeWrites("dev", fail: false);
            await WaitUntilAsync(
                () => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f && Math.Abs(src.Gain("dev") - 8.5f) < 0.01f,
                label: "volume applied once its write succeeds");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped
                    && e.AppliedVolume is float volume && Math.Abs(volume - 0.25f) < 0.001f
                    && e.AppliedGainDb is float gain && Math.Abs(gain - 8.5f) < 0.01f),
                label: "Mapped event after the volume write recovered");
            Assert.Equal(1, events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Warning));
        });

        t.Add("volume.apply-failure-warning-resets-on-remove", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f);
            src.FailGainWrites("dev");
            using var svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            var target = new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 8.5f) };
            svc.SetActiveDevices(target);

            await WaitUntilAsync(
                () => events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Warning) == 1,
                label: "first apply-failure warning");

            // Removing the device drops its warning dedupe and stops all gain/volume writes.
            svc.RemoveDevice("dev");
            await Task.Delay(80);
            Assert.Equal(1, events.Count); // removal emits nothing and no further attempts happen
            Assert.Near(0f, src.Gain("dev"), 0.01f);
            Assert.Near(0.25f, src.Volume("dev"), 0.001f);

            // Re-adding starts a new failure episode: the deduplicated warning is emitted again.
            svc.SetActiveDevices(target);
            await WaitUntilAsync(
                () => events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Warning) == 2,
                label: "warning emitted again after RemoveDevice");
            Assert.False(events.Any(e => e.State == VolumeMapState.Mapped));

            // Dropping the device from the active set clears the dedupe in the same way.
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget>());
            await Task.Delay(80);
            Assert.Equal(2, events.Count);
            svc.SetActiveDevices(target);
            await WaitUntilAsync(
                () => events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Warning) == 3,
                label: "warning emitted again after being removed from the active set");
            Assert.Near(0.25f, src.Volume("dev"), 0.001f);
            Assert.False(events.Any(e => e.State == VolumeMapState.Mapped));
        });

        t.Add("volume.gain-applied-after-unmapped-recovery", async () =>
        {
            var src = new FakeAudioSessionSource();
            using var svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 8.5f) });

            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Unmapped),
                label: "Unmapped event");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Warning),
                label: "Warning event");
            var warning = events.First(e => e.DeviceId == "dev" && e.State == VolumeMapState.Warning);
            Assert.Null(warning.AppliedVolume);
            Assert.Null(warning.AppliedGainDb); // warning carries no readback for either value
            Assert.Contains("no matching loopback session", warning.Detail); // Detail semantics unchanged
            Assert.False(events.Any(e => e.State == VolumeMapState.Mapped));

            src.Add("dev", "s1", 1.0f, gain: 0f);
            await WaitUntilAsync(
                () => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f && Math.Abs(src.Gain("dev") - 8.5f) < 0.01f,
                label: "volume and gain applied after the session appears");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped),
                label: "Mapped event after recovery");
            var mapped = events.First(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped);
            Assert.Near(0.25f, mapped.AppliedVolume!.Value, 0.001f);
            Assert.Near(8.5f, mapped.AppliedGainDb!.Value, 0.01f);
        });

        t.Add("volume.session-recreation-reapplies-gain", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f);
            using var svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 8.5f) });
            await WaitUntilAsync(
                () => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f && Math.Abs(src.Gain("dev") - 8.5f) < 0.01f,
                label: "initial volume and gain applied");
            await WaitUntilAsync(
                () => events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped) == 1,
                label: "first Mapped event");

            src.ReplaceSession("dev", "s2", 0.9f, gain: 0f); // new session key, endpoint gain reset
            await WaitUntilAsync(
                () => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f && Math.Abs(src.Gain("dev") - 8.5f) < 0.01f,
                label: "volume and gain reapplied after the session key changed");
            await WaitUntilAsync(
                () => events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped) >= 2,
                label: "second Mapped event");
            var mapped = events.Where(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped).ToList();
            Assert.Equal(2, mapped.Count);
            Assert.Near(0.25f, mapped[^1].AppliedVolume!.Value, 0.001f);
            Assert.Near(8.5f, mapped[^1].AppliedGainDb!.Value, 0.01f);
        });

        t.Add("volume.removed-device-stops-gain-writes", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f);
            using IDeviceVolumeService svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 8.5f) });
            await WaitUntilAsync(
                () => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f && Math.Abs(src.Gain("dev") - 8.5f) < 0.01f,
                label: "initial volume and gain applied");
            await WaitUntilAsync(
                () => events.Count(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped) == 1,
                label: "Mapped event");

            svc.RemoveDevice("dev");
            src.SetExternalVolume("dev", 0.9f);
            src.SetExternalGain("dev", 3.0f);
            await Task.Delay(120);
            Assert.Equal(1, events.Count); // removing emits nothing and stops further events
            Assert.Near(0.9f, src.Volume("dev"), 0.001f); // no volume write after removal
            Assert.Near(3.0f, src.Gain("dev"), 0.01f); // no gain write after removal
        });

        t.Add("volume.target-zero-gain-resets-preexisting-endpoint", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f, gain: 12f); // a pre-existing endpoint gain
            using var svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            // A 0 dB target is applied explicitly, resetting a pre-existing endpoint gain (default 0 dB behaviour).
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 0f) });

            await WaitUntilAsync(
                () => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f && Math.Abs(src.Gain("dev")) < 0.01f,
                label: "volume applied and gain reset to 0 dB");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped),
                label: "Mapped event");
            var mapped = events.First(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped);
            Assert.Near(0.25f, mapped.AppliedVolume!.Value, 0.001f);
            Assert.Near(0f, mapped.AppliedGainDb!.Value, 0.01f);
        });

        t.Add("volume.set-desired-gain-ignores-inactive", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("a", "sa", 1.0f);
            src.Add("b", "sb", 1.0f, gain: 7f);
            using var svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["a"] = new(0.25f, 8.5f) });
            await WaitUntilAsync(
                () => Math.Abs(src.Gain("a") - 8.5f) < 0.01f,
                label: "active device gain applied");

            svc.SetDesiredGain("b", 12f); // b is not active: must be ignored
            await Task.Delay(80);
            Assert.Near(7f, src.Gain("b"), 0.01f); // untouched
            Assert.Near(1.0f, src.Volume("b"), 0.001f);
            Assert.SequenceEqual(new[] { "a" }, src.LastRequestedDeviceIds);
            Assert.False(events.Any(e => e.DeviceId == "b"));
        });

        t.Add("volume.independent-device-gains", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("a", "sa", 1.0f);
            src.Add("b", "sb", 1.0f);
            using var svc = new DeviceVolumeService(src, FastOptions);
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget>
            {
                ["a"] = new(0.2f, 8.5f),
                ["b"] = new(0.7f, 12f),
            });

            await WaitUntilAsync(
                () => Math.Abs(src.Volume("a") - 0.2f) < 0.001f && Math.Abs(src.Gain("a") - 8.5f) < 0.01f
                    && Math.Abs(src.Volume("b") - 0.7f) < 0.001f && Math.Abs(src.Gain("b") - 12f) < 0.01f,
                label: "both devices' volume and gain applied");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "a" && e.State == VolumeMapState.Mapped)
                    && events.Any(e => e.DeviceId == "b" && e.State == VolumeMapState.Mapped),
                label: "Mapped events for both devices");

            svc.SetDesiredGain("a", 24f);
            await WaitUntilAsync(
                () => Math.Abs(src.Gain("a") - 24f) < 0.01f,
                label: "device a gain updated");
            await Task.Delay(80);

            // b keeps its own gain and is not rewritten because its targets did not change.
            Assert.Near(12f, src.Gain("b"), 0.01f);
            Assert.Near(0.7f, src.Volume("b"), 0.001f);
            Assert.Equal(1, events.Count(e => e.DeviceId == "b" && e.State == VolumeMapState.Mapped));
        });

        t.Add("volume.gain-target-normalized", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f);
            using var svc = new DeviceVolumeService(src, FastOptions);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 99f) });
            await WaitUntilAsync(
                () => Math.Abs(src.Gain("dev") - 24f) < 0.01f,
                label: "out-of-range gain clamped to 24 dB");

            svc.SetDesiredGain("dev", 7.3f);
            await WaitUntilAsync(
                () => Math.Abs(src.Gain("dev") - 7.5f) < 0.01f,
                label: "SetDesiredGain rounds to the nearest 0.5 dB");

            svc.SetDesiredGain("dev", -5f);
            await WaitUntilAsync(
                () => Math.Abs(src.Gain("dev")) < 0.01f,
                label: "negative gain clamped to 0 dB");

            svc.SetDesiredGain("dev", float.NaN);
            await Task.Delay(60);
            Assert.Near(0f, src.Gain("dev"), 0.01f);
        });

        t.Add("volume.gain-readback-failure-falls-back-to-target", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f);
            src.FailGainReads("dev");
            var logs = new List<string>();
            using var svc = new DeviceVolumeService(src, FastOptions, message =>
            {
                lock (logs)
                {
                    logs.Add(message);
                }
            });
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 8.5f) });

            await WaitUntilAsync(
                () => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f && Math.Abs(src.Gain("dev") - 8.5f) < 0.01f,
                label: "volume and gain written");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped),
                label: "Mapped event even though gain readback failed");
            var mapped = events.First(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped);
            Assert.Near(0.25f, mapped.AppliedVolume!.Value, 0.001f);
            Assert.Near(8.5f, mapped.AppliedGainDb!.Value, 0.01f); // target fallback
            lock (logs)
            {
                Assert.True(logs.Any(message => message.Contains("gain readback failed", StringComparison.Ordinal)));
            }
        });

        t.Add("volume.one-good-binding-accepts-both", async () =>
        {
            var src = new FakeAudioSessionSource();
            src.Add("dev", "s1", 1.0f);
            src.AddBrokenBindingFirst("dev"); // the first loopback binding cannot be written
            var logs = new List<string>();
            using var svc = new DeviceVolumeService(src, FastOptions, message =>
            {
                lock (logs)
                {
                    logs.Add(message);
                }
            });
            var events = new ConcurrentQueue<DeviceVolumeEvent>();
            svc.Changed += e => events.Enqueue(e);
            svc.Start();
            svc.SetActiveDevices(new Dictionary<string, DeviceAudioTarget> { ["dev"] = new(0.25f, 8.5f) });

            await WaitUntilAsync(
                () => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f && Math.Abs(src.Gain("dev") - 8.5f) < 0.01f,
                label: "volume and gain applied through the working binding");
            await WaitUntilAsync(
                () => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped),
                label: "Mapped event from the working binding");
            var mapped = events.First(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped);
            Assert.Near(0.25f, mapped.AppliedVolume!.Value, 0.001f); // readback from the working binding
            Assert.Near(8.5f, mapped.AppliedGainDb!.Value, 0.01f); // not the broken binding's -96 dB
            lock (logs)
            {
                Assert.True(logs.Any(message => message.Contains("gain write failed", StringComparison.Ordinal)));
            }

            await WaitUntilAsync(
                () => src.BindingDisposeCount >= 2,
                label: "both bindings disposed at the end of the round");
        });
    }
}
