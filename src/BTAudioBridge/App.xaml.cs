using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using BTAudioBridge.Core.Audio;
using BTAudioBridge.Core.Devices;
using BTAudioBridge.Core.Logging;
using BTAudioBridge.Core.Settings;
using BTAudioBridge.Core.Startup;
using BTAudioBridge.Services;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace BTAudioBridge;

/// <summary>
/// Application shell: command-line handling (<c>--minimized</c> / <c>--exit</c>), single-instance
/// mutex + show/exit events, tray icon, startup registration reconciliation, theme following, orderly
/// shutdown and crash/session-ending handling. The settings window (<see cref="MainWindow"/>) binds
/// the coordinator; the shell owns its show/hide-to-tray lifecycle, the
/// <see cref="SetStartupEnabled"/> / <see cref="ShowSettings"/> entry points used by the tray and the
/// window, and the lifetime of <see cref="ThemeManager"/> (initialized at startup, disposed on exit).
/// </summary>
public partial class App : Application
{
    // Named kernel objects shared by every BTAudioBridge process in the user's session. Keep the
    // names here centralized: the --exit helper, a second instance and the first instance all use them.
    private const string SingleInstanceMutexName = @"Local\BTAudioBridge.SingleInstance";
    private const string ShowWindowEventName = @"Local\BTAudioBridge.ShowWindow";
    private const string ExitRequestEventName = @"Local\BTAudioBridge.ExitRequest";

    private const string MinimizedArg = "--minimized";
    private const string ExitArg = "--exit";

    private const string DataFolderName = "BTAudioBridge";
    private const string WindowTitle = "蓝牙声桥";
    private const string FallbackExeName = "BTAudioBridge.exe";
    private const int ExitWaitSeconds = 10;

    // Single-instance objects. The first instance owns the mutex; the --exit helper waits on it.
    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private EventWaitHandle? _exitEvent;
    private ManualResetEvent? _listenerStop;
    private Thread? _instanceListener;

    // Owned services and UI.
    private JsonSettingsStore? _settings;
    private StartupManager? _startup;
    private AudioSinkService? _audio;
    private DeviceVolumeService? _volume;
    private DeviceCoordinator? _coordinator;
    private MainWindow? _window;
    private TrayIcon? _tray;
    private ThemeManager? _themeManager;

    private bool _startWithWindows;
    private bool _primaryInstance;
    private volatile bool _exiting;

    /// <summary>Actual per-user startup registration state currently in effect (read back from the registry).</summary>
    public bool StartWithWindows => _startWithWindows;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        var dataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), DataFolderName);
        AppLog.Initialize(dataFolder);

        try
        {
            RunStartup(e.Args, dataFolder);
        }
        catch (Exception ex)
        {
            // Nothing is half-started without a trace: log the failure, tell the user with a minimal
            // prompt and exit non-zero instead of vanishing silently. If the tray/window did come up,
            // the prompt is still the clearest way to explain why the app is about to close.
            // Only the primary instance shows a prompt: the --exit helper and a second instance must
            // never create UI, even when something unexpected fails in their early-exit path.
            AppLog.Write($"启动失败：{ex}");
            if (_primaryInstance)
            {
                try
                {
                    MessageBox.Show(
                        $"{WindowTitle}启动失败：{ex.Message}\n\n详细信息已写入日志：{AppLog.FilePath}",
                        WindowTitle,
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
                catch
                {
                    // A prompt is best-effort; the log already has the details.
                }
            }

            ExitWithCode(1);
        }
    }

    /// <summary>
    /// Shows the settings window (from the tray, a second-instance request or at normal startup).
    /// Safe to call from any thread; the work is marshalled to the UI thread.
    /// </summary>
    public void ShowSettings()
    {
        if (_exiting)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(ShowSettings));
            }
            catch (Exception ex)
            {
                AppLog.Write($"调度显示设置窗口失败：{ex.GetType().Name}: {ex.Message}");
            }

            return;
        }

        if (_exiting)
        {
            return;
        }

        try
        {
            _window?.ShowFromTray();
        }
        catch (Exception ex)
        {
            AppLog.Write($"显示设置窗口失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Starts the orderly exit: marks the app as exiting once, awaits
    /// <see cref="DeviceCoordinator.ShutdownAsync"/> (which may wait for an in-flight connect), removes
    /// the tray icon, closes the window, disposes the services, saves settings, releases the
    /// single-instance objects and only then shuts the dispatcher down. Safe to call more than once
    /// and from any thread (tray, instance listener, session ending).
    /// </summary>
    public void ExitApp()
    {
        if (_exiting)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(ExitApp));
            }
            catch (Exception ex)
            {
                AppLog.Write($"调度退出失败：{ex.GetType().Name}: {ex.Message}");
            }

            return;
        }

        if (_exiting)
        {
            return;
        }

        _exiting = true;
        _ = ExitCoreAsync();
    }

    /// <summary>
    /// Applies an explicit 开机自启 toggle: writes the per-user Run entry, reads back the state that
    /// actually took effect, persists it to settings and synchronizes the tray menu and the window's
    /// toggle. If the registry write is blocked (policy/security software), the UI is returned to the
    /// actual state and false/false is returned accordingly. Must be called on the UI thread (the tray
    /// and settings window already are); non-UI callers are marshalled.
    /// </summary>
    public bool SetStartupEnabled(bool enabled)
    {
        if (!Dispatcher.CheckAccess())
        {
            var actualOnUi = _startWithWindows;
            try
            {
                Dispatcher.Invoke(new Action(() => actualOnUi = SetStartupEnabled(enabled)));
            }
            catch (Exception ex)
            {
                AppLog.Write($"调度开机自启设置失败：{ex.GetType().Name}: {ex.Message}");
            }

            return actualOnUi;
        }

        if (_startup is null)
        {
            return _startWithWindows;
        }

        bool actual;
        try
        {
            actual = _startup.SetEnabled(enabled);
        }
        catch (Exception ex)
        {
            // SetEnabled already reads back the real state; an unexpected exception is handled the same
            // way so the caller never assumes the write succeeded.
            AppLog.Write($"设置开机自启失败：{ex.GetType().Name}: {ex.Message}");
            try
            {
                actual = _startup.IsEnabled();
            }
            catch (Exception readBackEx)
            {
                AppLog.Write($"读取开机自启状态失败：{readBackEx.GetType().Name}: {readBackEx.Message}");
                actual = _startWithWindows;
            }
        }

        if (actual != enabled)
        {
            AppLog.Write($"开机自启设置未生效：期望{(enabled ? "开启" : "关闭")}，实际{(actual ? "开启" : "关闭")}（可能被系统策略或安全软件拦截）");
        }

        _startWithWindows = actual;
        if (_settings is not null && _settings.Current.StartWithWindows != actual)
        {
            _settings.Current.StartWithWindows = actual;
            _settings.Save();
        }

        AppLog.Write($"开机自启：{(actual ? "已开启" : "已关闭")}");
        UpdateTrayState();
        _window?.SetStartupState(actual);
        return actual;
    }

    /// <summary>Opens <see cref="AppLog.FilePath"/> with the default editor (tray "打开日志").</summary>
    public void OpenLog()
    {
        if (!Dispatcher.CheckAccess())
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(OpenLog));
            }
            catch (Exception ex)
            {
                AppLog.Write($"调度打开日志失败：{ex.GetType().Name}: {ex.Message}");
            }

            return;
        }

        try
        {
            var path = AppLog.FilePath;
            if (!File.Exists(path))
            {
                // Touch the log first so the default editor opens a real file instead of failing on a
                // missing path (AppLog.Write creates the folder/file best-effort).
                AppLog.Write("打开日志：日志文件尚不存在，已创建");
            }

            if (!File.Exists(path))
            {
                AppLog.Write($"打开日志失败：文件不存在或无法创建（{path}）");
                return;
            }

            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Write($"打开日志失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Opens the Windows Bluetooth settings page (<c>ms-settings:bluetooth</c>).</summary>
    public void OpenBluetoothSettings()
    {
        if (!Dispatcher.CheckAccess())
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(OpenBluetoothSettings));
            }
            catch (Exception ex)
            {
                AppLog.Write($"调度打开蓝牙设置失败：{ex.GetType().Name}: {ex.Message}");
            }

            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Write($"打开蓝牙设置失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Fallback for any exit path that did not go through ExitCoreAsync (for example a startup
        // failure or a Shutdown issued from elsewhere). Everything here is idempotent.
        try
        {
            try
            {
                SystemEvents.SessionEnding -= OnSessionEnding;
            }
            catch
            {
                // Best-effort.
            }

            DispatcherUnhandledException -= OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;

            if (_tray is not null)
            {
                try
                {
                    _tray.Dispose();
                }
                catch
                {
                    // Best-effort.
                }

                _tray = null;
            }

            if (_window is not null)
            {
                try
                {
                    _window.AllowClose();
                    _window.Close();
                }
                catch
                {
                    // Best-effort.
                }

                _window = null;
            }

            DisposeThemeManager();
            DisposeServices();
            ReleaseInstanceResources();

            if (_primaryInstance)
            {
                AppLog.Write("应用已退出");
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"退出收尾出错：{ex.GetType().Name}: {ex.Message}");
        }

        base.OnExit(e);
    }

    // ---------------------------------------------------------------------
    // Startup orchestration
    // ---------------------------------------------------------------------

    private void RunStartup(string[] args, string dataFolder)
    {
        var startMinimized = HasArg(args, MinimizedArg);

        // --exit is a helper, not an instance: signal the running instance and wait for it to release
        // the single-instance mutex. It never creates UI and reports 0 (stopped / not running) or 2
        // (timeout) so uninstall/install scripts can tell whether the process really went away.
        if (HasArg(args, ExitArg))
        {
            var stopped = RequestRunningInstanceExit();
            AppLog.Write(stopped ? "退出助手：运行中的实例已退出" : "退出助手：等待运行中的实例退出超时");
            ExitWithCode(stopped ? 0 : 2);
            return;
        }

        // First instance owns the mutex for its whole lifetime. A second instance never shows a
        // message box: --minimized (autostart racing a manual launch) exits silently, anything else
        // asks the first instance to show its settings window and exits.
        _mutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            if (startMinimized)
            {
                AppLog.Write("已有实例在运行，--minimized 静默退出");
                ExitWithCode(0);
                return;
            }

            var signaled = SignalShowWindow();
            AppLog.Write(signaled ? "已有实例在运行，已请求显示设置窗口" : "已有实例在运行，但未能通知其显示窗口");
            ExitWithCode(0);
            return;
        }

        _primaryInstance = true;
        AppLog.Write($"蓝牙声桥启动（--minimized={(startMinimized ? "是" : "否")}）");

        // Follow the Windows app theme before any window is created (App.xaml starts on Light.xaml).
        // The manager reads HKCU\...\Themes\Personalize\AppsUseLightTheme and swaps the merged theme
        // dictionary; SystemEvents.UserPreferenceChanged keeps it in sync while the app runs.
        _themeManager = new ThemeManager();
        _themeManager.Initialize();
        _themeManager.ThemeChanged += OnThemeChanged;

        // Create the show/exit events and start the listener before anything slow (audio enumeration,
        // startup registry access) so a second instance or --exit arriving during startup is queued
        // instead of lost.
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName, out _);
        _exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitRequestEventName, out _);
        _listenerStop = new ManualResetEvent(false);
        StartInstanceListener();

        // Settings and startup registration. The registry is the source of truth: if the actual state
        // differs from the persisted desire (e.g. removed in Task Manager or disabled in Startup Apps),
        // sync settings to what is really in effect and save.
        _settings = new JsonSettingsStore(dataFolder, AppLog.Write);
        _startup = new StartupManager(new RegistryStore(AppLog.Write), BuildStartupCommand());
        var effectiveStartup = _startup.Reconcile(_settings.Current.StartWithWindows);
        if (effectiveStartup != _settings.Current.StartWithWindows)
        {
            AppLog.Write($"开机自启以系统实际状态为准：设置 {(_settings.Current.StartWithWindows ? "开" : "关")} → 实际 {(effectiveStartup ? "开" : "关")}");
            _settings.Current.StartWithWindows = effectiveStartup;
            _settings.Save();
        }

        _startWithWindows = effectiveStartup;
        AppLog.Write($"开机自启：{(effectiveStartup ? "已开启" : "已关闭")}");

        // Services, coordinator and UI. The coordinator marshals audio/volume events through the WPF
        // dispatcher; the app owns the services and disposes them during exit.
        _audio = new AudioSinkService();
        _volume = new DeviceVolumeService(new CoreAudioSessionSource(AppLog.Write), log: AppLog.Write);
        _coordinator = new DeviceCoordinator(_audio, _volume, _settings, new WpfDispatcher(Dispatcher), log: AppLog.Write);
        _coordinator.PropertyChanged += OnCoordinatorPropertyChanged;

        _window = new MainWindow(_coordinator, _startWithWindows, OnStartupToggleRequested);
        // The window is created after the theme manager, so seed its DWM title-bar mode from the
        // theme actually applied (Live theme changes arrive through OnThemeChanged).
        _window.ApplyTitleBarTheme(_themeManager?.IsDark == true);
        _tray = CreateTray();
        UpdateTrayState();

        try
        {
            SystemEvents.SessionEnding += OnSessionEnding;
        }
        catch (Exception ex)
        {
            // Losing session-ending notification is not worth failing startup over.
            AppLog.Write($"订阅系统关机事件失败：{ex.GetType().Name}: {ex.Message}");
        }

        _coordinator.Start();

        if (startMinimized)
        {
            // Autostart: tray only, no window.
            AppLog.Write("以 --minimized 启动：只显示托盘图标，不显示设置窗口");
        }
        else
        {
            ShowSettings();
        }
    }

    private static string BuildStartupCommand()
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            // Environment.ProcessPath is always set for a normal apphost; fall back to the app folder
            // rather than writing a bogus Run value.
            exePath = Path.Combine(AppContext.BaseDirectory, FallbackExeName);
        }

        return $"\"{exePath}\" {MinimizedArg}";
    }

    private static bool HasArg(string[] args, string value)
    {
        if (args is null)
        {
            return false;
        }

        foreach (var arg in args)
        {
            if (string.Equals(arg, value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void ExitWithCode(int exitCode)
    {
        // Set Environment.ExitCode as well as Shutdown(exitCode): the exit helper's 0/2 result is part
        // of the uninstall contract and must survive regardless of how the WPF entry point is generated.
        Environment.ExitCode = exitCode;
        Current.Shutdown(exitCode);
    }

    // ---------------------------------------------------------------------
    // Single instance helpers
    // ---------------------------------------------------------------------

    /// <summary>
    /// Signals the running instance to show its window. Retries briefly because a user double-click can
    /// race the first instance's startup (the ShowWindow event is created a few milliseconds after the
    /// mutex is taken). A second --minimized instance never calls this.
    /// </summary>
    private static bool SignalShowWindow()
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(ShowWindowEventName, out var handle))
                {
                    using (handle)
                    {
                        handle.Set();
                    }

                    return true;
                }
            }
            catch (Exception)
            {
                // Retry; the caller logs when every attempt failed.
            }

            Thread.Sleep(100);
        }

        return false;
    }

    /// <summary>
    /// Signals the running instance to exit and waits up to 10 seconds for it to release the
    /// single-instance mutex. Returns true when no instance is running, the instance exited (or was
    /// killed, abandoning the mutex), and false on timeout. The exit event handle is kept alive while
    /// waiting so a first instance that is still creating its listener cannot miss a request made
    /// during its startup (an AutoReset event set before a wait stays signaled for the first waiter).
    /// </summary>
    private static bool RequestRunningInstanceExit()
    {
        // No instance owns the single-instance mutex: nothing to signal, already stopped. Checking
        // first also avoids creating/setting the exit event for a no-op invocation.
        try
        {
            using var existing = Mutex.OpenExisting(SingleInstanceMutexName);
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return true;
        }
        catch (Exception ex)
        {
            // Fall through to the signalling + wait path, which reports the real outcome (2 on failure).
            AppLog.Write($"检查运行中的实例失败：{ex.GetType().Name}: {ex.Message}");
        }

        EventWaitHandle? exitEvent = null;
        try
        {
            exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitRequestEventName, out _);
            exitEvent.Set();
        }
        catch (Exception ex)
        {
            AppLog.Write($"发送退出信号失败：{ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            using var mutex = Mutex.OpenExisting(SingleInstanceMutexName);
            return mutex.WaitOne(TimeSpan.FromSeconds(ExitWaitSeconds));
        }
        catch (AbandonedMutexException)
        {
            // The running instance was terminated without releasing the mutex: it is gone.
            return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            // The instance exited between the existence check and opening the mutex: already stopped.
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write($"等待运行中的实例退出失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
        finally
        {
            try
            {
                exitEvent?.Dispose();
            }
            catch
            {
                // Best-effort.
            }
        }
    }

    /// <summary>
    /// Background listener that waits on the ShowWindow and ExitRequest events at the same time and
    /// marshals each signal to the UI thread (ShowSettings / ExitApp). It runs until exit or until the
    /// stop event wakes it during resource release.
    /// </summary>
    private void StartInstanceListener()
    {
        var showEvent = _showEvent;
        var exitEvent = _exitEvent;
        var stopEvent = _listenerStop;
        if (showEvent is null || exitEvent is null || stopEvent is null)
        {
            return;
        }

        var thread = new Thread(() =>
        {
            var handles = new WaitHandle[] { showEvent, exitEvent, stopEvent };
            try
            {
                while (true)
                {
                    var signaled = WaitHandle.WaitAny(handles);
                    if (signaled == 0)
                    {
                        Dispatcher.BeginInvoke(new Action(ShowSettings));
                    }
                    else if (signaled == 1)
                    {
                        Dispatcher.BeginInvoke(new Action(ExitApp));
                        return;
                    }
                    else
                    {
                        return;
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                // The app is releasing the single-instance handles.
            }
            catch (Exception ex)
            {
                AppLog.Write($"单实例事件监听异常：{ex.GetType().Name}: {ex.Message}");
            }
        })
        {
            IsBackground = true,
            Name = "BTAudioBridge.InstanceListener",
        };

        _instanceListener = thread;
        thread.Start();
    }

    /// <summary>
    /// Stops the listener and releases the named events and the mutex. Disposing the owned mutex from
    /// the thread that owns it releases it; that release is what the <c>--exit</c> helper waits for.
    /// Idempotent; called by the orderly exit and as an OnExit fallback.
    /// </summary>
    private void ReleaseInstanceResources()
    {
        try
        {
            _listenerStop?.Set();
        }
        catch
        {
            // Best-effort wake-up.
        }

        var listener = _instanceListener;
        _instanceListener = null;
        if (listener is not null && listener.IsAlive && !ReferenceEquals(Thread.CurrentThread, listener))
        {
            try
            {
                listener.Join(TimeSpan.FromSeconds(1));
            }
            catch
            {
                // Best-effort join: the listener is a background thread.
            }
        }

        _showEvent?.Dispose();
        _showEvent = null;
        _exitEvent?.Dispose();
        _exitEvent = null;
        _listenerStop?.Dispose();
        _listenerStop = null;

        var mutex = _mutex;
        _mutex = null;
        if (mutex is not null)
        {
            try
            {
                // Owned by this (UI) thread; disposing releases it and unblocks the --exit helper.
                mutex.Dispose();
            }
            catch
            {
                // Best-effort; OnExit runs again through the same idempotent path.
            }
        }
    }

    // ---------------------------------------------------------------------
    // Tray / window wiring
    // ---------------------------------------------------------------------

    private TrayIcon CreateTray()
    {
        var trayImage = LoadTrayIcon();
        try
        {
            return new TrayIcon(trayImage, OnTrayOpen, OnTrayDisconnectAll, OnTrayStartupChanged, OnTrayOpenLog, OnTrayExit);
        }
        catch
        {
            // TrayIcon owns the icon only if construction succeeded; dispose it when construction failed.
            trayImage.Dispose();
            throw;
        }
    }

    private static Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(path))
            {
                // Ask for the small-icon size so the tray gets a sharp 16/20/24px frame at the current DPI.
                return new Drawing.Icon(path, Forms.SystemInformation.SmallIconSize);
            }

            AppLog.Write($"托盘图标不存在（{path}），改用系统默认图标");
        }
        catch (Exception ex)
        {
            AppLog.Write($"加载托盘图标失败：{ex.GetType().Name}: {ex.Message}，改用系统默认图标");
        }

        // Clone so TrayIcon can own and dispose it without touching the shared SystemIcons instance.
        return (Drawing.Icon)Drawing.SystemIcons.Application.Clone();
    }

    private void OnCoordinatorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_exiting)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(UpdateTrayState));
            }
            catch (Exception ex)
            {
                AppLog.Write($"调度托盘状态更新失败：{ex.GetType().Name}: {ex.Message}");
            }

            return;
        }

        UpdateTrayState();
    }

    private void UpdateTrayState()
    {
        if (_tray is null || _coordinator is null)
        {
            return;
        }

        try
        {
            _tray.Update(_coordinator.CanDisconnectAll, _startWithWindows, _coordinator.TrayTooltip);
        }
        catch (Exception ex)
        {
            AppLog.Write($"更新托盘状态失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnStartupToggleRequested(bool enabled)
    {
        // Called from the settings window's 开机自启 toggle (UI thread). SetStartupEnabled reads the state
        // actually in effect, updates settings/tray and calls window.SetStartupState(actual), so a
        // blocked registry write snaps the toggle back instead of lying.
        SetStartupEnabled(enabled);
    }

    private void OnTrayOpen()
    {
        ShowSettings();
    }

    private void OnTrayDisconnectAll()
    {
        if (!Dispatcher.CheckAccess())
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(OnTrayDisconnectAll));
            }
            catch (Exception ex)
            {
                AppLog.Write($"调度全部断开失败：{ex.GetType().Name}: {ex.Message}");
            }

            return;
        }

        if (_exiting || _coordinator is null)
        {
            return;
        }

        _ = DisconnectAllFromTrayAsync();
    }

    private async Task DisconnectAllFromTrayAsync()
    {
        try
        {
            AppLog.Write("托盘：全部断开");
            await _coordinator!.DisconnectAllAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write($"全部断开失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnTrayStartupChanged(bool enabled)
    {
        if (!Dispatcher.CheckAccess())
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(() => OnTrayStartupChanged(enabled)));
            }
            catch (Exception ex)
            {
                AppLog.Write($"调度开机自启切换失败：{ex.GetType().Name}: {ex.Message}");
            }

            return;
        }

        SetStartupEnabled(enabled);
    }

    private void OnTrayOpenLog()
    {
        OpenLog();
    }

    private void OnTrayExit()
    {
        ExitApp();
    }

    // ---------------------------------------------------------------------
    // Orderly exit
    // ---------------------------------------------------------------------

    private async Task ExitCoreAsync()
    {
        AppLog.Write("开始退出");

        try
        {
            try
            {
                SystemEvents.SessionEnding -= OnSessionEnding;
            }
            catch
            {
                // Best-effort.
            }

            // Order matters: ShutdownAsync may wait for an in-flight connect, so it runs first and is
            // awaited to completion before the tray/window are torn down or the dispatcher is shut
            // down. Awaiting on the UI thread keeps the dispatcher pumping the coordinator's marshalled
            // UI updates, so this cannot deadlock with auto-connect loops.
            if (_coordinator is not null)
            {
                try
                {
                    await _coordinator.ShutdownAsync();
                }
                catch (Exception ex)
                {
                    AppLog.Write($"退出时断开设备失败：{ex.GetType().Name}: {ex.Message}");
                }
            }

            if (_tray is not null)
            {
                try
                {
                    _tray.Dispose();
                }
                catch (Exception ex)
                {
                    AppLog.Write($"移除托盘图标失败：{ex.GetType().Name}: {ex.Message}");
                }

                _tray = null;
            }

            if (_window is not null)
            {
                var window = _window;
                _window = null;
                try
                {
                    window.AllowClose();
                    window.Close();
                }
                catch (Exception ex)
                {
                    AppLog.Write($"关闭设置窗口失败：{ex.GetType().Name}: {ex.Message}");
                }
            }

            DisposeServices();
        }
        catch (Exception ex)
        {
            AppLog.Write($"退出清理出错：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try
            {
                _settings?.Save();
            }
            catch (Exception ex)
            {
                AppLog.Write($"退出时保存设置失败：{ex.GetType().Name}: {ex.Message}");
            }

            AppLog.Write("退出清理完成");

            try
            {
                ReleaseInstanceResources();
            }
            catch (Exception ex)
            {
                AppLog.Write($"释放单实例资源失败：{ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                Shutdown(0);
            }
            catch (Exception ex)
            {
                AppLog.Write($"关闭应用失败：{ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Unsubscribes the theme manager from <see cref="SystemEvents.UserPreferenceChanged"/>. Called from
    /// <see cref="OnExit"/> (every exit path) and idempotent; a null manager (helper/second instance or
    /// a startup failure before theme initialization) is a no-op.
    /// </summary>
    private void DisposeThemeManager()
    {
        var themeManager = _themeManager;
        _themeManager = null;
        if (themeManager is null)
        {
            return;
        }

        try
        {
            themeManager.ThemeChanged -= OnThemeChanged;
            themeManager.Dispose();
        }
        catch (Exception ex)
        {
            AppLog.Write($"释放主题管理器失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Mirrors a live system theme change onto window chrome that WPF does not theme through resources
    /// (the DWM title bar). <see cref="ThemeManager"/> raises this on the UI thread; the marshal is a
    /// defensive fallback. Window creation seeds the same state from <see cref="ThemeManager.IsDark"/>.
    /// </summary>
    private void OnThemeChanged(bool dark)
    {
        if (_exiting)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(() => OnThemeChanged(dark)));
            }
            catch (Exception ex)
            {
                AppLog.Write($"调度标题栏主题更新失败：{ex.GetType().Name}: {ex.Message}");
            }

            return;
        }

        try
        {
            _window?.ApplyTitleBarTheme(dark);
        }
        catch (Exception ex)
        {
            AppLog.Write($"更新标题栏主题失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void DisposeServices()
    {
        var coordinator = _coordinator;
        _coordinator = null;
        if (coordinator is not null)
        {
            try
            {
                // Unsubscribes events and releases auto-connect loops; ShutdownAsync already disconnected.
                coordinator.Dispose();
            }
            catch (Exception ex)
            {
                AppLog.Write($"释放协调器失败：{ex.GetType().Name}: {ex.Message}");
            }
        }

        var volume = _volume;
        _volume = null;
        if (volume is not null)
        {
            try
            {
                volume.Dispose();
            }
            catch (Exception ex)
            {
                AppLog.Write($"释放音量服务失败：{ex.GetType().Name}: {ex.Message}");
            }
        }

        var audio = _audio;
        _audio = null;
        if (audio is not null)
        {
            try
            {
                audio.Dispose();
            }
            catch (Exception ex)
            {
                AppLog.Write($"释放音频服务失败：{ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    // ---------------------------------------------------------------------
    // Crash and session-ending handling
    // ---------------------------------------------------------------------

    private void OnDispatcherUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Log the full exception (type, message, stack) and keep the tray process alive: the user can
        // still open the window/log and exit cleanly instead of the icon disappearing without a trace.
        // No modal prompt here on purpose: a dialog raised from this handler could block the orderly
        // shutdown path (and automated smoke runs) if the same fault recurs.
        AppLog.Write($"未处理的 UI 异常：{e.Exception}");
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        // Non-UI / fatal exceptions cannot be recovered; make sure they are in the log before the
        // runtime terminates the process.
        var detail = e.ExceptionObject?.ToString() ?? "(no exception object)";
        AppLog.Write($"未处理的异常（IsTerminating={e.IsTerminating}）：{detail}");
    }

    private void OnSessionEnding(object? sender, SessionEndingEventArgs e)
    {
        try
        {
            AppLog.Write("系统正在关机/注销：保存设置并开始退出清理");

            // System shutdown does not wait long for handlers. Persist immediately (settings are also
            // saved on every change) and start the orderly cleanup on the UI thread without blocking
            // the system event thread: ExitCoreAsync cancels auto-connect loops, disconnects devices,
            // saves settings and removes the tray icon. If Windows ends the process first, at least the
            // settings are already on disk and no connection state was lost.
            try
            {
                _settings?.Save();
            }
            catch (Exception ex)
            {
                AppLog.Write($"关机前保存设置失败：{ex.GetType().Name}: {ex.Message}");
            }

            ExitApp();
        }
        catch (Exception ex)
        {
            AppLog.Write($"关机/注销清理失败：{ex.GetType().Name}: {ex.Message}");
        }
    }
}
