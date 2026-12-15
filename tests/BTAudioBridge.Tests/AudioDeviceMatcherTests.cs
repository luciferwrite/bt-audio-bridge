using BTAudioBridge.Core.Audio;

namespace BTAudioBridge.Tests;

public static class AudioDeviceMatcherTests
{
    public static void Register(TestRunner t)
    {
        t.Add("matcher.real-redmi-topology", () =>
            Assert.True(AudioDeviceMatcher.EndsWithDeviceId(TestIds.ConnectedToDeviceId, TestIds.SinkDeviceId)));

        t.Add("matcher.rejects-prefix-or-other-device", () =>
        {
            Assert.False(AudioDeviceMatcher.EndsWithDeviceId(null, TestIds.SinkDeviceId));
            Assert.False(AudioDeviceMatcher.EndsWithDeviceId(TestIds.ConnectedToDeviceId, null));
            Assert.False(AudioDeviceMatcher.EndsWithDeviceId(TestIds.ConnectedToDeviceId, ""));
            Assert.False(AudioDeviceMatcher.EndsWithDeviceId("{2}.\\?\\bth\\other\\SNK", TestIds.SinkDeviceId));
            Assert.False(AudioDeviceMatcher.EndsWithDeviceId("short", TestIds.SinkDeviceId));
        });
    }
}
