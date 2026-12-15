using System;

namespace BTAudioBridge.Core.Devices;

/// <summary>
/// Marshals an action to the UI thread. The real app wraps the WPF dispatcher; tests use
/// <see cref="InlineDispatcher"/>. Implementations must not block the caller.
/// </summary>
public interface IUiDispatcher
{
    /// <summary>Runs <paramref name="action"/> on the UI thread.</summary>
    void Post(Action action);
}

/// <summary>
/// Executes posted actions synchronously on the calling thread. Used by tests and by headless
/// environments where no UI thread exists.
/// </summary>
public sealed class InlineDispatcher : IUiDispatcher
{
    /// <inheritdoc />
    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        action();
    }
}
