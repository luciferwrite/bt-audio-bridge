using System;
using BTAudioBridge.Core.Settings;

namespace BTAudioBridge.Tests.Fakes;

/// <summary>In-memory <see cref="ISettingsStore"/> with a save counter; no file I/O.</summary>
public sealed class FakeSettingsStore : ISettingsStore
{
    private readonly object _sync = new();

    /// <summary>Creates a store over <paramref name="current"/>, or over new default settings.</summary>
    public FakeSettingsStore(AppSettings? current = null)
    {
        Current = current ?? new AppSettings();
        Current.Normalize();
    }

    /// <inheritdoc />
    public AppSettings Current { get; }

    /// <summary>Number of times <see cref="Save"/> was called.</summary>
    public int SaveCount
    {
        get
        {
            lock (_sync)
            {
                return _saveCount;
            }
        }
    }

    private int _saveCount;

    /// <inheritdoc />
    public void Save()
    {
        lock (_sync)
        {
            _saveCount++;
        }
    }
}
