using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using InkStone.App.Shortcuts;
using InkStone.App.WhatsNew;

namespace InkStone.App;

public sealed partial class MainWindow
{
    private WhatsNewWindowController? _whatsNewController;
    private CancellationTokenSource? _whatsNewStartupCts;
    private Action? _whatsNewOpenShortcutsAction;
    private Func<Task>? _whatsNewStartupRecoveryGate;
    private bool _whatsNewInitialized;
    private bool _whatsNewStartupScheduled;
    private string[]? _whatsNewLaunchArgs;

    /// <summary>
    /// Configures the v1.2.0 What's New controller and schedules the crash-recovery-safe
    /// startup check once <c>WindowRootGrid</c> finishes its first frame.
    /// </summary>
    internal void InitializeWhatsNew(
        Action? onOpenShortcutSettings = null,
        IShortcutDisplayProvider? shortcutDisplayProvider = null,
        string[]? launchArgs = null,
        Func<Task>? startupRecoveryGate = null,
        WhatsNewState? state = null)
    {
        if (_whatsNewInitialized || _windowClosed) return;
        _whatsNewInitialized = true;

        _whatsNewOpenShortcutsAction = onOpenShortcutSettings;
        _whatsNewStartupRecoveryGate = startupRecoveryGate;
        _whatsNewLaunchArgs = launchArgs ?? Environment.GetCommandLineArgs();
        _whatsNewController = new WhatsNewWindowController(
            state: state,
            shortcutDisplayProvider: shortcutDisplayProvider ?? ShortcutStore.Shared);

        WindowRootGrid.Loaded += OnWhatsNewMainWindowLoaded;
    }

    /// <summary>
    /// Updates the callback invoked by Chapter 3's "打开快捷键管理…" button (for Phase 2B wiring).
    /// </summary>
    internal void SetWhatsNewShortcutManagerAction(Action? onOpenShortcutSettings)
    {
        _whatsNewOpenShortcutsAction = onOpenShortcutSettings;
    }

    /// <summary>
    /// Opens or focuses the singleton What's New window from "帮助 → 砚绘新特性", always resetting
    /// to Chapter 1.
    /// </summary>
    internal void ShowWhatsNewReplay(Action? onOpenShortcutSettings = null)
    {
        if (_windowClosed) return;

        EnsureWhatsNewController();
        Action? callback = onOpenShortcutSettings ?? _whatsNewOpenShortcutsAction ?? FallbackOpenShortcuts;
        _whatsNewController!.Show(
            replay: true,
            anchorWindow: this,
            requestedTheme: WindowRootGrid.RequestedTheme,
            onOpenShortcutSettings: callback);
    }

    /// <summary>
    /// Propagates live in-app theme changes ("视图 → 主题外观") to an open What's New window.
    /// </summary>
    internal void UpdateWhatsNewTheme(ElementTheme theme)
    {
        _whatsNewController?.UpdateTheme(theme);
    }

    /// <summary>
    /// Cancels any pending 180 ms startup trigger and closes/disposes the What's New controller
    /// cleanly during <see cref="MainWindow"/> teardown.
    /// </summary>
    internal void DisposeWhatsNew()
    {
        WindowRootGrid.Loaded -= OnWhatsNewMainWindowLoaded;

        var cts = _whatsNewStartupCts;
        _whatsNewStartupCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        _whatsNewController?.Dispose();
        _whatsNewController = null;
        _whatsNewOpenShortcutsAction = null;
        _whatsNewStartupRecoveryGate = null;
    }

    private void MenuWhatsNew_Click(object sender, RoutedEventArgs e)
    {
        ShowWhatsNewReplay();
    }

    private void OnWhatsNewMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        WindowRootGrid.Loaded -= OnWhatsNewMainWindowLoaded;
        if (_windowClosed || _whatsNewStartupScheduled) return;
        _whatsNewStartupScheduled = true;

        if (TryStartWhatsNewCaptureMode(_whatsNewLaunchArgs))
        {
            return;
        }

        if (WhatsNewSuppressionPolicy.ShouldSuppressAutoPresent(_whatsNewLaunchArgs))
        {
            return;
        }

        bool forceShow = WhatsNewSuppressionPolicy.HasForceShowFlag(_whatsNewLaunchArgs);

        // Yield at Low priority so MainWindow completes its first rendered frame before gating.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_windowClosed) return;
            _ = ScheduleAutoWhatsNewAfterRecoveryAsync(forceShow);
        });
    }

    private async Task ScheduleAutoWhatsNewAfterRecoveryAsync(bool forceShow)
    {
        if (_windowClosed) return;
        EnsureWhatsNewController();

        if (!forceShow && !_whatsNewController!.State.ShouldAutoPresent())
        {
            return;
        }

        _whatsNewStartupCts?.Cancel();
        _whatsNewStartupCts?.Dispose();
        _whatsNewStartupCts = new CancellationTokenSource();
        CancellationToken ct = _whatsNewStartupCts.Token;

        var gate = new WhatsNewStartupGate();
        bool ready = await gate.WaitUntilReadyAsync(
            isBlocked: IsWhatsNewStartupBlocked,
            pendingRecoveryTask: _whatsNewStartupRecoveryGate,
            delayMs: WhatsNewStartupGate.DefaultDelayMs,
            cancellationToken: ct);

        if (!ready || ct.IsCancellationRequested || _windowClosed)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_windowClosed || ct.IsCancellationRequested || IsWhatsNewStartupBlocked())
            {
                return;
            }

            EnsureWhatsNewController();
            Action callback = _whatsNewOpenShortcutsAction ?? FallbackOpenShortcuts;
            if (forceShow)
            {
                _whatsNewController!.State.MarkSeen();
                _whatsNewController.Show(
                    replay: true,
                    anchorWindow: this,
                    requestedTheme: WindowRootGrid.RequestedTheme,
                    onOpenShortcutSettings: callback);
            }
            else
            {
                _whatsNewController!.PresentIfNeeded(
                    anchorWindow: this,
                    requestedTheme: WindowRootGrid.RequestedTheme,
                    onOpenShortcutSettings: callback);
            }
        });
    }

    private bool IsWhatsNewStartupBlocked()
    {
        if (_windowClosed) return true;
        if (ViewModel.Session.IsRecovering || ViewModel.GalleryOperationPending || ViewModel.StartupRecoveryPromptActive) return true;
        if (!DispatcherQueue.HasThreadAccess) return false;

        var xamlRoot = WindowRootGrid.XamlRoot;
        if (xamlRoot == null) return true;

        return VisualTreeHelper
            .GetOpenPopupsForXamlRoot(xamlRoot)
            .Any(p => p.Child is ContentDialog);
    }

    private void EnsureWhatsNewController()
    {
        _whatsNewController ??= new WhatsNewWindowController(
            shortcutDisplayProvider: ShortcutStore.Shared);
    }

    private void FallbackOpenShortcuts()
    {
        ShowShortcutManager();
    }
}
