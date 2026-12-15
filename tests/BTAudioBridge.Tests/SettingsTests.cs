using System.IO;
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
    }
}
