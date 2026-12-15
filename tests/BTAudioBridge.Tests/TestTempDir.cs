using System;
using System.IO;

namespace BTAudioBridge.Tests;

/// <summary>Creates a unique directory under the system temp folder and removes it on dispose.</summary>
public sealed class TestTempDir : IDisposable
{
    public TestTempDir()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "BTAudioBridge.Tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    /// <summary>Absolute path of the created directory.</summary>
    public string Path { get; }

    /// <summary>Recursively deletes the directory. Cleanup failures are ignored.</summary>
    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup only; a locked file must not fail the test.
        }
    }
}
