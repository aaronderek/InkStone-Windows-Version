using System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using InkStone.App.Shortcuts;
using InkStone.App.Views;

namespace InkStone.App.WhatsNew;

/// <summary>
/// Singleton lifecycle controller for <see cref="WhatsNewWindow"/>. Enforces crash-safe
/// persist-before-show on automatic startup gating and chapter-1 reset on manual Help menu replay.
/// </summary>
public sealed class WhatsNewWindowController : IDisposable
{
    private readonly WhatsNewState _state;
    private readonly IShortcutDisplayProvider? _shortcutDisplayProvider;
    private readonly string? _assetBaseDirectory;
    private WhatsNewWindow? _window;
    private bool _disposed;

    public WhatsNewWindowController(
        WhatsNewState? state = null,
        IShortcutDisplayProvider? shortcutDisplayProvider = null,
        string? assetBaseDirectory = null)
    {
        _state = state ?? new WhatsNewState();
        _shortcutDisplayProvider = shortcutDisplayProvider;
        _assetBaseDirectory = assetBaseDirectory;
    }

    public WhatsNewState State => _state;
    public bool IsVisible => _window != null;
    public WhatsNewWindow? ActiveWindow => _window;
    public bool? ForceReduceMotionForTesting { get; set; }

    /// <summary>
    /// Automatic startup entry point: checks version gate, atomically persists
    /// <c>lastSeenWhatsNewVersion = "1.2.0"</c> BEFORE creating or activating the window, and shows
    /// the singleton guide from Chapter 1.
    /// </summary>
    public bool PresentIfNeeded(
        Window? anchorWindow,
        ElementTheme requestedTheme,
        Action? onOpenShortcutSettings,
        string currentVersion = WhatsNewState.CurrentVersion)
    {
        if (_disposed) return false;
        return _state.TryPresentIfNeeded(
            () => Show(replay: true, anchorWindow, requestedTheme, onOpenShortcutSettings),
            currentVersion);
    }

    /// <summary>
    /// Shows (or focuses the single open instance of) the What's New window. When
    /// <paramref name="replay"/> is <see langword="true"/> (Help menu replay or initial launch),
    /// always resets back to Chapter 1.
    /// </summary>
    public void Show(
        bool replay,
        Window? anchorWindow,
        ElementTheme requestedTheme,
        Action? onOpenShortcutSettings)
    {
        if (_disposed) return;

        if (_window != null)
        {
            _window.ForceReduceMotionForTesting = ForceReduceMotionForTesting;
            if (replay)
            {
                _window.RefreshContext(anchorWindow, requestedTheme, onOpenShortcutSettings);
            }
            else
            {
                _window.UpdateTheme(requestedTheme);
            }

            if (_window.AppWindow.Presenter is OverlappedPresenter presenter &&
                presenter.State == OverlappedPresenterState.Minimized)
            {
                presenter.Restore();
            }

            _window.Activate();
            return;
        }

        var window = new WhatsNewWindow(
            anchorWindow,
            requestedTheme,
            _shortcutDisplayProvider,
            onOpenShortcutSettings,
            _assetBaseDirectory,
            _state)
        {
            ForceReduceMotionForTesting = ForceReduceMotionForTesting,
        };

        window.Closed += OnActiveWindowClosed;
        _window = window;
        window.Activate();
    }

    public void UpdateTheme(ElementTheme requestedTheme)
    {
        _window?.UpdateTheme(requestedTheme);
    }

    public void CloseIfOpen()
    {
        var window = _window;
        if (window == null) return;
        _window = null;
        window.Closed -= OnActiveWindowClosed;
        try
        {
            window.Close();
        }
        catch { }
    }

    private void OnActiveWindowClosed(object sender, WindowEventArgs args)
    {
        if (sender is WhatsNewWindow closedWindow)
        {
            closedWindow.Closed -= OnActiveWindowClosed;
            if (ReferenceEquals(_window, closedWindow))
            {
                _window = null;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseIfOpen();
    }
}
