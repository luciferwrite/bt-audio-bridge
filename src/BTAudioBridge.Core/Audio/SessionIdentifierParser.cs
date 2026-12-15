using System;

namespace BTAudioBridge.Core.Audio;

/// <summary>
/// Extracts the capture endpoint GUID that an A2DP loopback session identifier appends as
/// <c>%b{GUID}</c>, and rebuilds the capture endpoint ID that Core Audio expects from that GUID.
/// </summary>
public static class SessionIdentifierParser
{
    private const string Marker = "%b{";
    private const int GuidLength = 36;
    private const string CaptureEndpointPrefix = "{0.0.1.00000000}.{";

    /// <summary>
    /// Parses the capture endpoint GUID from the trailing <c>%b{GUID}</c> of
    /// <paramref name="sessionIdentifier"/>. The last marker is used, and the string must end with
    /// exactly <c>%b{</c> + 36-character GUID + <c>}</c>; the GUID must parse and must not be
    /// <see cref="Guid.Empty"/>. Null, empty, and malformed identifiers return false without throwing.
    /// </summary>
    public static bool TryGetCaptureEndpointGuid(string? sessionIdentifier, out Guid guid)
    {
        guid = Guid.Empty;
        if (string.IsNullOrEmpty(sessionIdentifier))
        {
            return false;
        }

        var markerIndex = sessionIdentifier.LastIndexOf(Marker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return false;
        }

        // The marker through the closing brace must be the entire tail: %b{ + 36 chars + }.
        if (sessionIdentifier.Length - markerIndex != Marker.Length + GuidLength + 1
            || sessionIdentifier[sessionIdentifier.Length - 1] != '}')
        {
            return false;
        }

        var guidText = sessionIdentifier.Substring(markerIndex + Marker.Length, GuidLength);
        if (!Guid.TryParse(guidText, out var parsed) || parsed == Guid.Empty)
        {
            return false;
        }

        guid = parsed;
        return true;
    }

    /// <summary>
    /// Builds the capture endpoint ID for <paramref name="guid"/> in the form
    /// <c>{0.0.1.00000000}.{guid}</c>, with the GUID in lowercase <c>D</c> format.
    /// </summary>
    public static string BuildCaptureEndpointId(Guid guid)
    {
        return CaptureEndpointPrefix + guid.ToString("D") + "}";
    }
}
