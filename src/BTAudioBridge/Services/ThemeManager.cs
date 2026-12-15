using System;
using System.Globalization;
using System.Windows;
using BTAudioBridge.Core.Logging;
using Microsoft.Win32;

namespace BTAudioBridge.Services;

/// <summary>
/// Follows the Windows "default app mode" (设置 → 个性化 → 颜色 → 选择默认应用模式) by swapping the
/// application's merged theme dictionary between <c>Theme/Light.xaml</c> and <c>Theme/Dark.xaml</c>.
/// The preference is read from
/// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize\AppsUseLightTheme</c>
/// (missing or 1 = light, 0 = dark; read failures and unknown values fall back to light) and re-read
/// whenever <see cref="SystemEvents.UserPreferenceChanged"/> fires. <see cref="Initialize"/> applies the
/// current theme immediately (App.xaml ships Light.xaml as the static default) and subscribes;
/// <see cref="Dispose"/> unsubscribes. Dictionary changes are marshalled to the UI thread; the
/// SystemEvents callback never throws into the event thread.
/// </summary>
public sealed class ThemeManager : IDisposable
{
    internal const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    internal const string AppsUseLightThemeValueName = "AppsUseLightTheme";

    // Pack URIs so the dictionaries resolve no matter where the call originates (App.xaml uses the
    // equivalent relative Source="Theme/..." form).
    private const string LightDictionarySource = "pack://application:,,,/BTAudioBridge;component/Theme/Light.xaml";
    private const string DarkDictionarySource = "pack://application:,,,/BTAudioBridge;component/Theme/Dark.xaml";

    private bool _subscribed;
    private bool _disposed;

    /// <summary>Whether the dark theme dictionary is currently applied (false = light, the default).</summary>
    public bool IsDark { get; private set; }

    /// <summary>
    /// Raised on the UI thread after the applied theme changes (dark = true for Dark.xaml). The app uses
    /// it to update window chrome that WPF does not theme through resources (the DWM dark title bar).
    /// Subscriber exceptions are logged and never break theme switching.
    /// </summary>
    public event Action<bool>? ThemeChanged;

    /// <summary>
    /// Reads the current app-mode preference from HKCU. Missing values, non-numeric values and read
    /// failures are treated as light; only an explicit 0 selects the dark theme.
    /// </summary>
    public static bool IsSystemDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath, writable: false);
            var raw = key?.GetValue(AppsUseLightThemeValueName);
            switch (raw)
            {
                case int value:
                    return value == 0;
                case long longValue:
                    return longValue == 0;
                case string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed):
                    return parsed == 0;
                default:
                    return false;
            }
        }
        catch (Exception ex)
        {
            // A registry read problem must never block startup or theme switching; stay on light.
            AppLog.Write($"读取系统主题失败：{ex.GetType().Name}: {ex.Message}，使用浅色主题");
            return false;
        }
    }

    /// <summary>
    /// Applies the current system theme and starts following preference changes. Safe to call once;
    /// failures are logged and leave the static Light.xaml default in place.
    /// </summary>
    public void Initialize()
    {
        if (_disposed)
        {
            return;
        }

        ApplyTheme(IsSystemDarkTheme());

        try
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            _subscribed = true;
        }
        catch (Exception ex)
        {
            // Losing live theme updates is not worth failing startup over; the initial theme is applied.
            AppLog.Write($"订阅系统主题变化失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Stops following system preference changes. Idempotent; safe to call during shutdown even when
    /// <see cref="Initialize"/> was never called.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (!_subscribed)
        {
            return;
        }

        _subscribed = false;
        try
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        }
        catch (Exception ex)
        {
            AppLog.Write($"取消订阅系统主题变化失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// SystemEvents raises this on its own thread, so re-reading the registry and swapping dictionaries
    /// happen on the UI thread. The event can fire for unrelated preference changes; re-reading is cheap
    /// and <see cref="ApplyTheme"/> does nothing when the desired dictionary is already applied.
    /// </summary>
    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        try
        {
            if (app.Dispatcher.CheckAccess())
            {
                ApplyTheme(IsSystemDarkTheme());
            }
            else
            {
                app.Dispatcher.BeginInvoke(new Action(() => ApplyTheme(IsSystemDarkTheme())));
            }
        }
        catch (Exception ex)
        {
            // Includes dispatcher-shutdown races; theme following is best-effort.
            AppLog.Write($"切换系统主题失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Ensures the application's merged dictionaries contain the requested theme dictionary. The new
    /// dictionary is added before the old one is removed so every DynamicResource has a value at all
    /// times, and the replacement happens synchronously on the UI thread before the next render.
    /// </summary>
    private void ApplyTheme(bool dark)
    {
        if (_disposed)
        {
            return;
        }

        var app = Application.Current;
        if (app is null)
        {
            IsDark = dark;
            return;
        }

        try
        {
            var merged = app.Resources.MergedDictionaries;
            ResourceDictionary? current = null;
            foreach (var dictionary in merged)
            {
                if (IsThemeDictionary(dictionary))
                {
                    current = dictionary;
                    break;
                }
            }

            if (current is not null && MatchesTheme(current, dark))
            {
                var unchanged = IsDark == dark;
                IsDark = dark;
                if (!unchanged)
                {
                    RaiseThemeChanged(dark);
                }

                return;
            }

            var replacement = new ResourceDictionary
            {
                Source = new Uri(dark ? DarkDictionarySource : LightDictionarySource, UriKind.Absolute),
            };

            // Add first, then remove: adding the new dictionary at the end makes its keys take
            // precedence while the old one is still present, so no DynamicResource ever resolves to
            // nothing mid-swap.
            merged.Add(replacement);
            if (current is not null)
            {
                merged.Remove(current);
            }

            IsDark = dark;
            AppLog.Write($"主题：{(dark ? "深色" : "浅色")}");
            RaiseThemeChanged(dark);
        }
        catch (Exception ex)
        {
            // Keep whatever dictionary is currently loaded; the next preference change retries.
            AppLog.Write($"应用系统主题失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool IsThemeDictionary(ResourceDictionary dictionary)
    {
        var source = dictionary.Source?.OriginalString;
        if (string.IsNullOrEmpty(source))
        {
            return false;
        }

        return source.EndsWith("Light.xaml", StringComparison.OrdinalIgnoreCase)
            || source.EndsWith("Dark.xaml", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesTheme(ResourceDictionary dictionary, bool dark)
    {
        var source = dictionary.Source?.OriginalString ?? string.Empty;
        return dark
            ? source.EndsWith("Dark.xaml", StringComparison.OrdinalIgnoreCase)
            : source.EndsWith("Light.xaml", StringComparison.OrdinalIgnoreCase);
    }

    private void RaiseThemeChanged(bool dark)
    {
        var handlers = ThemeChanged;
        if (handlers is null)
        {
            return;
        }

        try
        {
            handlers(dark);
        }
        catch (Exception ex)
        {
            // A window-chrome update must never break the theme swap.
            AppLog.Write($"通知主题变化失败：{ex.GetType().Name}: {ex.Message}");
        }
    }
}
