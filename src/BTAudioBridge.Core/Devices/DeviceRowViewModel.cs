using System;
using System.ComponentModel;
using BTAudioBridge.Core.Audio;
using BTAudioBridge.Core.Models;
using BTAudioBridge.Core.Text;

namespace BTAudioBridge.Core.Devices;

/// <summary>
/// One row in the settings window: a device's connection status, auto-connect switch and desired
/// loopback volume and A2DP endpoint gain. The view model has no callbacks into the coordinator; the UI
/// binds one-way and its code-behind calls <see cref="DeviceCoordinator"/> commands. All property changes
/// are made on the UI thread (the coordinator guarantees this), so no locking is needed here.
/// </summary>
public sealed class DeviceRowViewModel : INotifyPropertyChanged
{
    private DeviceStatus _status = DeviceStatus.Disconnected;
    private string? _detail;
    private bool _autoConnect;
    private int _volumePercent;
    private double _gainDb;
    private bool _isVolumeWarning;

    /// <summary>
    /// Creates a row. <paramref name="volumePercent"/> is clamped to 0..100 and
    /// <paramref name="gainDb"/> is normalized through <see cref="AudioGain.Normalize"/>.
    /// </summary>
    public DeviceRowViewModel(string id, string name, bool autoConnect, int volumePercent, double gainDb = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(name);
        Id = id;
        Name = name;
        _autoConnect = autoConnect;
        _volumePercent = ClampPercent(volumePercent);
        _gainDb = AudioGain.Normalize(gainDb);
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Bluetooth A2DP sink device id.</summary>
    public string Id { get; }

    /// <summary>Display name reported by Windows.</summary>
    public string Name { get; }

    /// <summary>Current lifecycle status.</summary>
    public DeviceStatus Status => _status;

    /// <summary>Optional failure/status detail shown instead of the default status text.</summary>
    public string? Detail => _detail;

    /// <summary>Whether auto-connect is enabled for this device (driven by <see cref="DeviceCoordinator.SetAutoConnect"/>).</summary>
    public bool AutoConnect => _autoConnect;

    /// <summary>Desired loopback volume in percent (0..100).</summary>
    public int VolumePercent => _volumePercent;

    /// <summary>Desired A2DP endpoint gain in dB (0..24, 0.5 dB steps).</summary>
    public double GainDb => _gainDb;

    /// <summary>
    /// True while the volume service reports that the desired volume/gain are not in effect yet (no
    /// matching loopback session, or the mapped session could not be applied yet).
    /// </summary>
    public bool IsVolumeWarning => _isVolumeWarning;

    /// <summary>Localized status line. Uses <see cref="Detail"/> when present, otherwise the default for the status.</summary>
    public string StatusText => _detail ?? UiText.DefaultStatusText(_status);

    /// <summary>Localized primary button caption.</summary>
    public string PrimaryActionText => UiText.DefaultPrimaryActionText(_status);

    /// <summary>Whether a live connection exists (a failed disconnect still counts as connected).</summary>
    public bool IsConnected => _status is DeviceStatus.Connected or DeviceStatus.DisconnectFailed;

    /// <summary>Whether a connect/reconnect operation is in progress.</summary>
    public bool IsBusy => _status is DeviceStatus.Connecting or DeviceStatus.Reconnecting;

    /// <summary>Whether the "reconnect" (↻) affordance should be shown.</summary>
    public bool CanReconnect => IsConnected;

    /// <summary>Whether the primary button can be clicked.</summary>
    public bool CanUsePrimaryAction => !IsBusy && _status != DeviceStatus.Unsupported;

    /// <summary>
    /// Applies a new status and optional detail, then raises change notifications for the status and
    /// every derived property. A blank detail is treated as no detail (the default text is used).
    /// </summary>
    public void ApplyStatus(DeviceStatus status, string? detail = null)
    {
        var normalizedDetail = string.IsNullOrWhiteSpace(detail) ? null : detail;
        var statusChanged = _status != status;
        var detailChanged = !string.Equals(_detail, normalizedDetail, StringComparison.Ordinal);
        _status = status;
        _detail = normalizedDetail;

        if (statusChanged)
        {
            OnPropertyChanged(nameof(Status));
        }

        if (detailChanged)
        {
            OnPropertyChanged(nameof(Detail));
        }

        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(PrimaryActionText));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanReconnect));
        OnPropertyChanged(nameof(CanUsePrimaryAction));
    }

    /// <summary>Sets or clears the volume-mapping warning. Raises a notification only when the value changes.</summary>
    public void SetVolumeWarning(bool warning)
    {
        if (_isVolumeWarning == warning)
        {
            return;
        }

        _isVolumeWarning = warning;
        OnPropertyChanged(nameof(IsVolumeWarning));
    }

    /// <summary>Clamps <paramref name="percent"/> to 0..100 and updates the row.</summary>
    public void SetVolumePercent(int percent)
    {
        var clamped = ClampPercent(percent);
        if (_volumePercent == clamped)
        {
            return;
        }

        _volumePercent = clamped;
        OnPropertyChanged(nameof(VolumePercent));
    }

    /// <summary>
    /// Normalizes <paramref name="gainDb"/> through <see cref="AudioGain.Normalize"/> and updates the
    /// row. Raises a notification only when the normalized value changes.
    /// </summary>
    public void SetGainDb(double gainDb)
    {
        var normalized = AudioGain.Normalize(gainDb);
        if (_gainDb == normalized)
        {
            return;
        }

        _gainDb = normalized;
        OnPropertyChanged(nameof(GainDb));
    }

    /// <summary>Sets the auto-connect switch value. Raises a notification only when the value changes.</summary>
    public void SetAutoConnect(bool enabled)
    {
        if (_autoConnect == enabled)
        {
            return;
        }

        _autoConnect = enabled;
        OnPropertyChanged(nameof(AutoConnect));
    }

    private static int ClampPercent(int percent) => Math.Clamp(percent, 0, 100);

    private void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
