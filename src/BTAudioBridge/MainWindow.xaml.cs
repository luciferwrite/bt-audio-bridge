using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using BTAudioBridge.Core.Devices;
using BTAudioBridge.Core.Logging;

namespace BTAudioBridge;

/// <summary>
/// Task 9 placeholder settings window. It exists so the app shell, tray, startup/exit lifecycle and
/// single-instance behavior can be built and smoke-tested before Task 10 replaces the visual tree.
/// It binds directly to the <see cref="DeviceCoordinator"/> (ConnectedSummary / Devices /
/// CanDisconnectAll), exposes <see cref="ShowFromTray"/>, <see cref="HideToTray"/> and
/// <see cref="SetStartupState"/>, and turns the window's X / minimize into "hide to tray" unless
/// <see cref="AllowClose"/> was called by the app during its orderly exit.
/// </summary>
public partial class MainWindow : Window
{
    private readonly DeviceCoordinator _coordinator;
    private readonly Action<bool> _onStartupToggleRequested;
    private bool _allowClose;

    /// <summary>
    /// Creates the placeholder window over <paramref name="coordinator"/>.
    /// </summary>
    /// <param name="coordinator">Bound for the device list, summary and "全部断开"; never owned by the window.</param>
    /// <param name="startWithWindows">Actual startup registration state, applied to the toggle.</param>
    /// <param name="onStartupToggleRequested">Called when the user toggles 开机自启; the app resolves the real state and calls back <see cref="SetStartupState"/>.</param>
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
    /// Updates the 开机自启 toggle to the state actually in effect (the app calls this after every
    /// toggle, and Task 10 can call it when the state is synchronized from outside).
    /// </summary>
    public void SetStartupState(bool startWithWindows)
    {
        StartupToggle.IsChecked = startWithWindows;
    }

    /// <summary>
    /// Shows the window from the tray: makes it appear in the taskbar, restores it if minimized,
    /// shows it if hidden and brings it to the foreground. Called by <see cref="App.ShowSettings"/>.
    /// </summary>
    public void ShowFromTray()
    {
        ShowInTaskbar = true;
        if (!IsVisible)
        {
            Show();
        }

        WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>
    /// Hides the window to the tray and removes it from the taskbar. The window keeps its state and
    /// remains the same instance; closing it normally is intercepted by <see cref="OnClosing"/>.
    /// </summary>
    public void HideToTray()
    {
        ShowInTaskbar = false;
        Hide();
        if (WindowState == WindowState.Minimized)
        {
            // Restore the state while hidden so the next ShowFromTray does not start minimized.
            WindowState = WindowState.Normal;
        }
    }

    /// <summary>
    /// Permits the next <see cref="Window.Close"/> to actually close the window. Only the app's
    /// orderly exit calls this before closing the window.
    /// </summary>
    public void AllowClose()
    {
        _allowClose = true;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        // X / Alt+F4 only hides to the tray; the tray process keeps running until "退出" or --exit.
        e.Cancel = true;
        HideToTray();
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            // Minimize also goes to the tray (and leaves the taskbar), matching close behavior.
            HideToTray();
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
        }
    }

    private async void OnDisconnectAllClick(object sender, RoutedEventArgs e)
    {
        try
        {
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

            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Write($"打开蓝牙设置失败：{ex.GetType().Name}: {ex.Message}");
        }
    }
}
