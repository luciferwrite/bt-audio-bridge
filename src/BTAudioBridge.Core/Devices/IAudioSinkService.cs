using System;
using System.Threading.Tasks;
using BTAudioBridge.Core.Models;

namespace BTAudioBridge.Core.Devices;

/// <summary>
/// Abstraction over the multi-device Bluetooth A2DP sink connection manager. Events are raised on
/// background threads; subscribers are responsible for marshalling to their UI thread. The window layer
/// only talks to this interface and never touches WinRT directly.
/// </summary>
public interface IAudioSinkService : IDisposable
{
    /// <summary>A paired A2DP sink device was enumerated. Parameters: device id, display name.</summary>
    event Action<string, string>? DeviceFound;

    /// <summary>A previously enumerated A2DP sink device was removed. Parameter: device id.</summary>
    event Action<string>? DeviceLost;

    /// <summary>A device's audio connection state changed.</summary>
    event Action<ConnectionStateChange>? ConnectionChanged;

    /// <summary>Initial device enumeration finished (possibly with zero devices).</summary>
    event Action? EnumerationCompleted;

    /// <summary>Starts enumerating paired A2DP sink devices.</summary>
    void Start();

    /// <summary>Stops and recreates the device watcher; existing connections are left untouched.</summary>
    void Refresh();

    /// <summary>Whether a connection object currently exists for the device (it may not be opened).</summary>
    bool IsConnected(string deviceId);

    /// <summary>Whether a connection object exists for the device and its state is Opened.</summary>
    bool IsOpened(string deviceId);

    /// <summary>
    /// Queries whether the device's Bluetooth link (the layer below A2DP) is currently established.
    /// The A2DP device list only means "paired", so auto-connect asks this first.
    /// </summary>
    Task<BluetoothLinkState> QueryLinkAsync(string deviceId);

    /// <summary>
    /// Serializes and attempts to open the A2DP sink connection. Returns whether the open succeeded.
    /// </summary>
    Task<bool> ConnectAsync(string deviceId);

    /// <summary>
    /// Disconnects one device. Returns the real result: whether the underlying connection was released.
    /// <paramref name="detail"/> carries a Chinese failure reason or a short success status.
    /// </summary>
    bool Disconnect(string deviceId, out string detail);

    /// <summary>Disconnects every live device without triggering cascade restore. Returns how many succeeded.</summary>
    int DisconnectAll();

    /// <summary>
    /// Suspends cascade-restore scheduling and clears pending restore markers until the returned scope
    /// is disposed. The coordinator wraps "disconnect all" (per-device gated disconnects) in this scope
    /// so releasing one device does not schedule a cascade reopen for other devices the user also asked
    /// to disconnect. Nested scopes are supported; the scope is idempotent and thread-safe.
    /// </summary>
    IDisposable SuspendCascadeRestore();
}
