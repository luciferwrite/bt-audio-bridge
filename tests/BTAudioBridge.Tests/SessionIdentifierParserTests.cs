using System;
using BTAudioBridge.Core.Audio;

namespace BTAudioBridge.Tests;

public static class SessionIdentifierParserTests
{
    public static void Register(TestRunner t)
    {
        t.Add("parser.real-session", () =>
        {
            Assert.True(SessionIdentifierParser.TryGetCaptureEndpointGuid(TestIds.RedmiSessionId, out var guid));
            Assert.Equal(Guid.Parse(TestIds.RedmiSessionGuid), guid);
        });

        t.Add("parser.rejects-unsafe-and-malformed", () =>
        {
            foreach (var bad in new[] { null, "", TestIds.ZeroGuidSessionId,
                @"...\steam.exe%b{00000000-0000-0000-0000-000000000000}",
                @"...%b{not-a-guid}", @"...%b{E228A2CE-ACE3-40ED-8D95-2496C94E9B6F}extra" })
                Assert.False(SessionIdentifierParser.TryGetCaptureEndpointGuid(bad, out _), bad ?? "<null>");
        });

        t.Add("parser.build-capture-endpoint-id", () =>
        {
            var guid = Guid.Parse(TestIds.RedmiSessionGuid);
            Assert.Equal("{0.0.1.00000000}.{e228a2ce-ace3-40ed-8d95-2496c94e9b6f}",
                SessionIdentifierParser.BuildCaptureEndpointId(guid));
        });
    }
}
