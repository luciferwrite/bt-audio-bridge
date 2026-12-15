using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTAudioBridge.Core.Settings;

namespace BTAudioBridge.Tests;

public static class SettingsTests
{
    public static void Register(TestRunner t)
    {
        t.Add("settings.defaults", () =>
        {
            var s = new AppSettings();
            Assert.True(s.StartWithWindows);
            Assert.True(s.IsAutoConnectEnabled("redmi"));
            Assert.Near(1f, s.GetVolume("redmi"), 0.0001f);
        });

        t.Add("settings.normalize-null-and-clamp", () =>
        {
            var s = new AppSettings { AutoConnectDisabledIds = null!, Volumes = null! };
            s.Normalize();
            Assert.NotNull(s.AutoConnectDisabledIds);
            Assert.NotNull(s.Volumes);
            s.Volumes["nan"] = float.NaN;
            s.Volumes["high"] = 2.5f;
            s.Volumes["low"] = -1f;
            s.Normalize();
            Assert.Near(1f, s.GetVolume("nan"), 0.0001f);
            Assert.Near(1f, s.GetVolume("high"), 0.0001f);
            Assert.Near(0f, s.GetVolume("low"), 0.0001f);
        });

        t.Add("settings.auto-toggle", () =>
        {
            var s = new AppSettings();
            s.SetAutoConnectEnabled("redmi", false);
            s.SetAutoConnectEnabled("redmi", false);
            Assert.SequenceEqual(new[] { "redmi" }, s.AutoConnectDisabledIds);
            Assert.False(s.IsAutoConnectEnabled("redmi"));
            s.SetAutoConnectEnabled("redmi", true);
            Assert.Equal(0, s.AutoConnectDisabledIds.Count);
        });

        t.Add("settings.store-roundtrip", () =>
        {
            using var dir = new TestTempDir();
            var store = new JsonSettingsStore(dir.Path);
            store.Current.SetAutoConnectEnabled("redmi", false);
            store.Current.SetVolume("redmi", 0.4f);
            store.Save();
            Assert.False(File.Exists(store.FilePath + ".tmp"));
            var reloaded = new JsonSettingsStore(dir.Path).Current;
            Assert.False(reloaded.IsAutoConnectEnabled("redmi"));
            Assert.Near(0.4f, reloaded.GetVolume("redmi"), 0.0001f);
        });

        t.Add("settings.gains-default-and-set", () =>
        {
            var s = new AppSettings();
            Assert.Equal(0d, s.GetGain("redmi")); // Missing device id means 0 dB.
            Assert.Equal(0, s.Gains.Count);

            s.SetGain("redmi", 8.3d);
            Assert.Equal(8.5d, s.GetGain("redmi"));
            Assert.Equal(8.5d, s.Gains["redmi"]);

            s.SetGain("redmi", 8.5d);
            Assert.Equal(8.5d, s.GetGain("redmi"));

            s.SetGain("high", 24.7d);
            Assert.Equal(24d, s.GetGain("high"));

            s.SetGain("low", -1d);
            Assert.Equal(0d, s.GetGain("low"));

            s.SetGain("nan", double.NaN);
            Assert.Equal(0d, s.GetGain("nan"));

            s.SetGain("infinity", double.PositiveInfinity);
            Assert.Equal(0d, s.GetGain("infinity"));

            Assert.Equal(0d, s.GetGain("unknown"));
        });

        t.Add("settings.normalize-gains", () =>
        {
            var s = new AppSettings { Gains = null! };
            s.Normalize();
            Assert.NotNull(s.Gains);
            Assert.Equal(0, s.Gains.Count);

            s.Gains["nan"] = double.NaN;
            s.Gains["infinity"] = double.NegativeInfinity;
            s.Gains["high"] = 99d;
            s.Gains["low"] = -5d;
            s.Gains["round"] = 7.3d;
            s.Normalize();

            Assert.Equal(0d, s.Gains["nan"]);
            Assert.Equal(0d, s.Gains["infinity"]);
            Assert.Equal(24d, s.Gains["high"]);
            Assert.Equal(0d, s.Gains["low"]);
            Assert.Equal(7.5d, s.Gains["round"]);
            Assert.Equal(7.5d, s.GetGain("round"));
        });

        t.Add("settings.store-gains-roundtrip", () =>
        {
            using var dir = new TestTempDir();
            var store = new JsonSettingsStore(dir.Path);
            store.Current.SetGain("redmi", 8.3d);
            store.Save();

            var json = File.ReadAllText(store.FilePath);
            Assert.Contains("\"gains\"", json);
            Assert.Contains("\"schemaVersion\": 1", json); // schemaVersion stays 1

            var reloaded = new JsonSettingsStore(dir.Path);
            Assert.Equal(8.5d, reloaded.Current.GetGain("redmi"));
            Assert.Equal(1, reloaded.Current.SchemaVersion);
        });

        t.Add("settings.store-legacy-without-gains-loads", () =>
        {
            using var dir = new TestTempDir();
            var logs = new List<string>();
            var store = new JsonSettingsStore(dir.Path);
            File.WriteAllText(
                store.FilePath,
                "{\"schemaVersion\":1,\"startWithWindows\":true,\"autoConnectDisabledIds\":[],"
                + "\"volumes\":{\"redmi\":0.4}}");

            var reloaded = new JsonSettingsStore(dir.Path, logs.Add);
            Assert.Equal(0, logs.Count);
            Assert.Equal(1, reloaded.Current.SchemaVersion);
            Assert.NotNull(reloaded.Current.Gains);
            Assert.Equal(0, reloaded.Current.Gains.Count);
            Assert.Equal(0d, reloaded.Current.GetGain("redmi"));
            Assert.Near(0.4f, reloaded.Current.GetVolume("redmi"), 0.0001f);
        });

        t.Add("settings.store-null-gains-normalized", () =>
        {
            using var dir = new TestTempDir();
            var store = new JsonSettingsStore(dir.Path);
            File.WriteAllText(
                store.FilePath,
                "{\"schemaVersion\":1,\"startWithWindows\":true,\"autoConnectDisabledIds\":[],"
                + "\"volumes\":{},\"gains\":null}");

            var reloaded = new JsonSettingsStore(dir.Path);
            Assert.NotNull(reloaded.Current.Gains);
            Assert.Equal(0, reloaded.Current.Gains.Count);
            Assert.Equal(0d, reloaded.Current.GetGain("redmi"));
        });

        t.Add("settings.load-normalizes-gains", () =>
        {
            using var dir = new TestTempDir();
            var store = new JsonSettingsStore(dir.Path);
            File.WriteAllText(
                store.FilePath,
                "{\"schemaVersion\":1,\"gains\":{\"redmi\":24.7,\"low\":-3,\"step\":7.3}}");

            var reloaded = new JsonSettingsStore(dir.Path).Current;
            Assert.Equal(24d, reloaded.GetGain("redmi"));
            Assert.Equal(0d, reloaded.GetGain("low"));
            Assert.Equal(7.5d, reloaded.GetGain("step"));
        });

        t.Add("settings.store-corrupt-falls-back", () =>
        {
            using var dir = new TestTempDir();
            var store = new JsonSettingsStore(dir.Path);
            File.WriteAllText(store.FilePath, "{ not json");
            var reloaded = new JsonSettingsStore(dir.Path);
            Assert.True(reloaded.Current.StartWithWindows);
            Assert.True(reloaded.Current.IsAutoConnectEnabled("redmi"));
        });

        t.Add("settings.store-explicit-null-normalized", () =>
        {
            using var dir = new TestTempDir();
            var store = new JsonSettingsStore(dir.Path);
            File.WriteAllText(store.FilePath,
                "{\"autoConnectDisabledIds\":null,\"volumes\":null,\"startWithWindows\":true}");
            var reloaded = new JsonSettingsStore(dir.Path).Current;
            Assert.NotNull(reloaded.AutoConnectDisabledIds);
            Assert.NotNull(reloaded.Volumes);
        });

        t.Add("settings.save-failure-is-swallowed-and-logged", () =>
        {
            using var dir = new TestTempDir();
            var logs = new List<string>();
            var store = new JsonSettingsStore(dir.Path, logs.Add);
            store.Current.SetVolume("redmi", 0.25f);
            store.Save();
            var priorContent = File.ReadAllText(store.FilePath);

            store.Current.SetVolume("redmi", 0.75f);
            {
                using var lockHandle = new FileStream(
                    store.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                store.Save(); // The locked target makes the atomic move fail; Save must not throw.
            }

            Assert.Equal(1, logs.Count);
            Assert.Contains("Settings save failed", logs[0]);
            Assert.Contains(store.FilePath, logs[0]);
            Assert.False(File.Exists(store.FilePath + ".tmp"));
            Assert.Equal(priorContent, File.ReadAllText(store.FilePath));
            Assert.Near(0.75f, store.Current.GetVolume("redmi"), 0.0001f);
        });

        t.Add("settings.load-failure-is-logged", () =>
        {
            using var dir = new TestTempDir();
            var missingLogs = new List<string>();
            var missing = new JsonSettingsStore(dir.Path, missingLogs.Add);
            Assert.True(missing.Current.StartWithWindows);
            Assert.Equal(0, missingLogs.Count); // A missing file is normal, not a failure.

            File.WriteAllText(missing.FilePath, "{ not json");
            var corruptLogs = new List<string>();
            var reloaded = new JsonSettingsStore(dir.Path, corruptLogs.Add);
            Assert.True(reloaded.Current.StartWithWindows);
            Assert.Equal(1, corruptLogs.Count);
            Assert.Contains("Settings load failed", corruptLogs[0]);
            Assert.Contains(reloaded.FilePath, corruptLogs[0]);

            File.WriteAllText(missing.FilePath, "null");
            var nullLogs = new List<string>();
            var fromNull = new JsonSettingsStore(dir.Path, nullLogs.Add);
            Assert.True(fromNull.Current.StartWithWindows);
            Assert.Equal(1, nullLogs.Count);
            Assert.Contains("Settings load failed", nullLogs[0]);

            File.WriteAllText(missing.FilePath, "[]");
            var throwing = new JsonSettingsStore(
                dir.Path, _ => throw new InvalidOperationException("logger failed"));
            Assert.True(throwing.Current.StartWithWindows);
        });

        t.Add("settings.concurrent-saves-do-not-corrupt", async () =>
        {
            using var dir = new TestTempDir();
            var logs = new List<string>();
            var store = new JsonSettingsStore(dir.Path, message =>
            {
                lock (logs)
                {
                    logs.Add(message);
                }
            });
            store.Current.SetAutoConnectEnabled("redmi", false);
            store.Current.SetVolume("redmi", 0.4f);
            store.Save();

            const int workers = 8;
            const int iterations = 25;
            using var start = new Barrier(workers);
            var tasks = Enumerable.Range(0, workers)
                .Select(_ => Task.Factory.StartNew(
                    () =>
                    {
                        if (!start.SignalAndWait(TimeSpan.FromSeconds(15)))
                        {
                            throw new AssertException("Concurrent save workers did not start in time.");
                        }

                        for (var i = 0; i < iterations; i++)
                        {
                            store.Save();
                        }
                    },
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default))
                .ToArray();

            await Task.WhenAll(tasks);

            Assert.Equal(0, logs.Count);
            Assert.False(File.Exists(store.FilePath + ".tmp"));
            var reloaded = new JsonSettingsStore(dir.Path).Current;
            Assert.False(reloaded.IsAutoConnectEnabled("redmi"));
            Assert.Near(0.4f, reloaded.GetVolume("redmi"), 0.0001f);
        });
    }
}
