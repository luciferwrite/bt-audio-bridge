using System;

namespace BTAudioBridge.Core.Audio;

/// <summary>
/// Matches a capture endpoint's connected-to device ID against the requested A2DP sink device ID.
/// Core Audio prefixes the endpoint path with a rendering endpoint token (for example <c>{2}.</c>)
/// and reports the Bluetooth path in lower case, so only the suffix is compared.
/// </summary>
public static class AudioDeviceMatcher
{
    /// <summary>
    /// True when both IDs are non-empty and <paramref name="connectedToDeviceId"/> ends with
    /// <paramref name="sinkDeviceId"/> using ordinal, case-insensitive comparison. Neither value is
    /// trimmed or otherwise normalized, and no fuzzy or prefix matching is performed.
    /// </summary>
    public static bool EndsWithDeviceId(string? connectedToDeviceId, string? sinkDeviceId)
    {
        return !string.IsNullOrEmpty(connectedToDeviceId)
            && !string.IsNullOrEmpty(sinkDeviceId)
            && connectedToDeviceId.EndsWith(sinkDeviceId, StringComparison.OrdinalIgnoreCase);
    }
}
