// 改编自 BTAudioSink（MIT，Copyright (c) 2026 HB）
// 上游项目：https://github.com/lonelifox/BTAudioSink
// 上游文件：Services/BluetoothLink.cs
// 修改：改用本项目的 BluetoothLinkState 与 AppLog，移除 Loc 以及设备详情/电量/编码/输出设备等无关功能。

using System;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BTAudioBridge.Core.Logging;
using BTAudioBridge.Core.Models;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace BTAudioBridge.Core.Devices;

/// <summary>
/// 「设备有没有真的连着蓝牙」的检测。
///
/// 为什么要单独查：<c>AudioPlaybackConnection.GetDeviceSelector()</c> 列出的是<b>已配对</b>的设备，
/// 蓝牙没连着时它照样在列表里。此时直接 <c>OpenAsync()</c> 只会一路等到超时，
/// 表现就是「明明没连，软件却一直反复去连」。
///
/// 判断方法：A2DP 设备接口和蓝牙设备共用同一个「容器 ID」（Windows 用来把同一台设备的各种接口归到一起），
/// 拿容器 ID 去已配对蓝牙设备里找到同一台，读它的 <c>System.Devices.Aep.IsConnected</c>。
/// 容器 ID 取不到时退回到「从设备实例 ID 里抠出蓝牙 MAC 地址」再比对。
///
/// 返回的 <see cref="BluetoothLinkState"/>：<c>Linked</c> 表示蓝牙链路已建立；<c>NotLinked</c> 表示设备
/// 在配对列表里但当前没有链路（或不再出现在配对列表里）；<c>Unknown</c> 表示缺标识或系统查询失败，
/// 调用方不应据此拦死自动连接。
/// </summary>
public static class BluetoothLink
{
    private static readonly string[] QueryProperties =
    {
        "System.Devices.Aep.ContainerId",
        "System.Devices.Aep.DeviceAddress",
        "System.Devices.Aep.IsConnected",
    };

    /// <summary>
    /// 查一次链路状态。每次都真问系统，不缓存——「现在连没连」是会随时变的。
    /// </summary>
    /// <param name="containerId">A2DP 设备接口的容器 ID（<see cref="AudioSinkService"/> 枚举时记下来的）。</param>
    /// <param name="sinkDeviceId">A2DP 设备接口 ID，容器 ID 缺失时从里面解析 MAC 地址。</param>
    public static async Task<BluetoothLinkState> QueryAsync(Guid? containerId, string sinkDeviceId)
    {
        var address = AddressFromSinkId(sinkDeviceId);
        if (containerId is null && address is null)
        {
            return BluetoothLinkState.Unknown;
        }

        DeviceInformationCollection paired;
        try
        {
            paired = await DeviceInformation.FindAllAsync(
                BluetoothDevice.GetDeviceSelectorFromPairingState(true),
                QueryProperties,
                DeviceInformationKind.AssociationEndpoint);
        }
        catch (Exception ex)
        {
            AppLog.Write($"蓝牙链路查询失败：{ex.GetType().Name}: {ex.Message}");
            return BluetoothLinkState.Unknown;
        }

        foreach (var device in paired)
        {
            if (!IsSameDevice(device, containerId, address)) continue;

            var connected = device.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var raw)
                            && raw is bool flag && flag;

            // 这里故意不写日志：自动连接会每两秒查一次，一次一行会把日志淹掉。
            // 状态变化由调用方在翻转时记一行。
            return connected ? BluetoothLinkState.Linked : BluetoothLinkState.NotLinked;
        }

        // 配对列表里找不到这台设备：界面还列着它，说明接口还在，但它已经不在配对列表里了，
        // 那就不可能连得上，按「未连接」处理。
        return BluetoothLinkState.NotLinked;
    }

    private static bool IsSameDevice(DeviceInformation device, Guid? containerId, string? address)
    {
        if (containerId is { } wanted &&
            device.Properties.TryGetValue("System.Devices.Aep.ContainerId", out var raw) &&
            raw is Guid actual &&
            actual == wanted)
        {
            return true;
        }

        if (address is null) return false;

        return device.Properties.TryGetValue("System.Devices.Aep.DeviceAddress", out var addr) &&
               addr is string text &&
               NormalizeAddress(text) == address;
    }

    /// <summary>
    /// 从 A2DP 设备接口 ID 里抠出蓝牙 MAC。
    /// 形如 <c>...\7&amp;18f8bc1d&amp;0&amp;9C9ED54D5550_C00000000#{6994ad04-...}\SNK</c>，
    /// 中间那段 12 位十六进制就是设备地址（后面紧跟的那 8 位是固定的端口标识，别一起抓）。
    /// </summary>
    private static string? AddressFromSinkId(string sinkDeviceId)
    {
        var match = Regex.Match(sinkDeviceId ?? string.Empty, @"&([0-9A-Fa-f]{12})_[0-9A-Fa-f]{8}",
            RegexOptions.CultureInvariant);
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : null;
    }

    private static string NormalizeAddress(string address) =>
        address.Replace(":", string.Empty).Replace("-", string.Empty).ToUpperInvariant();
}
