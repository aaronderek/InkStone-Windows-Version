using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace InkStone.App.Native;

/// <summary>
/// Centralized owner-window HWND resolver and RAII topmost-suspension wrapper for all WinRT
/// <see cref="FileOpenPicker"/> and <see cref="FileSavePicker"/> invocations (Issue #29).
/// </summary>
internal static class ModalPickerHost
{
    public static nint ResolveOwnerHwnd(UIElement? source = null, Window? fallback = null)
    {
        if (source?.XamlRoot?.ContentIslandEnvironment is { } env)
        {
            nint fromElement = Win32Interop.GetWindowFromWindowId(env.AppWindowId);
            if (fromElement != 0) return fromElement;
        }

        Window? owner = fallback ?? App.MainWindowInstance;
        if (owner != null)
        {
            try
            {
                nint fromWindow = SwapChainPanelInterop.GetWindowHandle(owner);
                if (fromWindow != 0) return fromWindow;
            }
            catch
            {
                // Fallback window may already be closed.
            }
        }

        return 0;
    }

    public static async Task<StorageFile?> PickSingleFileAsync(
        FileOpenPicker picker,
        UIElement? source = null,
        Window? fallback = null)
    {
        InitializePicker(picker, source, fallback);
        using var _ = TopmostWindowRegistry.SuspendTopmost();
        return await picker.PickSingleFileAsync();
    }

    public static async Task<IReadOnlyList<StorageFile>> PickMultipleFilesAsync(
        FileOpenPicker picker,
        UIElement? source = null,
        Window? fallback = null)
    {
        InitializePicker(picker, source, fallback);
        using var _ = TopmostWindowRegistry.SuspendTopmost();
        return await picker.PickMultipleFilesAsync();
    }

    public static async Task<StorageFile?> PickSaveFileAsync(
        FileSavePicker picker,
        UIElement? source = null,
        Window? fallback = null)
    {
        InitializePicker(picker, source, fallback);
        using var _ = TopmostWindowRegistry.SuspendTopmost();
        return await picker.PickSaveFileAsync();
    }

    private static void InitializePicker(object picker, UIElement? source, Window? fallback)
    {
        nint hwnd = ResolveOwnerHwnd(source, fallback);
        if (hwnd != 0)
        {
            InitializeWithWindow.Initialize(picker, hwnd);
        }
    }

    // Resolve only a path. Recovery authorizes and validates the document after the
    // picker returns, before creating or replacing anything at the chosen destination.
    public static async Task<string?> PickRecoveryCopyPathAsync(Window owner)
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(owner.AppWindow.Id)
        {
            SuggestedFileName = "恢复画稿",
            DefaultFileExtension = ".inkstone",
            ShowOverwritePrompt = true,
        };
        picker.FileTypeChoices.Add("砚绘画稿 (.inkstone)", [".inkstone"]);
        using var suspension = TopmostWindowRegistry.SuspendTopmost();
        return (await picker.PickSaveFileAsync())?.Path;
    }
}
