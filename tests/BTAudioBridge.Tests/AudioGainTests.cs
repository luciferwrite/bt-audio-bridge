using System;
using System.Globalization;
using BTAudioBridge.Core.Audio;

namespace BTAudioBridge.Tests;

public static class AudioGainTests
{
    public static void Register(TestRunner t)
    {
        t.Add("gain.constants", () =>
        {
            Assert.Equal(0d, AudioGain.MinDb);
            Assert.Equal(24d, AudioGain.MaxDb);
            Assert.Equal(0.5d, AudioGain.StepDb);
        });

        t.Add("gain.normalize-invalid-and-clamps", () =>
        {
            Assert.Equal(0d, AudioGain.Normalize(double.NaN));
            Assert.Equal(0d, AudioGain.Normalize(double.PositiveInfinity));
            Assert.Equal(0d, AudioGain.Normalize(double.NegativeInfinity));
            Assert.Equal(0d, AudioGain.Normalize(-1d));
            Assert.Equal(0d, AudioGain.Normalize(-0.01d));
            Assert.Equal(24d, AudioGain.Normalize(24.7d));
            Assert.Equal(24d, AudioGain.Normalize(24.5d));
            Assert.Equal(24d, AudioGain.Normalize(100d));
            Assert.Equal("0.0", AudioGain.Normalize(-0d).ToString("0.0", CultureInfo.InvariantCulture));
        });

        t.Add("gain.normalize-half-step-away-from-zero", () =>
        {
            Assert.Equal(0d, AudioGain.Normalize(0d));
            Assert.Equal(0d, AudioGain.Normalize(0.24d));
            Assert.Equal(0.5d, AudioGain.Normalize(0.25d)); // midpoint, away from zero
            Assert.Equal(0.5d, AudioGain.Normalize(0.4d));
            Assert.Equal(0d, AudioGain.Normalize(0.2d));
            Assert.Equal(7.5d, AudioGain.Normalize(7.3d));
            Assert.Equal(8d, AudioGain.Normalize(8.2d));
            Assert.Equal(8.5d, AudioGain.Normalize(8.25d)); // midpoint, away from zero
            Assert.Equal(8d, AudioGain.Normalize(8.01d));
            Assert.Equal(8.5d, AudioGain.Normalize(8.49d));
            Assert.Equal(9d, AudioGain.Normalize(8.75d));
            Assert.Equal(8.5d, AudioGain.Normalize(8.5d));
            Assert.Equal(23.5d, AudioGain.Normalize(23.74d));
            Assert.Equal(24d, AudioGain.Normalize(23.75d));
        });

        t.Add("gain.format-invariant", () =>
        {
            var previous = CultureInfo.CurrentCulture;
            try
            {
                // A culture where the decimal separator is a comma proves the invariant output.
                CultureInfo.CurrentCulture = new CultureInfo("de-DE");
                Assert.Equal("0.0", AudioGain.Format(0d));
                Assert.Equal("0.5", AudioGain.Format(0.5d));
                Assert.Equal("8.5", AudioGain.Format(8.5d));
                Assert.Equal("12.0", AudioGain.Format(12d));
                Assert.Equal("24.0", AudioGain.Format(24d));
                Assert.Equal("8.5", AudioGain.Format(8.3d)); // display value is normalized too
                Assert.Equal("0.0", AudioGain.Format(-1d));
                Assert.Equal("0.0", AudioGain.Format(double.NaN));
                Assert.Equal("0.0", AudioGain.Format(-0d)); // negative zero must not display as "-0.0"
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        });
    }
}
