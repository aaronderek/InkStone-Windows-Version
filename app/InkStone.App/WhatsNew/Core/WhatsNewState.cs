using System;
using System.IO;

namespace InkStone.App.WhatsNew;

/// <summary>
/// Version-gated What's New presentation state machine with crash-safe persist-before-show semantics
/// and an optional "don't show automatically" user preference (PR #38 refined).
/// </summary>
public sealed class WhatsNewState
{
    // Intentionally gates on the major.minor feature release series ("1.2.0") so patch releases
    // like v1.2.1 do not re-prompt users who already saw the 1.2 What's New guide.
    public const string CurrentVersion = "1.2.0";
    public const string DisplayVersion = "1.2";
    public const string VersionBadgeText = "v1.2.0";
    public const string StorageKeyName = "lastSeenWhatsNewVersion";
    public const string AutoPresentDisabledKeyName = "autoPresentDisabled";

    private readonly IWhatsNewStateStore _store;
    private string? _lastSeenVersion;
    private bool _autoPresentDisabled;
    private string? _markedSeenInSessionVersion;
    private Exception? _readError;

    public Exception? LastWriteError { get; private set; }

    public WhatsNewState(IWhatsNewStateStore? store = null)
    {
        _store = store ?? new FileWhatsNewStateStore();
        Reload();
    }

    /// <summary>
    /// Reloads cached state from the backing store.
    /// </summary>
    public void Reload()
    {
        try
        {
            var persisted = _store.ReadState();
            _lastSeenVersion = string.IsNullOrWhiteSpace(persisted.LastSeenVersion)
                ? null
                : persisted.LastSeenVersion.Trim();
            _autoPresentDisabled = persisted.AutoPresentDisabled;
            _readError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _readError = ex;
        }
    }

    private bool HasReadableState()
    {
        if (_readError != null) Reload();
        return _readError == null;
    }

    public string? LastSeenVersion => _lastSeenVersion ?? _markedSeenInSessionVersion;

    /// <summary>
    /// True when the user opted out of automatic startup What's New presentation.
    /// Manual replay from "帮助 → 砚绘新特性" and <c>--force-whats-new</c> remain unaffected.
    /// </summary>
    public bool AutoPresentDisabled => _autoPresentDisabled;

    public bool ShouldAutoPresent(string currentVersion = CurrentVersion) => ShouldPresent(currentVersion);

    public bool ShouldPresent(string currentVersion = CurrentVersion)
    {
        if (!HasReadableState() || _autoPresentDisabled)
        {
            return false;
        }
        if (string.Equals(_markedSeenInSessionVersion, currentVersion, StringComparison.Ordinal))
        {
            return false;
        }
        return !string.Equals(_lastSeenVersion, currentVersion, StringComparison.Ordinal);
    }

    /// <summary>
    /// Persists <paramref name="version"/> alongside the stored <see cref="AutoPresentDisabled"/>
    /// preference immediately (flushed to disk) so a crash or forced kill while viewing the window
    /// never triggers duplicate prompts on the next launch and never wipes the opt-out flag.
    /// </summary>
    public bool MarkSeen(string version = CurrentVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        string normalized = version.Trim();
        _markedSeenInSessionVersion = normalized;
        if (!HasReadableState())
        {
            LastWriteError = _readError;
            return false;
        }
        LastWriteError = null;
        try
        {
            var updated = _store.UpdateState(new(LastSeenVersion, _autoPresentDisabled),
                current => current with { LastSeenVersion = normalized });
            _autoPresentDisabled = updated.AutoPresentDisabled;
            _lastSeenVersion = normalized;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastWriteError = ex;
            return false;
        }
    }

    /// <summary>
    /// Updates and persists the "don't show What's New automatically" preference as a full state
    /// snapshot. On I/O or permission failure, reverts the cached flag and returns
    /// <see langword="false"/> with a localized user-facing error message instead of throwing.
    /// </summary>
    public bool TrySetAutoPresentDisabled(bool disabled, out string? error)
    {
        error = null;
        const string saveError = "无法保存新特性显示偏好，请检查本地配置目录的读写权限。";
        if (!HasReadableState())
        {
            LastWriteError = _readError;
            error = saveError;
            return false;
        }

        try
        {
            var updated = _store.UpdateState(new(LastSeenVersion, _autoPresentDisabled),
                current => current with { AutoPresentDisabled = disabled });
            _lastSeenVersion = updated.LastSeenVersion;
            _autoPresentDisabled = disabled;
            LastWriteError = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastWriteError = ex;
            error = saveError;
            return false;
        }
    }

    public void Reset()
    {
        _lastSeenVersion = null;
        _autoPresentDisabled = false;
        _markedSeenInSessionVersion = null;
        _readError = null;
        LastWriteError = null;
        _store.Reset();
    }

    /// <summary>
    /// Crash-safe gating entrypoint: writes <c>lastSeenWhatsNewVersion</c> BEFORE invoking
    /// <paramref name="presentWindow"/> so even a failure or process termination during window
    /// creation leaves the version marked seen.
    /// </summary>
    public bool TryPresentIfNeeded(Action presentWindow, string currentVersion = CurrentVersion)
    {
        ArgumentNullException.ThrowIfNull(presentWindow);
        if (!ShouldPresent(currentVersion))
        {
            return false;
        }

        MarkSeen(currentVersion);
        presentWindow();
        return true;
    }
}
