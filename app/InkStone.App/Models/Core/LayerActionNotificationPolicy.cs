using System;
using System.Collections.Generic;
using InkStone.App.Native;

namespace InkStone.App.Models;

/// <summary>
/// Pure WinUI-free notification resolution helper for native layer-merge and rasterize
/// actions. Bridges FFI error status codes (<see cref="InkStatus"/>) and thread-local
/// diagnostic strings (<see cref="InkStoneNative.GetLastError"/>) onto the UI toast channel
/// while preventing duplicate notifications when the engine already queued the same text.
/// </summary>
public static class LayerActionNotificationPolicy
{
    private static readonly string[] UnsupportedPrefixes =
    [
        "不支持的操作:",
        "不支持的操作：",
    ];

    /// <summary>
    /// Formats a native FFI error message for user-facing toast display.
    /// For <see cref="InkStatus.ErrUnsupported"/>, strips the generic <c>InkError::Unsupported</c>
    /// prefix so actionable guidance from the engine reads cleanly.
    /// </summary>
    public static string? FormatErrorForNotification(InkStatus status, string? nativeError)
    {
        if (status == InkStatus.Ok || string.IsNullOrWhiteSpace(nativeError))
        {
            return null;
        }

        string trimmed = nativeError.Trim();
        if (status == InkStatus.ErrUnsupported)
        {
            foreach (string prefix in UnsupportedPrefixes)
            {
                if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
                {
                    string detail = trimmed[prefix.Length..].TrimStart();
                    if (detail.Length > 0)
                    {
                        return detail;
                    }
                }
            }
        }

        return trimmed;
    }

    /// <summary>
    /// Returns the error toast that should be emitted after draining native notifications,
    /// or <see langword="null"/> when the operation succeeded or the message was already
    /// surfaced by <paramref name="drainedNotifications"/>.
    /// </summary>
    public static string? SelectErrorNotification(
        InkStatus status,
        string? nativeError,
        IReadOnlyCollection<string>? drainedNotifications,
        string? fallbackMessage = null)
    {
        if (status == InkStatus.Ok)
        {
            return null;
        }

        string? formatted = FormatErrorForNotification(status, nativeError);
        string? rawTrimmed = string.IsNullOrWhiteSpace(nativeError) ? null : nativeError.Trim();

        if (formatted != null)
        {
            if (drainedNotifications != null)
            {
                foreach (string existing in drainedNotifications)
                {
                    if (string.Equals(existing, formatted, StringComparison.Ordinal) ||
                        (rawTrimmed != null && string.Equals(existing, rawTrimmed, StringComparison.Ordinal)))
                    {
                        return null;
                    }
                }
            }

            return formatted;
        }

        if (drainedNotifications != null && drainedNotifications.Count > 0)
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(fallbackMessage) ? null : fallbackMessage.Trim();
    }
}
