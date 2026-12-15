using BTAudioBridge.Core.Models;

namespace BTAudioBridge.Core.Text;

/// <summary>
/// Central place for the Chinese status/action strings shown by the settings window, tray tooltip and
/// summary. Keeping them out of the view model and coordinator makes the wording easy to review and
/// keeps the binding logic free of literals.
/// </summary>
public static class UiText
{
    /// <summary>Row status text: connected.</summary>
    public const string StatusConnected = "已连接 · 独立音量";

    /// <summary>Row status text: manual connect in progress.</summary>
    public const string StatusConnecting = "正在连接…";

    /// <summary>Row status text: reconnect in progress.</summary>
    public const string StatusReconnecting = "正在重新连接…";

    /// <summary>Row status text: Bluetooth link is down and a wake attempt is running.</summary>
    public const string StatusBluetoothNotConnected = "手机蓝牙未连接 · 正在尝试连接";

    /// <summary>Row status text: auto-connect is backing off before the next attempt.</summary>
    public const string StatusWaiting = "等待手机…（后台自动重试）";

    /// <summary>Row status text: manually disconnected for this run; auto-connect is held.</summary>
    public const string StatusManualDisconnected = "已手动断开 · 本次运行不会自动重连";

    /// <summary>Row status text: not connected (auto-connect off or initial state).</summary>
    public const string StatusDisconnected = "未连接";

    /// <summary>Row status text: the device does not expose an A2DP sink endpoint.</summary>
    public const string StatusUnsupported = "此设备不支持音频接收";

    /// <summary>Default row status text for a failed manual connect (used when no detail is available).</summary>
    public const string StatusConnectFailed = "连接失败";

    /// <summary>Default row status text for a failed manual disconnect (used when no detail is available).</summary>
    public const string StatusDisconnectFailed = "断开失败";

    /// <summary>Default row status text for a failed reconnect (used when no detail is available).</summary>
    public const string StatusReconnectFailed = "重新连接失败";

    /// <summary>Default row status text when the device disappeared from the list.</summary>
    public const string StatusRemoved = "设备已移除";

    /// <summary>
    /// Detail shown on the auto-connect <see cref="DeviceStatus.Waiting"/> row when an attempt failed
    /// without a service-provided reason (for example a transport that reports only a boolean failure).
    /// </summary>
    public const string AutoRetryWaitingDetail = "连接超时 · 稍后自动重试";

    /// <summary>
    /// Detail shown on the auto-connect <see cref="DeviceStatus.BluetoothNotConnected"/> row when a wake
    /// attempt failed without a service-provided reason.
    /// </summary>
    public const string AutoRetryBluetoothNotConnectedDetail = "等待手机蓝牙连接 · 将自动重试";

    /// <summary>
    /// Row warning shown while the desired loopback volume and/or A2DP endpoint gain are not in effect
    /// yet (no matching loopback session or the mapped session could not be applied). The worker keeps
    /// retrying; the warning clears when the device maps successfully.
    /// </summary>
    public const string VolumeWarning = "音量/增益暂未生效，正在重试";

    /// <summary>Primary action text: connect.</summary>
    public const string ActionConnect = "连接";

    /// <summary>Primary action text: disconnect.</summary>
    public const string ActionDisconnect = "断开";

    /// <summary>Primary action text: a connect/reconnect is running (button disabled).</summary>
    public const string ActionConnecting = "连接中…";

    /// <summary>Primary action text: retry a failed connect.</summary>
    public const string ActionRetry = "重试";

    /// <summary>Primary action text: unsupported device (button disabled).</summary>
    public const string ActionUnavailable = "不可用";

    /// <summary>Summary/tooltip text when no device is connected.</summary>
    public const string ConnectedSummaryNone = "未连接";

    /// <summary>Summary text format when at least one device is connected. Argument: count.</summary>
    public const string ConnectedSummaryFormat = "已连接 {0} 台";

    /// <summary>Tray tooltip when no device is connected.</summary>
    public const string TrayTooltipIdle = "蓝牙声桥 · 后台运行中";

    /// <summary>Tray tooltip format when at least one device is connected. Argument: count.</summary>
    public const string TrayTooltipConnectedFormat = "蓝牙声桥 · 已连接 {0} 台";

    /// <summary>Default row status text for <paramref name="status"/> (used when no detail is shown).</summary>
    public static string DefaultStatusText(DeviceStatus status) => status switch
    {
        DeviceStatus.Connected => StatusConnected,
        DeviceStatus.Connecting => StatusConnecting,
        DeviceStatus.ConnectFailed => StatusConnectFailed,
        DeviceStatus.Reconnecting => StatusReconnecting,
        DeviceStatus.ReconnectFailed => StatusReconnectFailed,
        DeviceStatus.BluetoothNotConnected => StatusBluetoothNotConnected,
        DeviceStatus.Removed => StatusRemoved,
        DeviceStatus.DisconnectFailed => StatusDisconnectFailed,
        DeviceStatus.Waiting => StatusWaiting,
        DeviceStatus.ManualDisconnected => StatusManualDisconnected,
        DeviceStatus.Unsupported => StatusUnsupported,
        _ => StatusDisconnected,
    };

    /// <summary>Primary button text for <paramref name="status"/>.</summary>
    public static string DefaultPrimaryActionText(DeviceStatus status) => status switch
    {
        DeviceStatus.Connected or DeviceStatus.DisconnectFailed => ActionDisconnect,
        DeviceStatus.Connecting or DeviceStatus.Reconnecting => ActionConnecting,
        DeviceStatus.ConnectFailed => ActionRetry,
        DeviceStatus.Unsupported => ActionUnavailable,
        _ => ActionConnect,
    };
}
