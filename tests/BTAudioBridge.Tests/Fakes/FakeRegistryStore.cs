using System.Collections.Generic;
using BTAudioBridge.Core.Startup;

namespace BTAudioBridge.Tests.Fakes;

/// <summary>In-memory <see cref="IRegistryStore"/> keyed by subkey path and value name.</summary>
public sealed class FakeRegistryStore : IRegistryStore
{
    private readonly Dictionary<(string SubKey, string Name), object> _values = new();

    public object? GetValue(string subKey, string name)
    {
        return _values.TryGetValue((subKey, name), out var value) ? value : null;
    }

    public void SetValue(string subKey, string name, object value)
    {
        _values[(subKey, name)] = value;
    }

    public void DeleteValue(string subKey, string name)
    {
        _values.Remove((subKey, name));
    }
}
