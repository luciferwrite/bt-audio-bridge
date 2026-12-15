namespace BTAudioBridge.Core.Startup;

/// <summary>
/// Minimal per-user registry abstraction used by <see cref="StartupManager"/>. Subkey paths are
/// relative to <c>HKEY_CURRENT_USER</c>.
/// </summary>
public interface IRegistryStore
{
    /// <summary>Returns the value stored at <paramref name="subKey"/> / <paramref name="name"/>, or null when it is missing or unreadable.</summary>
    object? GetValue(string subKey, string name);

    /// <summary>Creates or overwrites the value at <paramref name="subKey"/> / <paramref name="name"/>.</summary>
    void SetValue(string subKey, string name, object value);

    /// <summary>Deletes the value at <paramref name="subKey"/> / <paramref name="name"/>; a missing value is ignored.</summary>
    void DeleteValue(string subKey, string name);
}
