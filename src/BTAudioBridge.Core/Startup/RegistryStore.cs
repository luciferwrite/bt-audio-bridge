using System;
using Microsoft.Win32;

namespace BTAudioBridge.Core.Startup;

/// <summary>
/// <see cref="IRegistryStore"/> backed by <c>HKEY_CURRENT_USER</c>. Every operation is best-effort:
/// failures are reported through the optional log callback and swallowed, so an unavailable or
/// partially locked registry cannot break startup or the UI.
/// </summary>
public sealed class RegistryStore : IRegistryStore
{
    private readonly Action<string>? _log;

    /// <summary>Creates a store over the current user's registry.</summary>
    /// <param name="log">Optional sink for concise failure messages (for example <c>AppLog.Write</c>).</param>
    public RegistryStore(Action<string>? log = null)
    {
        _log = log;
    }

    /// <inheritdoc />
    public object? GetValue(string subKey, string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKey, writable: false);
            return key?.GetValue(name);
        }
        catch (Exception ex)
        {
            LogFailure("read", subKey, name, ex);
            return null;
        }
    }

    /// <inheritdoc />
    public void SetValue(string subKey, string name, object value)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKey, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(subKey, writable: true);
            if (key is null)
            {
                LogFailure("write", subKey, name, null);
                return;
            }

            key.SetValue(name, value);
        }
        catch (Exception ex)
        {
            LogFailure("write", subKey, name, ex);
        }
    }

    /// <inheritdoc />
    public void DeleteValue(string subKey, string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKey, writable: true);
            key?.DeleteValue(name, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            LogFailure("delete", subKey, name, ex);
        }
    }

    private void LogFailure(string operation, string subKey, string name, Exception? ex)
    {
        var detail = ex is null
            ? "the registry key could not be opened"
            : $"{ex.GetType().Name}: {ex.Message}";
        TryLog(_log, $"Startup registry {operation} failed (HKCU\\{subKey}\\{name}): {detail}");
    }

    private static void TryLog(Action<string>? log, string message)
    {
        if (log is null)
        {
            return;
        }

        try
        {
            log(message);
        }
        catch
        {
            // Logging is best-effort too: a faulty logger must not break registry operations.
        }
    }
}
