using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BTAudioBridge.Core.Logging;

namespace BTAudioBridge.Tests;

public static class LoggingTests
{
    public static void Register(TestRunner t)
    {
        t.Add("logging.writes-and-rotates", () =>
        {
            using var dir = new TestTempDir();
            AppLog.Initialize(dir.Path, maxBytes: 256);
            AppLog.Write("hello");
            Assert.True(File.Exists(AppLog.FilePath));
            Assert.Contains("hello", File.ReadAllText(AppLog.FilePath));
            for (var i = 0; i < 20; i++) AppLog.Write("line " + i + " " + new string('x', 30));
            Assert.True(File.Exists(AppLog.FilePath + ".1"));
            Assert.True(new FileInfo(AppLog.FilePath).Length <= 512);
        });

        t.Add("logging.creates-folder-and-uses-app-log", () =>
        {
            using var dir = new TestTempDir();
            var folder = Path.Combine(dir.Path, "nested", "logs");
            AppLog.Initialize(folder);
            AppLog.Write("nested");
            Assert.Equal(Path.Combine(folder, "app.log"), AppLog.FilePath);
            Assert.True(File.Exists(AppLog.FilePath));
            Assert.Contains("nested", File.ReadAllText(AppLog.FilePath));
        });

        t.Add("logging.concurrent-writes-are-not-lost", async () =>
        {
            using var dir = new TestTempDir();
            AppLog.Initialize(dir.Path, maxBytes: 4 * 1024 * 1024);
            var writers = new List<Task>();
            for (var worker = 0; worker < 4; worker++)
            {
                var workerId = worker;
                writers.Add(Task.Run(() =>
                {
                    for (var i = 0; i < 25; i++)
                    {
                        AppLog.Write("worker " + workerId + " line " + i + " " + new string('y', 20));
                    }
                }));
            }

            await Task.WhenAll(writers);
            var lines = File.ReadAllLines(AppLog.FilePath);
            Assert.Equal(100, lines.Length);
            for (var worker = 0; worker < 4; worker++)
            {
                for (var i = 0; i < 25; i++)
                {
                    var marker = "worker " + worker + " line " + i + " ";
                    Assert.True(
                        lines.Any(line => line.Contains(marker, StringComparison.Ordinal)),
                        "missing log line for " + marker.Trim());
                }
            }
        });
    }
}
