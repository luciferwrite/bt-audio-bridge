using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using BTAudioBridge.Core.Devices;
using BTAudioBridge.Core.Logging;

namespace BTAudioBridge;

/// <summary>
/// 设置窗口：设备卡片列表（状态点、设备名、状态文本、自动连接开关、主操作、↻ 重连、逐设备音量与
/// “音量暂未生效”提示）、空状态、刷新与页脚（开机自启、全部断开、打开蓝牙设置、托盘提示）。
/// DataContext 是 <see cref="DeviceCoordinator"/>，所有绑定均为 OneWay；按钮/开关/滑块只调用
/// Coordinator 的命令方法（<c>ConnectAsync</c>/<c>DisconnectAsync</c>/<c>ReconnectAsync</c>/
/// <c>DisconnectAllAsync</c>/<c>SetAutoConnect</c>/<c>SetVolume</c>/<c>RefreshDevices</c>），不在窗口里
/// 直接改 ViewModel 状态，异常只写 <see cref="AppLog"/>、绝不抛到 UI。关闭与最小化隐藏到托盘，只有
/// App 的 <see cref="AllowClose"/> 才真正关闭；显示/隐藏由 <see cref="App.ShowSettings"/> 驱动；
/// 启动状态由 App 通过 <see cref="SetStartupState"/> 回写真实值。
/// </summary>
public partial class MainWindow : Window
{
    // DWMWA_USE_IMMERSIVE_DARK_MODE (Windows 10 2004 / build 19041+, our minimum target). WPF has no
    // managed API for the title-bar colour mode: without this the standard title bar stays light in
    // dark mode. A failed call is logged and leaves the system default in place.
    private const int DwmwaUseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private readonly DeviceCoordinator _coordinator;
    private readonly Action<bool> _onStartupToggleRequested;
    private bool _allowClose;
    private bool _startWithWindows;
    private bool _darkTitleBar;

    /// <summary>
    /// 创建设置窗口并绑定 <paramref name="coordinator"/>。
    /// </summary>
    /// <param name="coordinator">绑定设备列表、连接摘要、全部断开与逐设备操作；窗口不拥有它。</param>
    /// <param name="startWithWindows">实际生效的开机自启状态，用于初始化页脚开关。</param>
    /// <param name="onStartupToggleRequested">用户切换开机自启时调用；App 解析真实状态后通过 <see cref="SetStartupState"/> 回写。</param>
    public MainWindow(DeviceCoordinator coordinator, bool startWithWindows, Action<bool> onStartupToggleRequested)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(onStartupToggleRequested);

        InitializeComponent();

        _coordinator = coordinator;
        _onStartupToggleRequested = onStartupToggleRequested;
        DataContext = coordinator;
        SetStartupState(startWithWindows);
    }

    /// <summary>
    /// 把页脚“开机自启”开关同步到实际生效的状态。App 在每次切换后（注册表写入被拦截时回读为关闭）
    /// 以及托盘菜单切换后调用；构造函数也会用初始实际状态调用一次。
    /// </summary>
    public void SetStartupState(bool startWithWindows)
    {
        _startWithWindows = startWithWindows;
        StartupToggle.IsChecked = startWithWindows;
    }

    /// <summary>
    /// 从托盘/第二实例显示窗口：恢复任务栏图标，隐藏时 Show，最小化时恢复为 Normal 并激活到前台。
    /// 由 <see cref="App.ShowSettings"/> 调用。
    /// </summary>
    public void ShowFromTray()
    {
        ShowInTaskbar = true;
        if (!IsVisible)
        {
            Show();
        }

        // 最小化到托盘后 WindowState 仍是 Minimized；必须等 Show 之后再把 Minimized→Normal，
        // WPF 才会真正恢复原生窗口（在隐藏期间直接设 Normal 只改托管属性，再次 Show 仍是最小化）。
        if (WindowState != WindowState.Normal)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    /// <summary>
    /// 隐藏到托盘并从任务栏移除。窗口实例与状态保留；<see cref="OnClosing"/> 和最小化都会走这里。
    /// </summary>
    public void HideToTray()
    {
        ShowInTaskbar = false;
        Hide();
    }

    /// <summary>
    /// 允许下一次 <see cref="Window.Close"/> 真正关闭窗口；只有 App 的有序退出会先调用它。
    /// </summary>
    public void AllowClose()
    {
        _allowClose = true;
    }

    /// <summary>
    /// 让标准标题栏跟随当前主题：深色时调用 DWM 的 DWMWA_USE_IMMERSIVE_DARK_MODE，浅色时恢复系统默认。
    /// App 在构造窗口后用当前主题调用一次（句柄尚未创建时先记住，等 OnSourceInitialized 再应用），
    /// 系统主题变化时再调用；不支持/失败只写日志并保留系统默认标题栏。
    /// </summary>
    public void ApplyTitleBarTheme(bool dark)
    {
        _darkTitleBar = dark;

        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                // 窗口还没显示：记住状态，OnSourceInitialized 创建句柄后再应用。
                return;
            }

            var value = dark ? 1 : 0;
            var hr = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref value, sizeof(int));
            if (hr != 0)
            {
                AppLog.Write($"设置标题栏主题失败：HRESULT=0x{hr:X8}（{(dark ? "深色" : "浅色")}），保留系统默认标题栏");
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"设置标题栏主题失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // 句柄已创建：应用 App 在窗口构造后传入的标题栏主题状态（默认浅色）。
        ApplyTitleBarTheme(_darkTitleBar);
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        // X / Alt+F4 只隐藏到托盘；托盘进程继续运行，直到托盘“退出”或 --exit。
        e.Cancel = true;
        HideToTray();
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            // 最小化也隐藏到托盘（并把任务栏图标去掉），与关闭行为一致。
            HideToTray();
        }
    }

    // ---------------------------------------------------------------------
    // 头部：刷新
    // ---------------------------------------------------------------------

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _coordinator.RefreshDevices();
        }
        catch (Exception ex)
        {
            AppLog.Write($"刷新设备列表失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------------
    // 设备行：主操作 / 重连 / 自动连接 / 音量
    // ---------------------------------------------------------------------

    private async void OnPrimaryActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not DeviceRowViewModel row)
        {
            return;
        }

        // 先记住点击时的方向：已连接（含断开失败仍保有连接）→ 断开，否则连接/重试。
        var wasConnected = row.IsConnected;
        try
        {
            if (wasConnected)
            {
                await _coordinator.DisconnectAsync(row.Id);
            }
            else
            {
                await _coordinator.ConnectAsync(row.Id);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"{(wasConnected ? "断开" : "连接")}设备失败：{row.Name}：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private async void OnReconnectClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not DeviceRowViewModel row)
        {
            return;
        }

        try
        {
            await _coordinator.ReconnectAsync(row.Id);
        }
        catch (Exception ex)
        {
            AppLog.Write($"重新连接设备失败：{row.Name}：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnAutoConnectClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle || toggle.DataContext is not DeviceRowViewModel row)
        {
            return;
        }

        // ToggleButton 在 Click 前已把 IsChecked 翻到新值，这里不能用控件的中间态：以 ViewModel 的
        // 当前值为准取反。SetAutoConnect 成功后 Coordinator 会通过 OneWay 绑定回写开关；若操作被
        // 忽略或抛错（例如设置写入失败），下面的 SetCurrentValue 把开关拨回 ViewModel 的真实值。
        var requested = !row.AutoConnect;
        try
        {
            _coordinator.SetAutoConnect(row.Id, requested);
        }
        catch (Exception ex)
        {
            AppLog.Write($"切换自动连接失败：{row.Name}：{ex.GetType().Name}: {ex.Message}");
        }

        // 保留 OneWay 绑定（不能直接给 IsChecked 赋本地值，否则会清掉绑定）。
        toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, row.AutoConnect);
    }

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (sender is not Slider slider || slider.DataContext is not DeviceRowViewModel row)
        {
            return;
        }

        // 绑定初始化/回写也会触发 ValueChanged；只有滑块值与 ViewModel 当前整数百分比相差超过
        // 0.5 才视为用户拖动，避免 SetVolume → 绑定回写 → ValueChanged 的循环。
        if (Math.Abs(slider.Value - row.VolumePercent) <= 0.5)
        {
            return;
        }

        try
        {
            _coordinator.SetVolume(row.Id, (int)Math.Round(slider.Value));
        }
        catch (Exception ex)
        {
            AppLog.Write($"设置音量失败：{row.Name}：{ex.GetType().Name}: {ex.Message}");

            // 应用失败时把滑块拨回 ViewModel 的真实值（保留 OneWay 绑定），避免界面显示未生效的音量。
            slider.SetCurrentValue(RangeBase.ValueProperty, (double)row.VolumePercent);
        }
    }

    // ---------------------------------------------------------------------
    // 页脚：全部断开 / 打开蓝牙设置 / 开机自启
    // ---------------------------------------------------------------------

    private async void OnDisconnectAllClick(object sender, RoutedEventArgs e)
    {
        try
        {
            AppLog.Write("全部断开");
            await _coordinator.DisconnectAllAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write($"全部断开失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnOpenBluetoothSettingsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Application.Current is App app)
            {
                app.OpenBluetoothSettings();
                return;
            }

            // 兜底：窗口不在 App 宿主中时（例如设计器/测试宿主）直接启动系统设置页。
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Write($"打开蓝牙设置失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnStartupClick(object sender, RoutedEventArgs e)
    {
        var requested = StartupToggle.IsChecked == true;
        try
        {
            _onStartupToggleRequested(requested);
        }
        catch (Exception ex)
        {
            AppLog.Write($"切换开机自启失败：{ex.GetType().Name}: {ex.Message}");
            SetStartupState(_startWithWindows);
            return;
        }

        // App 的 SetStartupEnabled 会回读真实状态并通过 SetStartupState 回写（注册表被策略/安全软件
        // 拦截时开关会弹回关闭）。如果回调没有回写，也把开关恢复到已知的实际状态，避免显示未生效的期望值。
        if (StartupToggle.IsChecked != _startWithWindows)
        {
            SetStartupState(_startWithWindows);
        }
    }
}
