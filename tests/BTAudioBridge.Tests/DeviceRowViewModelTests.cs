using System;
using System.Collections.Generic;
using BTAudioBridge.Core.Devices;
using BTAudioBridge.Core.Models;

namespace BTAudioBridge.Tests;

public static class DeviceRowViewModelTests
{
    public static void Register(TestRunner t)
    {
        // Verbatim from the Task 8 brief.
        t.Add("viewmodel.status-and-actions", () =>
        {
            var row = new DeviceRowViewModel("id", "Phone", autoConnect: true, volumePercent: 100);
            row.ApplyStatus(DeviceStatus.Connected);
            Assert.True(row.IsConnected);
            Assert.Equal("断开", row.PrimaryActionText);
            Assert.True(row.CanReconnect);
            row.ApplyStatus(DeviceStatus.Connecting);
            Assert.True(row.IsBusy);
            Assert.False(row.CanUsePrimaryAction);
            row.ApplyStatus(DeviceStatus.ManualDisconnected);
            Assert.Equal("连接", row.PrimaryActionText);
            Assert.Contains("不会自动重连", row.StatusText);
            Assert.False(row.IsConnected);
            row.SetVolumePercent(150);
            Assert.Equal(100, row.VolumePercent);
            row.SetVolumePercent(-5);
            Assert.Equal(0, row.VolumePercent);
        });

        t.Add("viewmodel.status-texts-and-buttons", () =>
        {
            var cases = new (DeviceStatus Status, string Text, string Action, bool Connected, bool Busy, bool CanReconnect, bool CanUseAction)[]
            {
                (DeviceStatus.Connected, "已连接 · 独立音量", "断开", true, false, true, true),
                (DeviceStatus.Connecting, "正在连接…", "连接中…", false, true, false, false),
                (DeviceStatus.Reconnecting, "正在重新连接…", "连接中…", false, true, false, false),
                (DeviceStatus.BluetoothNotConnected, "手机蓝牙未连接 · 正在尝试连接", "连接", false, false, false, true),
                (DeviceStatus.Waiting, "等待手机…（后台自动重试）", "连接", false, false, false, true),
                (DeviceStatus.ManualDisconnected, "已手动断开 · 本次运行不会自动重连", "连接", false, false, false, true),
                (DeviceStatus.Disconnected, "未连接", "连接", false, false, false, true),
                (DeviceStatus.Unsupported, "此设备不支持音频接收", "不可用", false, false, false, false),
                (DeviceStatus.ConnectFailed, "连接失败", "重试", false, false, false, true),
                (DeviceStatus.DisconnectFailed, "断开失败", "断开", true, false, true, true),
                (DeviceStatus.ReconnectFailed, "重新连接失败", "连接", false, false, false, true),
                (DeviceStatus.Removed, "设备已移除", "连接", false, false, false, true),
            };

            foreach (var c in cases)
            {
                var row = new DeviceRowViewModel("id", "Phone", autoConnect: true, volumePercent: 50);
                row.ApplyStatus(c.Status);
                Assert.Equal(c.Status, row.Status, $"Status for {c.Status}");
                Assert.Equal(c.Text, row.StatusText, $"StatusText for {c.Status}");
                Assert.Equal(c.Action, row.PrimaryActionText, $"PrimaryActionText for {c.Status}");
                Assert.Equal(c.Connected, row.IsConnected, $"IsConnected for {c.Status}");
                Assert.Equal(c.Busy, row.IsBusy, $"IsBusy for {c.Status}");
                Assert.Equal(c.CanReconnect, row.CanReconnect, $"CanReconnect for {c.Status}");
                Assert.Equal(c.CanUseAction, row.CanUsePrimaryAction, $"CanUsePrimaryAction for {c.Status}");
                Assert.Null(row.Detail, $"Detail for {c.Status}");
            }

            // Failure statuses prefer the event detail; clearing the detail falls back to the default text.
            var failed = new DeviceRowViewModel("id", "Phone", autoConnect: true, volumePercent: 100);
            failed.ApplyStatus(DeviceStatus.ConnectFailed, "设备未在超时时间内响应。");
            Assert.Equal("设备未在超时时间内响应。", failed.Detail);
            Assert.Equal("设备未在超时时间内响应。", failed.StatusText);
            Assert.Equal("重试", failed.PrimaryActionText);
            failed.ApplyStatus(DeviceStatus.ConnectFailed);
            Assert.Null(failed.Detail);
            Assert.Equal("连接失败", failed.StatusText);
            failed.ApplyStatus(DeviceStatus.DisconnectFailed, "断开失败：连接可能仍在");
            Assert.Equal("断开失败：连接可能仍在", failed.StatusText);
            Assert.True(failed.IsConnected);
            Assert.Equal("断开", failed.PrimaryActionText);
            failed.ApplyStatus(DeviceStatus.ManualDisconnected);
            Assert.Null(failed.Detail);
            Assert.Contains("不会自动重连", failed.StatusText);
            failed.ApplyStatus(DeviceStatus.Unsupported);
            Assert.Equal("此设备不支持音频接收", failed.StatusText);
            Assert.Equal("不可用", failed.PrimaryActionText);
            Assert.False(failed.CanUsePrimaryAction);
        });

        t.Add("viewmodel.notifications", () =>
        {
            var row = new DeviceRowViewModel("id", "Phone", autoConnect: true, volumePercent: 60);
            var changes = new List<string?>();
            row.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

            row.ApplyStatus(DeviceStatus.Connected);
            foreach (var expected in new[]
            {
                nameof(DeviceRowViewModel.Status),
                nameof(DeviceRowViewModel.StatusText),
                nameof(DeviceRowViewModel.PrimaryActionText),
                nameof(DeviceRowViewModel.IsConnected),
                nameof(DeviceRowViewModel.IsBusy),
                nameof(DeviceRowViewModel.CanReconnect),
                nameof(DeviceRowViewModel.CanUsePrimaryAction),
            })
            {
                Assert.Contains(expected, changes, $"notification for {expected}");
            }

            changes.Clear();
            row.ApplyStatus(DeviceStatus.ConnectFailed, "超时");
            Assert.Contains(nameof(DeviceRowViewModel.Detail), changes, "Detail notification");
            Assert.Contains(nameof(DeviceRowViewModel.StatusText), changes, "StatusText notification");
            Assert.Contains(nameof(DeviceRowViewModel.PrimaryActionText), changes, "PrimaryActionText notification");

            changes.Clear();
            row.SetAutoConnect(false);
            Assert.SequenceEqual(new[] { nameof(DeviceRowViewModel.AutoConnect) }, changes);

            changes.Clear();
            row.SetVolumeWarning(true);
            Assert.SequenceEqual(new[] { nameof(DeviceRowViewModel.IsVolumeWarning) }, changes);

            changes.Clear();
            row.SetGainDb(8.3);
            Assert.SequenceEqual(new[] { nameof(DeviceRowViewModel.GainDb) }, changes);

            changes.Clear();
            row.SetVolumePercent(20);
            Assert.SequenceEqual(new[] { nameof(DeviceRowViewModel.VolumePercent) }, changes);

            // No-op setters do not raise change notifications.
            changes.Clear();
            row.SetVolumePercent(20);
            row.SetAutoConnect(false);
            row.SetVolumeWarning(true);
            row.SetGainDb(8.5); // already normalized to 8.5 above
            Assert.Equal(0, changes.Count);
        });

        t.Add("viewmodel.auto-and-volume", () =>
        {
            var row = new DeviceRowViewModel("id", "Phone", autoConnect: true, volumePercent: 100);
            Assert.Equal("id", row.Id);
            Assert.Equal("Phone", row.Name);
            Assert.True(row.AutoConnect);
            Assert.Equal(100, row.VolumePercent);
            Assert.False(row.IsVolumeWarning);
            Assert.Equal(DeviceStatus.Disconnected, row.Status);
            Assert.Null(row.Detail);
            Assert.Equal("连接", row.PrimaryActionText);

            row.SetAutoConnect(false);
            Assert.False(row.AutoConnect);
            row.SetAutoConnect(true);
            Assert.True(row.AutoConnect);

            row.SetVolumePercent(150);
            Assert.Equal(100, row.VolumePercent);
            row.SetVolumePercent(-5);
            Assert.Equal(0, row.VolumePercent);
            row.SetVolumePercent(37);
            Assert.Equal(37, row.VolumePercent);

            Assert.Equal(100, new DeviceRowViewModel("id", "Phone", autoConnect: false, volumePercent: 250).VolumePercent);
            Assert.Equal(0, new DeviceRowViewModel("id", "Phone", autoConnect: false, volumePercent: -10).VolumePercent);

            row.SetVolumeWarning(true);
            Assert.True(row.IsVolumeWarning);
            row.SetVolumeWarning(false);
            Assert.False(row.IsVolumeWarning);
            Assert.Equal(0d, row.GainDb);
        });

        t.Add("viewmodel.gain", () =>
        {
            var row = new DeviceRowViewModel("id", "Phone", autoConnect: true, volumePercent: 60);
            Assert.Equal(0d, row.GainDb);
            var changes = new List<string?>();
            row.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

            row.SetGainDb(7.3);
            Assert.Equal(7.5d, row.GainDb);
            Assert.SequenceEqual(new[] { nameof(DeviceRowViewModel.GainDb) }, changes);

            // Re-setting the same normalized value raises no notification.
            changes.Clear();
            row.SetGainDb(7.5);
            row.SetGainDb(7.6);
            Assert.Equal(0, changes.Count, "no notification when the normalized gain is unchanged");
            Assert.Equal(7.5d, row.GainDb);

            row.SetGainDb(24.7);
            Assert.Equal(24d, row.GainDb);
            row.SetGainDb(-1);
            Assert.Equal(0d, row.GainDb);
            row.SetGainDb(double.NaN);
            Assert.Equal(0d, row.GainDb);
            row.SetGainDb(double.PositiveInfinity);
            Assert.Equal(0d, row.GainDb);
            row.SetGainDb(0.25); // midpoint rounds away from zero
            Assert.Equal(0.5d, row.GainDb);
            row.SetGainDb(24);
            Assert.Equal(24d, row.GainDb);

            // Constructor normalizes the initial gain; the default is 0 dB.
            Assert.Equal(12.5d, new DeviceRowViewModel("id", "Phone", autoConnect: false, volumePercent: 50, gainDb: 12.5).GainDb);
            Assert.Equal(8.5d, new DeviceRowViewModel("id", "Phone", autoConnect: false, volumePercent: 50, gainDb: 8.3).GainDb);
            Assert.Equal(24d, new DeviceRowViewModel("id", "Phone", autoConnect: false, volumePercent: 50, gainDb: 99).GainDb);
            Assert.Equal(0d, new DeviceRowViewModel("id", "Phone", autoConnect: false, volumePercent: 50, gainDb: -3).GainDb);
            Assert.Equal(0d, new DeviceRowViewModel("id", "Phone", autoConnect: false, volumePercent: 50, gainDb: double.NaN).GainDb);
        });
    }
}
