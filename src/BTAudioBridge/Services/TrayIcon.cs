using System;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace BTAudioBridge.Services;

/// <summary>
/// Thin wrapper around the WinForms <see cref="Forms.NotifyIcon"/>: one tray icon with the fixed
/// right-click menu (打开设置 / 全部断开 / 开机自启 / 打开日志 / 退出) and left-click to open settings.
/// The class owns the supplied <see cref="Drawing.Icon"/> and the menu; <see cref="Dispose"/> removes
/// the icon from the notification area first and then releases everything. Callbacks are invoked on
/// the thread that created the tray (the UI thread for this app); exceptions in the callbacks are the
/// caller's responsibility. <see cref="Update"/> only touches the menu/Tooltip, never throws for a
/// normal tooltip, and is safe to call repeatedly.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const string DefaultTooltip = "蓝牙声桥";
    private const int MaxTooltipLength = 63;

    private readonly Drawing.Icon _icon;
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly Forms.ToolStripMenuItem _openItem;
    private readonly Forms.ToolStripMenuItem _disconnectAllItem;
    private readonly Forms.ToolStripMenuItem _startupItem;
    private readonly Forms.ToolStripMenuItem _openLogItem;
    private readonly Forms.ToolStripMenuItem _exitItem;
    private readonly Drawing.Font? _defaultItemFont;

    private readonly Action _onOpen;
    private readonly Action _onDisconnectAll;
    private readonly Action<bool> _onStartupChanged;
    private readonly Action _onOpenLog;
    private readonly Action _onExit;

    private bool _disposed;

    /// <summary>
    /// Creates the tray icon and its context menu.
    /// </summary>
    /// <param name="icon">Tray icon image. Ownership transfers to this instance: it is disposed by <see cref="Dispose"/>.</param>
    /// <param name="onOpen">Left click or "打开设置".</param>
    /// <param name="onDisconnectAll">"全部断开".</param>
    /// <param name="onStartupChanged">"开机自启" toggled; receives the new checked state requested by the user.</param>
    /// <param name="onOpenLog">"打开日志".</param>
    /// <param name="onExit">"退出".</param>
    public TrayIcon(
        Drawing.Icon icon,
        Action onOpen,
        Action onDisconnectAll,
        Action<bool> onStartupChanged,
        Action onOpenLog,
        Action onExit)
    {
        ArgumentNullException.ThrowIfNull(icon);
        ArgumentNullException.ThrowIfNull(onOpen);
        ArgumentNullException.ThrowIfNull(onDisconnectAll);
        ArgumentNullException.ThrowIfNull(onStartupChanged);
        ArgumentNullException.ThrowIfNull(onOpenLog);
        ArgumentNullException.ThrowIfNull(onExit);

        _icon = icon;
        _onOpen = onOpen;
        _onDisconnectAll = onDisconnectAll;
        _onStartupChanged = onStartupChanged;
        _onOpenLog = onOpenLog;
        _onExit = onExit;

        _openItem = new Forms.ToolStripMenuItem("打开设置");
        _disconnectAllItem = new Forms.ToolStripMenuItem("全部断开") { Enabled = false };
        _startupItem = new Forms.ToolStripMenuItem("开机自启") { CheckOnClick = true };
        _openLogItem = new Forms.ToolStripMenuItem("打开日志");
        _exitItem = new Forms.ToolStripMenuItem("退出");

        _openItem.Click += OnOpenClicked;
        _disconnectAllItem.Click += OnDisconnectAllClicked;
        _startupItem.Click += OnStartupClicked;
        _openLogItem.Click += OnOpenLogClicked;
        _exitItem.Click += OnExitClicked;

        // “打开设置”是默认项：加粗表示，不依赖选中态。
        var menuFont = Drawing.SystemFonts.MenuFont;
        if (menuFont is not null)
        {
            _defaultItemFont = new Drawing.Font(menuFont, Drawing.FontStyle.Bold);
            _openItem.Font = _defaultItemFont;
        }

        _menu = new Forms.ContextMenuStrip
        {
            ShowImageMargin = false,
            ShowCheckMargin = true,
        };
        _menu.Items.AddRange(new Forms.ToolStripItem[]
        {
            _openItem,
            _disconnectAllItem,
            _startupItem,
            _openLogItem,
            new Forms.ToolStripSeparator(),
            _exitItem,
        });

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _icon,
            Text = DefaultTooltip,
            Visible = true,
            ContextMenuStrip = _menu,
        };
        _notifyIcon.MouseClick += OnNotifyIconMouseClick;
    }

    /// <summary>
    /// Synchronizes the menu state and Tooltip with the coordinator/settings: "全部断开" Enabled,
    /// "开机自启" Checked and the tray tooltip text. Call on the UI thread.
    /// </summary>
    public void Update(bool canDisconnectAll, bool startWithWindows, string tooltip)
    {
        if (_disposed)
        {
            return;
        }

        _disconnectAllItem.Enabled = canDisconnectAll;
        _startupItem.Checked = startWithWindows;

        var text = string.IsNullOrWhiteSpace(tooltip) ? DefaultTooltip : tooltip.Trim();
        if (text.Length > MaxTooltipLength)
        {
            text = text.Substring(0, MaxTooltipLength);
        }

        _notifyIcon.Text = text;
    }

    /// <summary>
    /// Hides the notification-area icon, detaches the event handlers and releases the menu, font,
    /// NotifyIcon and the icon supplied to the constructor. Idempotent.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // Remove the icon from the notification area before disposing it; disposing an icon that is
        // still on the tray would leave an empty/garbled slot behind.
        try
        {
            _notifyIcon.Visible = false;
        }
        catch
        {
            // Best-effort: a missing notification area must not break shutdown.
        }

        _notifyIcon.MouseClick -= OnNotifyIconMouseClick;
        _openItem.Click -= OnOpenClicked;
        _disconnectAllItem.Click -= OnDisconnectAllClicked;
        _startupItem.Click -= OnStartupClicked;
        _openLogItem.Click -= OnOpenLogClicked;
        _exitItem.Click -= OnExitClicked;

        try
        {
            _notifyIcon.ContextMenuStrip = null;
            _notifyIcon.Dispose();
        }
        catch
        {
            // Best-effort cleanup; the process is on its way out.
        }

        try
        {
            _menu.Dispose();
        }
        catch
        {
            // Best-effort cleanup.
        }

        try
        {
            _defaultItemFont?.Dispose();
        }
        catch
        {
            // Best-effort cleanup.
        }

        try
        {
            _icon.Dispose();
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private void OnNotifyIconMouseClick(object? sender, Forms.MouseEventArgs e)
    {
        // Left click opens/focuses settings. Right click is handled by the ContextMenuStrip.
        if (e.Button == Forms.MouseButtons.Left)
        {
            _onOpen();
        }
    }

    private void OnOpenClicked(object? sender, EventArgs e) => _onOpen();

    private void OnDisconnectAllClicked(object? sender, EventArgs e) => _onDisconnectAll();

    private void OnStartupClicked(object? sender, EventArgs e) => _onStartupChanged(_startupItem.Checked);

    private void OnOpenLogClicked(object? sender, EventArgs e) => _onOpenLog();

    private void OnExitClicked(object? sender, EventArgs e) => _onExit();
}
