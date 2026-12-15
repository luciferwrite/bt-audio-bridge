namespace BTAudioBridge.Core.Models;

/// <summary>Lifecycle state of a single Bluetooth audio sink device.</summary>
public enum DeviceStatus
{
    Disconnected,
    Connected,
    Connecting,
    ConnectFailed,
    Reconnecting,
    ReconnectFailed,
    BluetoothNotConnected,
    Removed,
    DisconnectFailed,
    Waiting,
    ManualDisconnected,
    Unsupported,
}
