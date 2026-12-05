using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using InkStone.App.Controls;
using InkStone.App.Native;
using InkStone.App.Shortcuts;
using InkStone.App.Shortcuts.Win32;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.ViewManagement;

namespace InkStone.App.Views;

/// <summary>
/// Non-modal Fluent Design 2 Shortcut Manager window:
///   - Static title "键盘快捷键" (never appends category suffix — Audit #40)
///   - Native Windows top-right Caption Buttons + Mica Alt with live solid fallback
///   - Virtualized ListView (ItemsStackPanel) preventing row/capsule GC leaks (#33-1 / C12)
///   - Hardware scan-code + AltGr + IME-suppressed recorder with idempotent teardown
/// </summary>
public sealed partial class ShortcutManagerWindow : Window
{
    private readonly ThemeSettings _themeSettings;
    private readonly UISettings _uiSettings = new();
    private readonly Win32ImeGuard _imeGuard = new();
    private readonly PointerEventHandler _outsideClickHandler;
    private Win32WindowKeyboardHook? _keyboardHook;
    private InputKeyboardSource? _islandKeyboard;
    private nint _hwnd;
    private bool _syncingUi;
    private bool _themeSettingsAttached;
    private bool _advancedEffectsSubscribed;
    private bool _closed;

    public ShortcutManagerViewModel ViewModel { get; }

    public ShortcutManagerWindow(Window owner, ElementTheme theme, ShortcutStore? store = null)
    {
        ViewModel = new ShortcutManagerViewModel(store ?? ShortcutStore.Shared);
        InitializeComponent();

        Title = ShortcutManagerViewModel.StaticWindowTitle;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(ShortcutTitleBar);
        if (AppWindowTitleBar.IsCustomizationSupported())
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;

        SwapChainPanelInterop.ApplyAppIcon(AppWindow);
        RootGrid.RequestedTheme = theme;

        // PerMonitorV2 DPI-scaled sizing (820x600 initial, 700x480 min) clamped inside target DisplayArea WorkArea.
        double scale = SwapChainPanelInterop.GetWindowDpiScale(owner);
        var workArea = DisplayArea.GetFromWindowId(owner.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int targetW = Math.Min(workArea.Width - 24, (int)Math.Round(820 * scale));
        int targetH = Math.Min(workArea.Height - 24, (int)Math.Round(600 * scale));
        targetW = Math.Max(Math.Min(workArea.Width, (int)Math.Round(700 * scale)), targetW);
        targetH = Math.Max(Math.Min(workArea.Height, (int)Math.Round(480 * scale)), targetH);

        int cx = Math.Clamp(
            owner.AppWindow.Position.X + (owner.AppWindow.Size.Width - targetW) / 2,
            workArea.X,
            Math.Max(workArea.X, workArea.X + workArea.Width - targetW));
        int cy = Math.Clamp(
            owner.AppWindow.Position.Y + (owner.AppWindow.Size.Height - targetH) / 2,
            workArea.Y,
            Math.Max(workArea.Y, workArea.Y + workArea.Height - targetH));
        AppWindow.MoveAndResize(new RectInt32(cx, cy, targetW, targetH));

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)Math.Round(700 * scale);
            presenter.PreferredMinimumHeight = (int)Math.Round(480 * scale);
        }

        _hwnd = SwapChainPanelInterop.GetWindowHandle(this);
        _themeSettings = ThemeSettings.CreateForWindowId(AppWindow.Id);
        _themeSettings.Changed += OnSystemPreferencesChanged;
        _themeSettingsAttached = true;
        AppWindow.Destroying += OnAppWindowDestroying;
        try
        {
            _uiSettings.AdvancedEffectsEnabledChanged += OnAdvancedEffectsChanged;
            _advancedEffectsSubscribed = true;
        }
        catch
        {
            _advancedEffectsSubscribed = false;
        }
        RootGrid.ActualThemeChanged += OnActualThemeChanged;

        _outsideClickHandler = new PointerEventHandler(RootGrid_PointerPressed);
        RootGrid.AddHandler(UIElement.PointerPressedEvent, _outsideClickHandler, handledEventsToo: true);
        RootGrid.Loaded += OnRootLoaded;

        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.AccessibilityAnnouncementRequested += RaiseNarratorAnnouncement;

        Activated += OnWindowActivated;
        Closed += OnWindowClosed;

        PopulatePresetCombo();
        SyncHeaderAndNavigation();
        ApplyBackdropAndCaptionColors();
    }

    internal void UpdateTheme(ElementTheme theme)
    {
        if (_closed) return;
        RootGrid.RequestedTheme = theme;
        ApplyBackdropAndCaptionColors();
    }

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        RootGrid.Loaded -= OnRootLoaded;
        if (_closed) return;

        // Hook Win32 SC_KEYMENU (while recording so Alt+Space can be recorded cleanly) + IME guard.
        _keyboardHook = new Win32WindowKeyboardHook(
            _hwnd,
            shouldSuppressAltSpace: () => ViewModel.IsRecording,
            shouldSuppressBareAltMenu: () => ViewModel.IsRecording,
            shouldSuppressIme: () => ViewModel.IsRecording,
            onFocusLost: () => DispatcherQueue.TryEnqueue(() => ViewModel.StopRecording()),
            onInputLanguageChanged: () => DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closed) ViewModel.ApplySearch(ViewModel.SearchQuery);
            }),
            imeGuard: _imeGuard);

        if (RootGrid.XamlRoot?.ContentIsland is { } island)
        {
            _islandKeyboard = InputKeyboardSource.GetForIsland(island);
            _islandKeyboard.KeyDown += OnIslandKeyDown;
            _islandKeyboard.KeyUp += OnIslandKeyUp;
            _islandKeyboard.SystemKeyDown += OnIslandKeyDown;
            _islandKeyboard.SystemKeyUp += OnIslandKeyUp;
        }
    }

    private void OnIslandKeyDown(InputKeyboardSource sender, KeyEventArgs args)
    {
        if (_closed) return;

        ushort scanCode = (ushort)args.KeyStatus.ScanCode;
        bool extended = args.KeyStatus.IsExtendedKey;
        var rawScan = WinScanCodeMap.NormalizeScanKey(scanCode, extended);
        uint msgTime = Win32KeyboardLayout.GetCurrentMessageTimeMs();
        bool hasAltGr = Win32KeyboardLayout.CurrentLayoutHasAltGr();

        if (ViewModel.IsRecording)
        {
            if (WinScanCodeMap.IsModifierKey(rawScan))
            {
                bool peeked = rawScan == WinScanCodeMap.LeftCtrl && hasAltGr &&
                    Win32WindowKeyboardHook.PeekNextRightAltAtSameTime(msgTime);
                ViewModel.Recorder.HandleKeyDown(rawScan, msgTime, hasAltGr, peeked);
                args.Handled = true;
                return;
            }

            var resolved = WinScanCodeMap.ResolveKey(scanCode, extended, (int)args.VirtualKey);
            if (resolved.HasValue)
            {
                ViewModel.Recorder.HandleKeyDown(resolved.Value, msgTime, hasAltGr);
                args.Handled = true;
            }
            return;
        }

        // Standard window keyboard shortcuts when NOT recording.
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        bool alt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (ctrl && !alt && args.VirtualKey == VirtualKey.F)
        {
            SearchBox.Focus(FocusState.Programmatic);
            args.Handled = true;
        }
        else if (ctrl && !alt && args.VirtualKey == VirtualKey.W)
        {
            args.Handled = true;
            Close();
        }
        else if (!ctrl && !alt && args.VirtualKey == VirtualKey.Escape && !HasOpenDialog())
        {
            if (!string.IsNullOrEmpty(SearchBox.Text))
            {
                SearchBox.Text = string.Empty;
            }
            else
            {
                Close();
            }
            args.Handled = true;
        }
    }

    private void OnIslandKeyUp(InputKeyboardSource sender, KeyEventArgs args)
    {
        if (_closed || !ViewModel.IsRecording) return;

        ushort scanCode = (ushort)args.KeyStatus.ScanCode;
        bool extended = args.KeyStatus.IsExtendedKey;
        var rawScan = WinScanCodeMap.NormalizeScanKey(scanCode, extended);
        uint msgTime = Win32KeyboardLayout.GetCurrentMessageTimeMs();
        bool hasAltGr = Win32KeyboardLayout.CurrentLayoutHasAltGr();

        if (WinScanCodeMap.IsModifierKey(rawScan))
        {
            ViewModel.Recorder.HandleKeyUp(rawScan, msgTime, hasAltGr);
            args.Handled = true;
            return;
        }

        var resolved = WinScanCodeMap.ResolveKey(scanCode, extended, (int)args.VirtualKey);
        if (resolved.HasValue)
        {
            ViewModel.Recorder.HandleKeyUp(resolved.Value, msgTime, hasAltGr);
            args.Handled = true;
        }
    }

    private bool HasOpenDialog() =>
        RootGrid.XamlRoot is { } root &&
        VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.Child is ContentDialog);

    private void OnSystemPreferencesChanged(ThemeSettings sender, object args) =>
        DispatcherQueue.TryEnqueue(ApplyBackdropAndCaptionColors);

    private void OnAdvancedEffectsChanged(UISettings sender, object args) =>
        DispatcherQueue.TryEnqueue(ApplyBackdropAndCaptionColors);

    private void OnActualThemeChanged(FrameworkElement sender, object args) =>
        ApplyBackdropAndCaptionColors();

    private void ApplyBackdropAndCaptionColors()
    {
        if (_closed) return;
        bool highContrast = _themeSettings.HighContrast;
        bool useMica = MicaController.IsSupported() && _uiSettings.AdvancedEffectsEnabled && !highContrast;

        if (useMica)
        {
            if (SystemBackdrop is not MicaBackdrop)
                SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
            RootGrid.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        else
        {
            if (SystemBackdrop is not null)
                SystemBackdrop = null;
            RootGrid.Background = ThemeResourceHelper.GetBrush(RootGrid, "ShortcutFallbackSurfaceBrush");
        }

        MainWindow.ApplyCaptionColors(AppWindow.TitleBar, RootGrid.ActualTheme, highContrast);
    }

    private void PopulatePresetCombo()
    {
        _syncingUi = true;
        try
        {
            PresetComboBox.Items.Clear();
            foreach (var preset in ShortcutActionMetadata.AllPresets)
            {
                PresetComboBox.Items.Add(new ComboBoxItem
                {
                    Content = preset.Title(),
                    Tag = preset,
                });
            }
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void SyncHeaderAndNavigation()
    {
        _syncingUi = true;
        try
        {
            // Enforce static title (#40).
            if (Title != ShortcutManagerViewModel.StaticWindowTitle)
                Title = ShortcutManagerViewModel.StaticWindowTitle;

            // Preset ComboBox selection + customized indicator.
            for (int i = 0; i < PresetComboBox.Items.Count; i++)
            {
                if (PresetComboBox.Items[i] is ComboBoxItem { Tag: ShortcutPresetId p } && p == ViewModel.ActivePreset)
                {
                    PresetComboBox.SelectedIndex = i;
                    break;
                }
            }
            CustomizedBadgePill.Visibility = ViewModel.HasCustomOverrides ? Visibility.Visible : Visibility.Collapsed;
            CustomizedBadgeText.Text = ViewModel.HasCustomOverrides ? $"已自定义 ({ViewModel.CustomOverrideCount})" : string.Empty;
            PresetSummaryText.Text = ViewModel.ActivePresetSummary;

            // Sidebar badges & visibility.
            BadgeAll.Value = ShortcutActionMetadata.AllActions.Length;
            BadgeCustomized.Value = ViewModel.CustomOverrideCount;
            BadgeCustomized.Visibility = ViewModel.CustomOverrideCount > 0 ? Visibility.Visible : Visibility.Collapsed;

            int conflictCount = ViewModel.ConflictActionCount;
            NavConflicts.Visibility = conflictCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            BadgeConflicts.Value = conflictCount;

            // Highlight matching sidebar filter (restores highlight after clearing search — Regression #33-7).
            string targetTag = ViewModel.SelectedFilter.WireKey;
            foreach (object obj in CategoryNav.MenuItems)
            {
                if (obj is NavigationViewItem item && item.Tag as string == targetTag)
                {
                    if (!ReferenceEquals(CategoryNav.SelectedItem, item))
                        CategoryNav.SelectedItem = item;
                    break;
                }
            }
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_closed) return;
        if (e.PropertyName == nameof(ShortcutManagerViewModel.IsRecording))
        {
            _imeGuard.SetSuppressed(_hwnd, ViewModel.IsRecording);
        }
        SyncHeaderAndNavigation();
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            ViewModel.StopRecording();
            _imeGuard.SetSuppressed(_hwnd, false);
        }
    }

    private void OnAppWindowDestroying(AppWindow sender, object args)
    {
        AppWindow.Destroying -= OnAppWindowDestroying;
        DetachThemeSettings();
    }

    private void DetachThemeSettings()
    {
        if (!_themeSettingsAttached) return;
        _themeSettingsAttached = false;
        _themeSettings.Changed -= OnSystemPreferencesChanged;
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (_closed) return;
        _closed = true;

        ViewModel.StopRecording();
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.AccessibilityAnnouncementRequested -= RaiseNarratorAnnouncement;
        ViewModel.Dispose();

        RootGrid.RemoveHandler(UIElement.PointerPressedEvent, _outsideClickHandler);
        RootGrid.ActualThemeChanged -= OnActualThemeChanged;
        if (_advancedEffectsSubscribed)
        {
            _advancedEffectsSubscribed = false;
            try { _uiSettings.AdvancedEffectsEnabledChanged -= OnAdvancedEffectsChanged; } catch { }
        }

        if (_islandKeyboard is not null)
        {
            var kb = _islandKeyboard;
            _islandKeyboard = null;
            try
            {
                kb.KeyDown -= OnIslandKeyDown;
                kb.KeyUp -= OnIslandKeyUp;
                kb.SystemKeyDown -= OnIslandKeyDown;
                kb.SystemKeyUp -= OnIslandKeyUp;
            }
            catch { }
        }

        _keyboardHook?.Dispose();
        _keyboardHook = null;
        _imeGuard.Dispose();
    }

    private void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!ViewModel.IsRecording) return;
        if (IsInsideActiveRecorderCapsule(e.OriginalSource as DependencyObject)) return;
        ViewModel.StopRecording();
    }

    private bool IsInsideActiveRecorderCapsule(DependencyObject? source)
    {
        var activeAction = ViewModel.Recorder.RecordingAction;
        if (!activeAction.HasValue) return false;

        DependencyObject? cur = source;
        while (cur is not null)
        {
            if (cur is ShortcutRecorderCapsule capsule)
                return capsule.BoundAction == activeAction.Value;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void RecorderCapsule_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is ShortcutRecorderCapsule capsule && !ReferenceEquals(capsule.ViewModel, ViewModel))
            capsule.ViewModel = ViewModel;
    }

    private void CategoryNav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncingUi) return;
        if (args.SelectedItem is NavigationViewItem { Tag: string tag })
        {
            if (!string.IsNullOrEmpty(SearchBox.Text))
            {
                _syncingUi = true;
                SearchBox.Text = string.Empty;
                _syncingUi = false;
                ViewModel.ApplySearch(string.Empty);
            }
            ViewModel.SelectFilter(ShortcutFilter.Parse(tag));
        }
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_syncingUi) return;
        ViewModel.ApplySearch(sender.Text);
        if (string.IsNullOrEmpty(sender.Text))
            SyncHeaderAndNavigation();
    }

    private async void PresetComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        if (PresetComboBox.SelectedItem is not ComboBoxItem { Tag: ShortcutPresetId target }) return;
        if (target == ViewModel.ActivePreset) return;

        ViewModel.StopRecording();

        if (ViewModel.HasCustomOverrides)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = $"切换到「{target.Title()}」？",
                Content = $"当前方案存在 {ViewModel.CustomOverrideCount} 项自定义快捷键修改，切换方案将清除这些修改。",
                PrimaryButtonText = "切换并清除修改",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                SyncHeaderAndNavigation();
                return;
            }
        }

        ViewModel.Store.ApplyPreset(target, clearOverrides: true);
        ShowStatus(InfoBarSeverity.Success, $"已切换至「{target.Title()}」快捷键方案。");
    }

    private void MoreActionsFlyout_Opening(object? sender, object e)
    {
        ViewModel.StopRecording();
    }

    private async void ExportPreset_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.StopRecording();
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = $"inkstone-shortcuts-{ViewModel.ActivePreset.WireId()}" };
            picker.FileTypeChoices.Add("砚绘快捷键方案 (.json)", [".json"]);
            var file = await ModalPickerHost.PickSaveFileAsync(picker, fallback: this);
            if (file is null || _closed) return;

            string json = ViewModel.Store.ExportJson();
            await File.WriteAllTextAsync(file.Path, json, new System.Text.UTF8Encoding(false));
            ShowStatus(InfoBarSeverity.Success, $"已导出快捷键方案至 {file.Name}");
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, $"导出失败：{ex.Message}");
        }
    }

    private async void ImportPreset_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.StopRecording();
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".json");
            var file = await ModalPickerHost.PickSingleFileAsync(picker, fallback: this);
            if (file is null || _closed) return;

            string json = await File.ReadAllTextAsync(file.Path);
            ViewModel.Store.ImportJson(json);
            ShowStatus(InfoBarSeverity.Success, $"已导入快捷键方案（{ViewModel.ActivePreset.Title()}）。");
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, ex.Message);
        }
    }

    private async void ResetAllPreset_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.StopRecording();
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = "恢复当前方案默认设置？",
            Content = $"将清除「{ViewModel.ActivePreset.Title()}」下的所有自定义修改，并恢复默认手势与数字键不透明度行为。",
            PrimaryButtonText = "恢复默认",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !_closed)
        {
            ViewModel.Store.ResetAllToActivePreset();
            ShowStatus(InfoBarSeverity.Informational, $"已恢复「{ViewModel.ActivePreset.Title()}」默认设置。");
        }
    }

    private void ResetRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ShortcutAction action })
            ViewModel.ResetAction(action);
    }

    private void ConflictReplace_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ShortcutAction action })
            ViewModel.ResolveConflictReplace(action);
    }

    private void ConflictSwap_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ShortcutAction action })
            ViewModel.ResolveConflictSwap(action);
    }

    private void FeedbackDismiss_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ShortcutAction action })
            ViewModel.DismissFeedback(action);
    }

    private void NavigateToZoom_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.NavigateToToolZoom();
        if (ViewModel.FindRow(ShortcutAction.ToolZoom) is { } zoomRow)
            ShortcutsListView.ScrollIntoView(zoomRow);
    }

    private void ShowStatus(InfoBarSeverity severity, string message)
    {
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;
    }

    private void RaiseNarratorAnnouncement(string message)
    {
        if (_closed || string.IsNullOrWhiteSpace(message)) return;
        try
        {
            var peer = FrameworkElementAutomationPeer.FromElement(RootGrid);
            peer?.RaiseNotificationEvent(
                AutomationNotificationKind.ActionCompleted,
                AutomationNotificationProcessing.ImportantMostRecent,
                message,
                "InkStoneShortcuts");
        }
        catch
        {
            // Automation peer unavailable in headless/non-UIA sessions.
        }
    }
}
