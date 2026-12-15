using System;

namespace BTAudioBridge.Core.Startup;

/// <summary>
/// Reads and reconciles the per-user startup registration. The actual state is "the Run value
/// exists and is not disabled in <c>StartupApproved\Run</c>", matching Task Manager / Startup Apps;
/// a system disable (first byte <c>0x03</c>) is always respected and the Run value is left untouched.
/// </summary>
public sealed class StartupManager
{
    /// <summary>HKCU subkey holding the per-user Run entries.</summary>
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>HKCU subkey where Task Manager records per-entry startup approval.</summary>
    public const string ApprovedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    /// <summary>Name of the Run and StartupApproved value managed by this application.</summary>
    public const string ValueName = "BTAudioBridge";

    private const byte DisabledFlag = 0x03;

    private readonly IRegistryStore _registry;
    private readonly string _expectedCommand;

    /// <summary>Creates a manager that registers <paramref name="expectedCommand"/> in the Run key.</summary>
    public StartupManager(IRegistryStore registry, string expectedCommand)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedCommand);
        _registry = registry;
        _expectedCommand = expectedCommand;
    }

    /// <summary>True when a non-empty Run value exists and StartupApproved does not disable it.</summary>
    public bool IsEnabled()
    {
        var runValue = _registry.GetValue(RunKeyPath, ValueName);
        return runValue is string command
            && !string.IsNullOrWhiteSpace(command)
            && !IsDisabledByApproval(_registry.GetValue(ApprovedKeyPath, ValueName));
    }

    /// <summary>
    /// Reconciles the registry with <paramref name="desiredEnabled"/> and returns the state actually
    /// in effect afterwards. A StartupApproved disable always wins: it returns false and never touches
    /// Run, even when <paramref name="desiredEnabled"/> is false. Otherwise an enabled desire ensures
    /// Run equals the expected command; a disabled desire removes a stale Run but leaves an
    /// externally enabled Run in place (returning true so the caller can sync its setting).
    /// </summary>
    public bool Reconcile(bool desiredEnabled)
    {
        if (IsDisabledByApproval(_registry.GetValue(ApprovedKeyPath, ValueName)))
        {
            return false;
        }

        var matches = RunMatchesExpected();

        if (desiredEnabled)
        {
            if (!matches)
            {
                _registry.SetValue(RunKeyPath, ValueName, _expectedCommand);
                // RegistryStore swallows write failures, so read back what actually took effect.
                return RunMatchesExpected();
            }

            return true;
        }

        if (matches)
        {
            return true;
        }

        _registry.DeleteValue(RunKeyPath, ValueName);
        return false;
    }

    /// <summary>
    /// Applies an explicit user toggle: enabling writes the expected Run command and clears the
    /// StartupApproved disable flag; disabling removes both values. Returns the state actually in
    /// effect afterwards, so a failed registry write is not reported as success.
    /// </summary>
    public bool SetEnabled(bool enabled)
    {
        if (enabled)
        {
            _registry.DeleteValue(ApprovedKeyPath, ValueName);
            _registry.SetValue(RunKeyPath, ValueName, _expectedCommand);
        }
        else
        {
            _registry.DeleteValue(RunKeyPath, ValueName);
            _registry.DeleteValue(ApprovedKeyPath, ValueName);
        }

        return IsEnabled();
    }

    private static bool IsDisabledByApproval(object? approved)
    {
        return approved is byte[] { Length: > 0 } bytes && bytes[0] == DisabledFlag;
    }

    private bool RunMatchesExpected()
    {
        return _registry.GetValue(RunKeyPath, ValueName) is string command
            && string.Equals(command, _expectedCommand, StringComparison.OrdinalIgnoreCase);
    }
}
