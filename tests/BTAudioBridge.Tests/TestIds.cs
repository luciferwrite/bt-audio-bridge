namespace BTAudioBridge.Tests;

/// <summary>Real device and session identifiers captured by the 2026-12-15 hardware probe.</summary>
public static class TestIds
{
    public const string SinkDeviceId =
        @"\\?\BTHENUM#{0000110a-0000-1000-8000-00805f9b34fb}_VID&0001038f_PID&1200#8&578398b&0&FC4345AB478F_C00000000#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\SNK";
    public const string ConnectedToDeviceId =
        @"{2}.\\?\bthenum#{0000110a-0000-1000-8000-00805f9b34fb}_vid&0001038f_pid&1200#8&578398b&0&fc4345ab478f_c00000000#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\snk";
    public const string RedmiSessionId =
        @"{0.0.0.00000000}.{d4506d77-9210-4fc4-b9b7-74b1c586991b}|\Device\HarddiskVolume7\Windows\System32\svchost.exe%b{E228A2CE-ACE3-40ED-8D95-2496C94E9B6F}";
    public const string RedmiSessionGuid = "E228A2CE-ACE3-40ED-8D95-2496C94E9B6F";
    public const string ZeroGuidSessionId = @"...%b{00000000-0000-0000-0000-000000000000}";
}
