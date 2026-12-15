using System;
using System.Globalization;

namespace BTAudioBridge.Core.Audio;

/// <summary>
/// Range and normalization rules for the per-device A2DP endpoint gain in dB. Gains are limited to
/// <see cref="MinDb"/>..<see cref="MaxDb"/> in <see cref="StepDb"/> steps; callers normalize user input
/// and persisted values through <see cref="Normalize"/> before applying or storing them.
/// </summary>
public static class AudioGain
{
    /// <summary>Lowest supported gain in dB (no boost).</summary>
    public const double MinDb = 0d;

    /// <summary>Highest supported gain in dB.</summary>
    public const double MaxDb = 24d;

    /// <summary>Gain step in dB.</summary>
    public const double StepDb = 0.5d;

    /// <summary>
    /// Normalizes a dB value to a legal gain: NaN and infinity become <see cref="MinDb"/>, finite values
    /// are clamped to <see cref="MinDb"/>..<see cref="MaxDb"/>, and the clamped value is rounded to the
    /// nearest <see cref="StepDb"/> multiple (midpoints away from zero).
    /// </summary>
    public static double Normalize(double db)
    {
        if (double.IsNaN(db) || double.IsInfinity(db))
        {
            return MinDb;
        }

        var clamped = Math.Clamp(db, MinDb, MaxDb);
        var rounded = Math.Round(clamped / StepDb, MidpointRounding.AwayFromZero) * StepDb;

        // Normalize negative zero (for example from -0.0) so display and persistence only ever see 0.0.
        return rounded == 0d ? MinDb : rounded;
    }

    /// <summary>
    /// Formats a gain as a normalized dB value with one decimal place and a dot decimal separator
    /// (for example <c>"8.5"</c>), independent of the current culture.
    /// </summary>
    public static string Format(double db)
    {
        return Normalize(db).ToString("0.0", CultureInfo.InvariantCulture);
    }
}
