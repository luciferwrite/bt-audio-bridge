using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BTAudioBridge.Tests;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        var runner = new TestRunner();
        SmokeTests.Register(runner);
        SettingsTests.Register(runner);
        AudioGainTests.Register(runner);
        StartupManagerTests.Register(runner);
        SessionIdentifierParserTests.Register(runner);
        AudioDeviceMatcherTests.Register(runner);
        DeviceVolumeServiceTests.Register(runner);
        LoggingTests.Register(runner);
        DeviceRowViewModelTests.Register(runner);
        DeviceCoordinatorTests.Register(runner);
        return await runner.RunAsync(args.FirstOrDefault(a => !a.StartsWith("--")));
    }
}
