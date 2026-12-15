using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace BTAudioBridge.Converters;

/// <summary>
/// Maps a boolean to <see cref="Visibility.Visible"/> / <see cref="Visibility.Collapsed"/>. The default
/// instance (true → visible) is used for the per-row "↻" button and the volume warning; an instance with
/// <see cref="Invert"/> set to true (false → visible) drives the empty state while the device list is
/// shown for <c>HasDevices</c>. Only one-way bindings are used, so <see cref="ConvertBack"/> is not
/// supported and asks the binding to ignore the write.
/// </summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    /// <summary>When true, <c>true</c> maps to collapsed and <c>false</c> maps to visible.</summary>
    public bool Invert { get; set; }

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var flag = value is true;
        if (Invert)
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        // Every use is a one-way visibility binding; there is no meaningful value to write back.
        return Binding.DoNothing;
    }
}
