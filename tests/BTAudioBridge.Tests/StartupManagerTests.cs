using System;
using BTAudioBridge.Core.Startup;
using BTAudioBridge.Tests.Fakes;

namespace BTAudioBridge.Tests;

public static class StartupManagerTests
{
    private const string Cmd = "\"C:\\Apps\\BTAudioBridge.exe\" --minimized";

    public static void Register(TestRunner t)
    {
        t.Add("startup.first-run-enables", () =>
        {
            var reg = new FakeRegistryStore();
            var m = new StartupManager(reg, Cmd);
            Assert.True(m.Reconcile(true));
            Assert.Equal(Cmd, reg.GetValue(StartupManager.RunKeyPath, StartupManager.ValueName));
        });

        t.Add("startup.approved-enabled-is-on", () =>
        {
            var reg = new FakeRegistryStore();
            reg.SetValue(StartupManager.RunKeyPath, StartupManager.ValueName, Cmd);
            reg.SetValue(StartupManager.ApprovedKeyPath, StartupManager.ValueName, Bytes(0x02));
            var m = new StartupManager(reg, Cmd);
            Assert.True(m.IsEnabled());
            Assert.True(m.Reconcile(true));
        });

        t.Add("startup.task-manager-disabled-is-respected", () =>
        {
            var reg = new FakeRegistryStore();
            reg.SetValue(StartupManager.RunKeyPath, StartupManager.ValueName, Cmd);
            reg.SetValue(StartupManager.ApprovedKeyPath, StartupManager.ValueName, Bytes(0x03));
            var m = new StartupManager(reg, Cmd);
            Assert.False(m.IsEnabled());
            Assert.False(m.Reconcile(true));
            Assert.Equal(Cmd, reg.GetValue(StartupManager.RunKeyPath, StartupManager.ValueName)); // 不删用户 Run，也不重写
            Assert.False(m.Reconcile(false));
            Assert.Equal(Cmd, reg.GetValue(StartupManager.RunKeyPath, StartupManager.ValueName)); // desired=false 也不清理被系统禁用的 Run
        });

        t.Add("startup.repairs-stale-command", () =>
        {
            var reg = new FakeRegistryStore();
            reg.SetValue(StartupManager.RunKeyPath, StartupManager.ValueName, "\"C:\\Old\\Old.exe\" --minimized");
            var m = new StartupManager(reg, Cmd);
            Assert.True(m.Reconcile(true));
            Assert.Equal(Cmd, reg.GetValue(StartupManager.RunKeyPath, StartupManager.ValueName));
        });

        t.Add("startup.external-enable-is-synced-on", () =>
        {
            var reg = new FakeRegistryStore();
            reg.SetValue(StartupManager.RunKeyPath, StartupManager.ValueName, Cmd);
            var m = new StartupManager(reg, Cmd);
            Assert.True(m.Reconcile(false)); // Run 有效且与当前 exe 一致，说明实际是开的
        });

        t.Add("startup.stale-run-removed-when-desired-off", () =>
        {
            var reg = new FakeRegistryStore();
            reg.SetValue(StartupManager.RunKeyPath, StartupManager.ValueName, "\"C:\\Old\\Old.exe\"");
            var m = new StartupManager(reg, Cmd);
            Assert.False(m.Reconcile(false));
            Assert.Null(reg.GetValue(StartupManager.RunKeyPath, StartupManager.ValueName));
        });

        t.Add("startup.set-enabled-clears-approved", () =>
        {
            var reg = new FakeRegistryStore();
            reg.SetValue(StartupManager.ApprovedKeyPath, StartupManager.ValueName, Bytes(0x03));
            var m = new StartupManager(reg, Cmd);
            Assert.True(m.SetEnabled(true));
            Assert.Equal(Cmd, reg.GetValue(StartupManager.RunKeyPath, StartupManager.ValueName));
            Assert.Null(reg.GetValue(StartupManager.ApprovedKeyPath, StartupManager.ValueName));
            Assert.False(m.SetEnabled(false));
            Assert.Null(reg.GetValue(StartupManager.RunKeyPath, StartupManager.ValueName));
        });
    }

    private static byte[] Bytes(byte first) => new byte[] { first, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
}
