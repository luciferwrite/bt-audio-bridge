namespace BTAudioBridge.Core.Settings;

/// <summary>Read access to the current settings plus an explicit save operation.</summary>
public interface ISettingsStore
{
    /// <summary>The live settings instance. Mutations are persisted only when <see cref="Save"/> is called.</summary>
    AppSettings Current { get; }

    /// <summary>Persists <see cref="Current"/>.</summary>
    void Save();
}
