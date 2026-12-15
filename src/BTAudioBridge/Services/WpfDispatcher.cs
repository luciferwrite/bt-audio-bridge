using System;
using System.Windows.Threading;
using BTAudioBridge.Core.Devices;

namespace BTAudioBridge.Services;

/// <summary>
/// <see cref="IUiDispatcher"/> backed by the WPF <see cref="Dispatcher"/>. <see cref="Post"/> always
/// queues through <see cref="Dispatcher.BeginInvoke(DispatcherPriority, Delegate)"/> and never runs the
/// action inline or blocks the caller: the coordinator marshals every audio/volume event and every
/// auto-loop state transition through it and relies on those actions running on the UI thread. Once
/// the dispatcher has started shutting down, posted work is dropped instead of throwing at callers.
/// </summary>
public sealed class WpfDispatcher : IUiDispatcher
{
    private readonly Dispatcher _dispatcher;

    /// <summary>Creates a dispatcher over <paramref name="dispatcher"/> (normally <c>Application.Current.Dispatcher</c>).</summary>
    public WpfDispatcher(Dispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatcher = dispatcher;
    }

    /// <inheritdoc />
    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return;
        }

        try
        {
            // BeginInvoke (not Invoke): the coordinator may call Post from a device-watcher or
            // auto-loop thread, so this must return immediately and let the UI thread run the action.
            _dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
        }
        catch (ObjectDisposedException)
        {
            // Same race, observed through a disposed dispatcher.
        }
        catch (InvalidOperationException)
        {
            // The dispatcher began shutting down between the check above and BeginInvoke.
        }
    }
}
