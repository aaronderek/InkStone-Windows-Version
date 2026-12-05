using System;
using Microsoft.UI.Windowing;
using InkStone.App.Models;

namespace InkStone.App.Native;

/// <summary>
/// Process-wide registry of windows that may set <see cref="OverlappedPresenter.IsAlwaysOnTop"/>
/// (such as a pinned ReferenceImageWindow). Suspends topmost state across modal system file
/// pickers so Win32 PickerHost dialogs are never covered or have clicks swallowed (Issue #29).
/// </summary>
internal static class TopmostWindowRegistry
{
    private static readonly TopmostSuspensionCoordinator<AppWindow> Coordinator = new();

    public static void Register(AppWindow appWindow, Func<bool> isPinned)
    {
        ArgumentNullException.ThrowIfNull(appWindow);
        ArgumentNullException.ThrowIfNull(isPinned);
        Coordinator.Register(appWindow, isPinned, topmost => SetTopmost(appWindow, topmost));
    }

    public static void Unregister(AppWindow? appWindow)
    {
        if (appWindow != null)
        {
            Coordinator.Unregister(appWindow);
        }
    }

    public static IDisposable SuspendTopmost() => Coordinator.Suspend();

    public static void ApplyPinPreference(AppWindow appWindow) => Coordinator.ApplyPinPreference(appWindow);

    private static void SetTopmost(AppWindow appWindow, bool topmost)
    {
        try
        {
            if (appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = topmost;
            }
        }
        catch
        {
            // Window may already be destroying/closed while a modal picker is active.
        }
    }
}
