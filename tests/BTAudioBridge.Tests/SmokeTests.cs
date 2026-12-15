using BTAudioBridge.Core.Models;

namespace BTAudioBridge.Tests;

public static class SmokeTests
{
    public static void Register(TestRunner t)
    {
        t.Add("smoke.runner", () =>
        {
            Assert.Equal(1, 1);
            Assert.Throws<AssertException>(() => Assert.Equal(1, 2));
            Assert.True(DeviceStatus.Connected != DeviceStatus.Disconnected);
            var change = new ConnectionStateChange("dev", true, DeviceStatus.Connected, null);
            Assert.Equal("dev", change.DeviceId);
        });
    }
}
