using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Microsoft.UI.System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using InkStone.App.Models;
using InkStone.App.Native;
using InkStone.App.Views;
using InkStone.App.WhatsNew;

namespace InkStone.App;

public sealed partial class MainWindow : Window
{
    public StudioViewModel ViewModel { get; }
    private readonly ThemeSettings _themeSettings;
    private readonly SemaphoreSlim _penModeChange = new(1);
    private bool _themeSettingsSubscribed;
    private bool _windowClosed;
    private bool _forceClose;
    private bool _closePromptInProgress;
    private bool _isFullscreen;
    private ReferenceImageWindow? _referenceImage;
    private Task? _startupRecoveryTask;
    private bool _startupRecoveryScheduled;
    private readonly bool _skipStartupRecovery;
    private int _lastRefineExpand;
    private float _lastRefineFeather;

    public MainWindow(StudioViewModel viewModel, bool runDemoStrokes = false)
    {
        InitializeComponent();
        ViewModel = viewModel;
        string[] launchArgs = Environment.GetCommandLineArgs();
        _skipStartupRecovery = ShouldSkipStartupRecovery(runDemoStrokes, launchArgs);
        var vaultDialogs = new GalleryVaultDialogs(this, new GalleryVault());
        ViewModel.EnsureGalleryVaultAsync = hasLocked => vaultDialogs.EnsureConfiguredAsync(hasLocked);
        ViewModel.VerifyGalleryVaultAsync = reason => vaultDialogs.UnlockAsync(reason);
        ViewModel.ConfigureGalleryVaultAsync = hasLocked => vaultDialogs.ManageAsync(hasLocked);

        Title = "砚绘 InkStone";
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        SwapChainPanelInterop.ApplyAppIcon(AppWindow);

        // DPI-aware initial window size matching macOS (1376 x 910 DIPs clamped to display work area)
        double scale = SwapChainPanelInterop.GetWindowDpiScale(this);
        var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        int maxW = Math.Max(900, displayArea.WorkArea.Width - 36);
        int maxH = Math.Max(680, displayArea.WorkArea.Height - 48);
        int targetW = Math.Min((int)Math.Round(1376 * scale), maxW);
        int targetH = Math.Min((int)Math.Round(910 * scale), maxH);
        AppWindow.Resize(new SizeInt32(targetW, targetH));

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)Math.Round(850 * scale);
            presenter.PreferredMinimumHeight = (int)Math.Round(650 * scale);
        }

        // Center window on display work area
        int cx = displayArea.WorkArea.X + Math.Max(0, (displayArea.WorkArea.Width - targetW) / 2);
        int cy = displayArea.WorkArea.Y + Math.Max(0, (displayArea.WorkArea.Height - targetH) / 2);
        AppWindow.Move(new PointInt32(cx, cy));

        var (screenW, screenH) = SwapChainPanelInterop.GetPrimaryDisplayPixels(this);
        ViewModel.RefreshTemplates(screenW, screenH);

        Studio.Initialize(ViewModel, this);
        Studio.CanvasControl.NativePenFailed += RestoreDefaultPenAfterFailure;
        Studio.NativeUiPenFailed += RestoreDefaultPenAfterFailure;
        WindowRootGrid.Loaded += RestorePenCompatibility;
        Studio.ReferenceImageRequested += ShowReferenceImage;
        Gallery.ViewModel = ViewModel;

        _themeSettings = ThemeSettings.CreateForWindowId(AppWindow.Id);
        _themeSettings.Changed += OnSystemThemeChanged;
        _themeSettingsSubscribed = true;
        WindowRootGrid.ActualThemeChanged += (_, _) => ApplyTitleBarCaptionColors();
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        }
        ApplyTitleBarCaptionColors();

        ViewModel.StateSynced += SyncChrome;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.ShowNewCanvasDialogRequested += () => _ = ShowNewCanvasDialogAsync(editMode: false);
        ViewModel.ShowCanvasPropertiesDialogRequested += () => _ = ShowNewCanvasDialogAsync(editMode: true);
        ViewModel.ShowExportDialogRequested += () => _ = ShowExportDialogAsync();
        ViewModel.ShowOpenFileDialogRequested += () => _ = ShowOpenFilePickerAsync();
        ViewModel.ShowSaveAsDialogRequested += () => _ = ShowSaveAsPickerAsync();
        ViewModel.ShowRefineSelectionDialogRequested += () => _ = ShowRefineSelectionDialogAsync();
        ViewModel.ShowShortcutsDialogRequested += ShowShortcutManager;
        ViewModel.FocusGallerySearchRequested += () => Gallery.FocusSearch();

        Activated += (_, args) =>
        {
            bool active = args.WindowActivationState != WindowActivationState.Deactivated;
            OnWindowActivatedShortcuts(active);
            Studio.CanvasControl.SetWindowActive(active);
            if (active && ViewModel.IsGalleryVisible && !ViewModel.GalleryOperationPending)
            {
                ViewModel.RefreshGallery();
                Gallery.RefreshUI();
            }
        };

        AppWindow.Closing += OnAppWindowClosing;
        // Detach ThemeSettings BEFORE the Win32 HWND completes WM_NCDESTROY: in Windows App SDK
        // (Microsoft.UI.dll themesettings.cpp), calling ThemeSettings.Changed -= inside Window.Closed
        // invokes DetachWindowFeature on an already-destroyed HWND, throwing E_FAIL (0x80004005)
        // across a noexcept boundary -> std::terminate() -> 0xC0000409 (FAST_FAIL_FATAL_APP_EXIT).
        AppWindow.Destroying += (_, _) => DetachThemeSettings();
        Closed += (_, _) =>
        {
            _windowClosed = true;
            DisposeWhatsNew();
            DisposeShortcuts();
            Studio.ClosePenInput();
            _referenceImage?.Close();
            Studio.CloseAllFloatingPanels();
            ViewModel.Dispose();
        };

        InitializeShortcuts();
        WindowRootGrid.Loaded += OnStartupRecoveryWindowLoaded;
        InitializeWhatsNew(
            onOpenShortcutSettings: ShowShortcutManager,
            launchArgs: launchArgs,
            startupRecoveryGate: EnsureStartupRecoveryStarted);
        SyncChrome();

        if (runDemoStrokes)
        {
            WindowRootGrid.Loaded += (_, _) =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    ViewModel.RunDemoBrushProof();
                    SyncChrome();
                });
            };
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StudioViewModel.IsGalleryVisible) && ViewModel.IsGalleryVisible)
        {
            _referenceImage?.Close();
            Studio.CloseAllFloatingPanels();
            Gallery.RefreshUI();
        }
        if (e.PropertyName is nameof(StudioViewModel.IsGalleryVisible)
            or nameof(StudioViewModel.DocumentTitle)
            or nameof(StudioViewModel.IsDocumentDirty)
            or nameof(StudioViewModel.IsInspectorVisible))
        {
            SyncChrome();
            if (e.PropertyName == nameof(StudioViewModel.IsGalleryVisible))
                UpdateImeSuppression();
        }
        if (e.PropertyName is nameof(StudioViewModel.EyedropperSampleSource)
            or nameof(StudioViewModel.IsTransparentForeground)
            or nameof(StudioViewModel.IsTransparentBackground)
            or nameof(StudioViewModel.TransparentSlot))
        {
            SyncMenuToggleStates();
        }
    }

    private void SyncChrome()
    {
        bool inGallery = ViewModel.IsGalleryVisible;
        Title = inGallery ? "作品库 — 砚绘 InkStone" : $"{ViewModel.WindowTitleText} — 砚绘 InkStone";
        TitleDocName.Text = ViewModel.DocumentTitle;
        TitleDocSubtitle.Text = ViewModel.DocumentSubtitle;
        DirtyDot.Visibility = ViewModel.IsDocumentDirty ? Visibility.Visible : Visibility.Collapsed;

        UndoButton.IsEnabled = ViewModel.CanUndo || ViewModel.HasFloatingTransform;
        RedoButton.IsEnabled = ViewModel.CanRedo;
        ToolTipService.SetToolTip(UndoButton, ViewModel.UndoTooltip);
        ToolTipService.SetToolTip(RedoButton, ViewModel.RedoTooltip);

        InspectorToggleButton.IsChecked = ViewModel.IsInspectorVisible;

        Visibility studioVis = inGallery ? Visibility.Collapsed : Visibility.Visible;
        Visibility galleryVis = inGallery ? Visibility.Visible : Visibility.Collapsed;

        BackToStudioButton.Visibility = galleryVis;
        GalleryBrandTitle.Visibility = galleryVis;
        GalleryToggleButton.Visibility = studioVis;
        StudioTitleGroup.Visibility = studioVis;
        StudioCommandBar.Visibility = studioVis;

        Gallery.Visibility = galleryVis;
        Studio.Visibility = studioVis;
        SyncMenuToggleStates();
    }

    private void DetachThemeSettings()
    {
        if (!_themeSettingsSubscribed) return;
        _themeSettingsSubscribed = false;
        _themeSettings.Changed -= OnSystemThemeChanged;
    }

    private void OnSystemThemeChanged(ThemeSettings sender, object args)
    {
        InkStone.App.Controls.WindowThemeChangeListener.NotifySystemThemeChanged();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_windowClosed) return;
            ApplyTitleBarCaptionColors();
            Studio.RefreshToolRailBrushes();
            Gallery.RefreshContentOnly();
        });
    }

    private void ApplyTitleBarCaptionColors()
    {
        if (_windowClosed) return;
        ApplyCaptionColors(AppWindow.TitleBar, WindowRootGrid.ActualTheme, _themeSettings.HighContrast);
    }

    internal static void ApplyCaptionColors(AppWindowTitleBar tb, ElementTheme theme, bool useSystemColors)
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;

        bool isDark = theme == ElementTheme.Dark;
        tb.ButtonBackgroundColor = useSystemColors ? null : Microsoft.UI.Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = tb.ButtonBackgroundColor;
        tb.ButtonForegroundColor = useSystemColors ? null : isDark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        tb.ButtonHoverForegroundColor = tb.ButtonForegroundColor;
        tb.ButtonPressedForegroundColor = tb.ButtonForegroundColor;
        tb.ButtonInactiveForegroundColor = useSystemColors ? null : isDark
            ? Windows.UI.Color.FromArgb(160, 255, 255, 255)
            : Windows.UI.Color.FromArgb(140, 0, 0, 0);
        tb.ButtonHoverBackgroundColor = useSystemColors ? null : isDark
            ? Windows.UI.Color.FromArgb(24, 255, 255, 255)
            : Windows.UI.Color.FromArgb(16, 0, 0, 0);
        tb.ButtonPressedBackgroundColor = useSystemColors ? null : isDark
            ? Windows.UI.Color.FromArgb(40, 255, 255, 255)
            : Windows.UI.Color.FromArgb(28, 0, 0, 0);
    }

    // ── Dialogs & File Pickers ───────────────────────────────────────────────
    private async Task ShowNewCanvasDialogAsync(bool editMode)
    {
        var initial = editMode
            ? new CanvasSpec
            {
                Title = ViewModel.DocumentTitle,
                Width = (int)ViewModel.DocumentWidth,
                Height = (int)ViewModel.DocumentHeight,
                Dpi = (int)ViewModel.DocumentDpi,
                ColorSpace = ViewModel.DocumentColorSpace,
                Paper = ViewModel.Layers.Any(l => l.IsPaper),
            }
            : new CanvasSpec();

        var dialog = new NewCanvasDialog(ViewModel, initial, editPropertiesMode: editMode)
        {
            XamlRoot = WindowRootGrid.XamlRoot,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            if (editMode)
            {
                ViewModel.RenameCurrentDocument(dialog.ResultSpec.Title);
                ViewModel.RaiseNotification("画布标题已更新");
            }
            else
            {
                await ViewModel.CreateNewDocumentAsync(dialog.ResultSpec);
            }
        }
    }

    private void MenuPlaceImage_Click(object sender, RoutedEventArgs e) => _ = ShowPlaceImagePickerAsync();

    private async Task ShowOpenFilePickerAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".inkstone");
        picker.FileTypeFilter.Add(".psd");
        RasterImagePicker.AddFileTypes(picker);

        var file = await ModalPickerHost.PickSingleFileAsync(picker, fallback: this);
        if (file != null)
        {
            await ViewModel.ImportExternalFileAsync(file.Path);
        }
    }

    private Task ShowSaveAsPickerAsync() => ShowSaveAsPickerWithResultAsync();
    private Task ShowExportDialogAsync() => ShowOutputPickerAsync(false);

    private async Task<bool> ShowSaveAsPickerWithResultAsync()
    {
        bool saved = false;
        var id = ViewModel.ActiveProjectId;
        var path = ViewModel.ActiveFilePath;
        await ViewModel.WithOutputPermissionAsync("另存这幅上锁的作品",
            async verified => saved = await SaveAsAsync(id, path, verified));
        return saved;
    }

    private Task ShowOutputPickerAsync(bool saveAs)
    {
        var id = ViewModel.ActiveProjectId;
        var path = ViewModel.ActiveFilePath;
        return ViewModel.WithOutputPermissionAsync(saveAs ? "另存这幅上锁的作品" : "导出这幅上锁的作品",
            verified => saveAs ? SaveAsAsync(id, path, verified) : ExportAsync(id, path, verified));
    }

    private async Task<bool> SaveAsAsync(Guid? id, string? path, bool verified)
    {
        var picker = new FileSavePicker { SuggestedFileName = ViewModel.DocumentTitle };
        picker.FileTypeChoices.Add("砚绘画稿 (.inkstone)", [".inkstone"]);
        var file = await ModalPickerHost.PickSaveFileAsync(picker, fallback: this);
        if (file == null || _windowClosed) return false;

        string destination = file.Path;
        bool written = await ViewModel.SaveDocumentAsAsync(id, path, verified, destination);
        if (_windowClosed) return written;
        if (written)
        {
            ViewModel.ActiveProjectId = null;
            ViewModel.ActiveFilePath = destination;
            ViewModel.DocumentTitle = file.DisplayName;
            ViewModel.SyncFromEngine();
            ViewModel.RaiseNotification("画稿已保存");
            return true;
        }

        ViewModel.RaiseNotification("画稿未能保存，请选择其他位置重试。");
        return false;
    }

    private async Task ExportAsync(Guid? id, string? path, bool verified)
    {
        var formatCombo = new ComboBox
        {
            Header = "导出格式",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "PNG 无损图像 (.png)", "JPEG 图像 (.jpg)", "砚绘画稿 (.inkstone)", "TIFF 图像 (.tiff)", "WebP 图像 (.webp)", "BMP 位图 (.bmp)" },
            SelectedIndex = 0,
        };
        var qualitySlider = new Slider
        {
            Header = "JPEG 质量",
            Minimum = 10,
            Maximum = 100,
            Value = 92,
            Visibility = Visibility.Collapsed,
        };
        formatCombo.SelectionChanged += (_, _) =>
        {
            qualitySlider.Visibility = formatCombo.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        };

        var dialog = new ContentDialog
        {
            XamlRoot = WindowRootGrid.XamlRoot,
            Title = "导出画稿",
            PrimaryButtonText = "选择保存位置…",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel { Spacing = 12, MinWidth = 300, Children = { formatCombo, qualitySlider } },
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var (fmt, ext, desc) = formatCombo.SelectedIndex switch
        {
            1 => (InkExportFormat.Jpeg, ".jpg", "JPEG 图像"),
            2 => (InkExportFormat.Inkstone, ".inkstone", "砚绘画稿"),
            3 => (InkExportFormat.Tiff, ".tiff", "TIFF 图像"),
            4 => (InkExportFormat.WebP, ".webp", "WebP 图像"),
            5 => (InkExportFormat.Bmp, ".bmp", "BMP 位图"),
            _ => (InkExportFormat.Png, ".png", "PNG 图像"),
        };

        var picker = new FileSavePicker { SuggestedFileName = ViewModel.DocumentTitle };
        picker.FileTypeChoices.Add(desc, [ext]);
        var file = await ModalPickerHost.PickSaveFileAsync(picker, fallback: this);
        if (file == null) return;

        float q = (float)(qualitySlider.Value / 100.0);
        string destination = file.Path;
        bool written = await Task.Run(() => ViewModel.WriteOutput(id, path, verified, destination,
            () => ViewModel.Session.ExportDocument(destination, fmt, q) == InkStatus.Ok));
        ViewModel.RaiseNotification(written ? $"已导出 {desc}" : "未能导出作品，请检查保存位置和作品的锁定状态。");
    }

    private async Task ShowRefineSelectionDialogAsync()
    {
        if (!ViewModel.HasSelection)
        {
            ViewModel.RaiseNotification("请先建立选区");
            return;
        }
        var expandBox = new NumberBox
        {
            Header = "扩展 / 收缩 (px)",
            Minimum = -64,
            Maximum = 64,
            Value = _lastRefineExpand,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };
        var featherBox = new NumberBox
        {
            Header = "羽化半径 (px)",
            Minimum = 0,
            Maximum = 64,
            Value = _lastRefineFeather,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };
        var dialog = new ContentDialog
        {
            XamlRoot = WindowRootGrid.XamlRoot,
            Title = "羽化 / 扩展选区",
            PrimaryButtonText = "应用",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel { Spacing = 12, Children = { expandBox, featherBox } },
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            int expand = double.IsFinite(expandBox.Value) ? (int)Math.Round(Math.Clamp(expandBox.Value, -64, 64)) : 0;
            float feather = double.IsFinite(featherBox.Value) ? (float)Math.Clamp(featherBox.Value, 0, 64) : 0f;
            _lastRefineExpand = expand;
            _lastRefineFeather = feather;
            if (ViewModel.RefineSelection(expand, feather))
            {
                ViewModel.RaiseNotification("已应用选区扩展与羽化");
            }
        }
    }

    // ── Startup Crash Recovery (Issue #54 P0) ────────────────────────────────
    private void OnStartupRecoveryWindowLoaded(object sender, RoutedEventArgs e)
    {
        WindowRootGrid.Loaded -= OnStartupRecoveryWindowLoaded;
        if (_windowClosed || _startupRecoveryScheduled) return;
        _startupRecoveryScheduled = true;
        _ = EnsureStartupRecoveryStarted();
    }

    private Task EnsureStartupRecoveryStarted()
    {
        if (_skipStartupRecovery || _windowClosed)
        {
            return Task.CompletedTask;
        }
        return _startupRecoveryTask ??= RunStartupRecoveryAsync();
    }

    private async Task RunStartupRecoveryAsync()
    {
        if (_windowClosed || !ViewModel.Session.IsNativeLoaded) return;

        IReadOnlyList<DiscoveredRecoveryEntry> entries;
        try
        {
            entries = await Task.Run(ViewModel.DiscoverStartupRecoveryEntries);
        }
        catch
        {
            return;
        }

        if (entries.Count == 0 || _windowClosed || WindowRootGrid.XamlRoot == null) return;

        // Wait until first frame settles before displaying the recovery prompt.
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () => tcs.TrySetResult());
        await tcs.Task;
        if (_windowClosed || WindowRootGrid.XamlRoot == null) return;

        var latest = entries[0];
        bool isLocked = ViewModel.IsRecoveryEntryLocked(latest);
        bool anyLocked = isLocked || entries.Skip(1).Any(ViewModel.IsRecoveryEntryLocked);
        string displayTitle = isLocked ? "已锁定的私密画稿" : latest.Metadata.Title;
        string savedTime = latest.Metadata.SavedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        string dimensions = latest.Metadata.Width > 0 && latest.Metadata.Height > 0
            ? $"{latest.Metadata.Width} × {latest.Metadata.Height} px"
            : "未知尺寸";

        string summaryText =
            $"检测到上次异常退出前自动保存的未保存画稿：\n\n" +
            $"作品：{displayTitle}\n" +
            $"规格：{dimensions}\n" +
            $"自动保存时间：{savedTime}";
        if (isLocked)
        {
            summaryText += "\n\n此画稿受作品库保险箱保护，恢复、另存或清理前需要验证密码或 Windows Hello。";
        }
        else if (anyLocked)
        {
            summaryText += "\n\n较早的恢复副本中包含受作品库保险箱保护的画稿，清理全部副本前需要验证密码或 Windows Hello。";
        }
        if (entries.Count > 1)
        {
            summaryText += $"\n（共发现 {entries.Count} 份恢复副本，将优先处理最新一份。）";
        }

        ViewModel.StartupRecoveryPromptActive = true;
        try
        {
            bool choseSaveCopy = false;
            var saveCopyButton = new Button
            {
                Content = "另存为副本…",
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            var contentPanel = new StackPanel { Spacing = 10 };
            contentPanel.Children.Add(new TextBlock
            {
                Text = summaryText,
                TextWrapping = TextWrapping.Wrap,
            });
            contentPanel.Children.Add(saveCopyButton);

            var dialog = new ContentDialog
            {
                XamlRoot = WindowRootGrid.XamlRoot,
                Title = "恢复未保存的画稿？",
                Content = contentPanel,
                PrimaryButtonText = "恢复画稿",
                SecondaryButtonText = "丢弃并清理",
                CloseButtonText = "稍后决定",
                DefaultButton = ContentDialogButton.Primary,
            };
            saveCopyButton.Click += (_, _) =>
            {
                choseSaveCopy = true;
                dialog.Hide();
            };

            ContentDialogResult decision = await dialog.ShowAsync();
            if (_windowClosed) return;

            if (choseSaveCopy)
            {
                if (isLocked && !await ViewModel.VerifyRecoveryAccessAsync(latest, "另存这幅上锁的恢复画稿"))
                {
                    ViewModel.RaiseNotification("未通过保险箱验证，已保留恢复副本。");
                    return;
                }
                if (_windowClosed) return;

                string suggestedName = isLocked ? "恢复画稿" : latest.Metadata.Title;
                var picker = new FileSavePicker { SuggestedFileName = suggestedName };
                picker.FileTypeChoices.Add("砚绘画稿 (.inkstone)", [".inkstone"]);
                var file = await ModalPickerHost.PickSaveFileAsync(picker, fallback: this);
                if (file == null || _windowClosed) return;

                if (ViewModel.SaveRecoveryEntryCopy(latest, file.Path) && entries.Count > 1)
                {
                    ViewModel.DiscardRecoveryEntries(entries.Skip(1).Where(e => !ViewModel.IsRecoveryEntryLocked(e)));
                }
                return;
            }

            if (decision == ContentDialogResult.Primary)
            {
                if (isLocked && !await ViewModel.VerifyRecoveryAccessAsync(latest, "恢复这幅上锁的未保存画稿"))
                {
                    ViewModel.RaiseNotification("未通过保险箱验证，已保留恢复副本。");
                    return;
                }
                if (_windowClosed) return;
                if (ViewModel.RestoreRecoveryEntry(latest) && entries.Count > 1)
                {
                    ViewModel.DiscardRecoveryEntries(entries.Skip(1).Where(e => !ViewModel.IsRecoveryEntryLocked(e)));
                }
                return;
            }

            if (decision == ContentDialogResult.Secondary)
            {
                if (anyLocked && !await ViewModel.VerifyLockedRecoveryActionAsync("清理受作品库保险箱保护的恢复副本"))
                {
                    ViewModel.RaiseNotification("未通过保险箱验证，已保留恢复副本。");
                    return;
                }
                if (_windowClosed) return;
                ViewModel.DiscardRecoveryEntries(entries);
                ViewModel.RaiseNotification("已清理未保存的恢复副本。");
                return;
            }

            // CloseButton ("稍后决定") / ESC / external Hide(): non-destructive, keep all checkpoints intact.
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Another modal dialog or window close interrupted the prompt; leave checkpoints intact.
        }
        catch (InvalidOperationException)
        {
            // Window or XamlRoot closed while preparing dialog; leave checkpoints intact.
        }
        finally
        {
            ViewModel.StartupRecoveryPromptActive = false;
        }
    }

    private static bool ShouldSkipStartupRecovery(bool runDemoStrokes, string[] launchArgs)
    {
        if (runDemoStrokes) return true;

        foreach (string raw in launchArgs)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string arg = raw.Trim();
            if (string.Equals(arg, WhatsNewSuppressionPolicy.FlagDemoStrokes, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, WhatsNewSuppressionPolicy.FlagSelfTest, StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith(WhatsNewSuppressionPolicy.FlagCaptureScenePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (IsTruthyEnv(Environment.GetEnvironmentVariable(WhatsNewSuppressionPolicy.EnvSelfTest)) ||
            IsTruthyEnv(Environment.GetEnvironmentVariable(WhatsNewSuppressionPolicy.EnvCi)) ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(WhatsNewSuppressionPolicy.EnvDotnetTest)))
        {
            return true;
        }

        string? localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            string normalized = localAppData.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string leaf = Path.GetFileName(normalized);
            if (leaf.StartsWith("InkStone-pen-modes-", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTruthyEnv(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim();
        return string.Equals(trimmed, "1", StringComparison.Ordinal) ||
               string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "yes", StringComparison.OrdinalIgnoreCase);
    }

    private void ToggleFullscreen()
    {
        _isFullscreen = !_isFullscreen;
        AppWindow.SetPresenter(_isFullscreen ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
    }

    // ── TitleBar & Menu Handlers ─────────────────────────────────────────────
    private async void GalleryToggle_Click(object sender, RoutedEventArgs e) => await ViewModel.ToggleGalleryAsync();
    private void Undo_Click(object sender, RoutedEventArgs e) => ViewModel.Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => ViewModel.Redo();
    private void Save_Click(object sender, RoutedEventArgs e) => _ = ViewModel.SaveDocumentAsync();
    private void Export_Click(object sender, RoutedEventArgs e) => ViewModel.RequestExportDialog();
    private void InspectorToggle_Click(object sender, RoutedEventArgs e) => ViewModel.ToggleInspector();

    private void RenameFlyout_Opening(object? sender, object e)
    {
        RenameTitleBox.Text = ViewModel.DocumentTitle;
        RenameTitleBox.SelectAll();
    }

    private void RenameTitleBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            ConfirmRename_Click(sender, e);
            e.Handled = true;
        }
    }

    private void ConfirmRename_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.RenameCurrentDocument(RenameTitleBox.Text);
        RenameFlyout.Hide();
    }

    private void MenuNewCanvas_Click(object sender, RoutedEventArgs e) => ViewModel.RequestNewCanvasDialog();
    private void MenuOpenImport_Click(object sender, RoutedEventArgs e) => ViewModel.RequestOpenFileDialog();
    private void MenuCanvasProperties_Click(object sender, RoutedEventArgs e) => ViewModel.RequestCanvasPropertiesDialog();
    private void MenuSaveAs_Click(object sender, RoutedEventArgs e) => ViewModel.RequestSaveAsDialog();
    private void MenuExit_Click(object sender, RoutedEventArgs e) => _ = RequestCloseAsync();

    // ── Unified Window Close Coordinator (Issues #10 & #11) ──────────────────
    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        var decision = CloseFlowPolicy.EvaluateClose(
            isDirtyOrTransforming: ViewModel.HasUnsavedChangesForClose(),
            isRecovering: ViewModel.IsRecovering,
            isSaveInProgress: ViewModel.IsSavingDocument,
            forceClose: _forceClose);

        if (decision == CloseFlowAction.AllowImmediateClose)
        {
            return;
        }

        // WinUI 3 AppWindow.Closing has no deferral; cancel synchronously before async save/dialogs.
        args.Cancel = true;
        _ = RequestCloseAsync();
    }

    private async Task RequestCloseAsync()
    {
        if (_windowClosed || _closePromptInProgress) return;
        _closePromptInProgress = true;
        try
        {
            int concurrentDirtyRetries = 0;
            while (!_windowClosed)
            {
                if (ViewModel.IsSavingDocument)
                {
                    await ViewModel.WaitForPendingSaveAsync();
                    if (_windowClosed) return;
                }

                var decision = CloseFlowPolicy.EvaluateClose(
                    isDirtyOrTransforming: ViewModel.HasUnsavedChangesForClose(),
                    isRecovering: ViewModel.IsRecovering,
                    isSaveInProgress: ViewModel.IsSavingDocument,
                    forceClose: _forceClose);

                if (decision == CloseFlowAction.AllowImmediateClose)
                {
                    _forceClose = true;
                    Close();
                    return;
                }

                if (decision == CloseFlowAction.AwaitSaveAndReevaluate)
                {
                    continue;
                }

                if (decision == CloseFlowAction.PromptRecoveringClose)
                {
                    if (WindowRootGrid.XamlRoot == null) return;
                    bool failed = ViewModel.HasRecoveryFailed;
                    var recDialog = new ContentDialog
                    {
                        XamlRoot = WindowRootGrid.XamlRoot,
                        Title = failed ? "显卡恢复失败" : "正在恢复画稿",
                        Content = failed
                            ? "显卡连接多次恢复失败。您可以重试恢复，或放弃未保存的更改并退出。"
                            : "显卡连接重置后正在恢复画稿，请稍候；如果不想继续等待，也可以放弃更改并退出。",
                        PrimaryButtonText = failed ? "重试恢复" : "继续等待",
                        SecondaryButtonText = "放弃更改并退出",
                        CloseButtonText = "取消",
                        DefaultButton = ContentDialogButton.Primary,
                    };

                    var recResult = await recDialog.ShowAsync();
                    if (_windowClosed) return;

                    if (recResult == ContentDialogResult.Secondary)
                    {
                        ViewModel.DiscardUnsavedChangesForClose();
                        _forceClose = true;
                        Close();
                        return;
                    }
                    if (failed && recResult == ContentDialogResult.Primary)
                    {
                        if (ViewModel.RetryDeviceRecovery()) continue;
                        return;
                    }
                    return;
                }

                // SaveThenCloseOrPrompt
                bool saved = await ViewModel.SaveDocumentSilentAsync();
                if (_windowClosed) return;
                if (saved)
                {
                    if (!ViewModel.HasUnsavedChangesForClose())
                    {
                        _forceClose = true;
                        Close();
                        return;
                    }
                    if (concurrentDirtyRetries++ < 2)
                    {
                        continue;
                    }
                }

                if (WindowRootGrid.XamlRoot == null) return;
                bool choseSaveAs = false;
                var saveAsButton = new Button
                {
                    Content = "选择其他位置另存为…",
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                var contentPanel = new StackPanel { Spacing = 10 };
                contentPanel.Children.Add(new TextBlock
                {
                    Text = "退出前未能保存当前画稿。您可以重试保存、另存到其他位置，或放弃未保存的更改并退出。",
                    TextWrapping = TextWrapping.Wrap,
                });
                contentPanel.Children.Add(saveAsButton);

                var saveFailedDialog = new ContentDialog
                {
                    XamlRoot = WindowRootGrid.XamlRoot,
                    Title = "无法保存画稿",
                    Content = contentPanel,
                    PrimaryButtonText = "重试保存",
                    SecondaryButtonText = "放弃更改并退出",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                };
                saveAsButton.Click += (_, _) =>
                {
                    choseSaveAs = true;
                    saveFailedDialog.Hide();
                };

                var result = await saveFailedDialog.ShowAsync();
                if (_windowClosed) return;

                if (choseSaveAs)
                {
                    bool savedAs = await ShowSaveAsPickerWithResultAsync();
                    if (_windowClosed) return;
                    if (savedAs && !ViewModel.HasUnsavedChangesForClose())
                    {
                        _forceClose = true;
                        Close();
                        return;
                    }
                    continue;
                }

                if (result == ContentDialogResult.Primary)
                {
                    continue;
                }

                if (result == ContentDialogResult.Secondary)
                {
                    ViewModel.DiscardUnsavedChangesForClose();
                    _forceClose = true;
                    Close();
                    return;
                }

                return;
            }
        }
        finally
        {
            _closePromptInProgress = false;
        }
    }

    private void MenuCut_Click(object sender, RoutedEventArgs e) => ViewModel.CutToClipboard();
    private void MenuCopy_Click(object sender, RoutedEventArgs e) => ViewModel.CopyToClipboard();
    private void MenuPaste_Click(object sender, RoutedEventArgs e) => _ = ViewModel.PasteFromClipboardAsync();
    private void MenuSearch_Click(object sender, RoutedEventArgs e) => ViewModel.RequestFocusSearch();
    private void MenuFillFg_Click(object sender, RoutedEventArgs e) => ViewModel.FillForeground();
    private void MenuFillBg_Click(object sender, RoutedEventArgs e) => ViewModel.FillBackground();
    private void MenuClearPixels_Click(object sender, RoutedEventArgs e) => ViewModel.ClearPixels();
    private void MenuTransform_Click(object sender, RoutedEventArgs e) => ViewModel.SelectTool(InkTool.Transform);
    private void MenuTransformFlipH_Click(object sender, RoutedEventArgs e) => ViewModel.TransformFlipHorizontal();
    private void MenuTransformFlipV_Click(object sender, RoutedEventArgs e) => ViewModel.TransformFlipVertical();
    private void MenuTransformRot90_Click(object sender, RoutedEventArgs e) => ViewModel.TransformRotate90CW();

    private void MenuAddLayer_Click(object sender, RoutedEventArgs e) => ViewModel.AddPaintLayer();
    private void MenuAddGroup_Click(object sender, RoutedEventArgs e) => ViewModel.AddGroupLayer();
    private void MenuGroupActive_Click(object sender, RoutedEventArgs e) => ViewModel.GroupActiveLayer();
    private void MenuDuplicateLayer_Click(object sender, RoutedEventArgs e) => ViewModel.DuplicateActiveLayer();
    private void MenuShiftLayerUp_Click(object sender, RoutedEventArgs e) => ViewModel.ShiftActiveLayer(1);
    private void MenuShiftLayerDown_Click(object sender, RoutedEventArgs e) => ViewModel.ShiftActiveLayer(-1);
    private void MenuMaskWhite_Click(object sender, RoutedEventArgs e) => ViewModel.CreateLayerMask(InkLayerMaskSource.White);
    private void MenuMaskBlack_Click(object sender, RoutedEventArgs e) => ViewModel.CreateLayerMask(InkLayerMaskSource.Black);
    private void MenuMaskRevealSel_Click(object sender, RoutedEventArgs e) => ViewModel.CreateLayerMask(InkLayerMaskSource.RevealSelection);
    private void MenuMaskHideSel_Click(object sender, RoutedEventArgs e) => ViewModel.CreateLayerMask(InkLayerMaskSource.HideSelection);
    private void MenuMaskSolo_Click(object sender, RoutedEventArgs e) => ViewModel.ToggleMaskSoloPreview();
    private void MenuMaskInvert_Click(object sender, RoutedEventArgs e) => ViewModel.InvertLayerMask();
    private void MenuMaskToggle_Click(object sender, RoutedEventArgs e) { if (ViewModel.ActiveLayerId != Guid.Empty) ViewModel.ToggleLayerMaskEnabled(ViewModel.ActiveLayerId); }
    private void MenuMaskApply_Click(object sender, RoutedEventArgs e) => ViewModel.RemoveLayerMask(true);
    private void MenuMaskDiscard_Click(object sender, RoutedEventArgs e) => ViewModel.RemoveLayerMask(false);
    private void MenuToggleClip_Click(object sender, RoutedEventArgs e) => ViewModel.ToggleActiveClip();
    private void MenuToggleAlphaLock_Click(object sender, RoutedEventArgs e) => ViewModel.ToggleActiveAlphaLock();
    private void MenuGradientMap_Click(object sender, RoutedEventArgs e) => ViewModel.RequestShowGradientPanel();
    private void MenuMergeDown_Click(object sender, RoutedEventArgs e) => ViewModel.MergeDown();
    private void MenuMergeGroup_Click(object sender, RoutedEventArgs e) => ViewModel.MergeGroup();
    private void MenuMergeVisible_Click(object sender, RoutedEventArgs e) => ViewModel.MergeVisible();
    private void MenuDeleteLayer_Click(object sender, RoutedEventArgs e) => ViewModel.RemoveActiveLayer();

    private void MenuTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string tag } && Enum.TryParse<InkTool>(tag, out var tool))
        {
            ViewModel.SelectTool(tool);
        }
    }

    private void MenuBrushLibrary_Click(object sender, RoutedEventArgs e) => ViewModel.RequestShowBrushLibrary();
    private void MenuBrushParams_Click(object sender, RoutedEventArgs e) => ViewModel.RequestShowBrushParameters();
    private void MenuSwapColors_Click(object sender, RoutedEventArgs e) => ViewModel.SwapColors();
    private void MenuResetColors_Click(object sender, RoutedEventArgs e) => ViewModel.ResetColors();

    private void MenuSelectAll_Click(object sender, RoutedEventArgs e) => ViewModel.SelectAll();
    private void MenuClearSelection_Click(object sender, RoutedEventArgs e) => ViewModel.ClearSelection();
    private void MenuInvertSelection_Click(object sender, RoutedEventArgs e) => ViewModel.InvertSelection();
    private void MenuSelectAlpha_Click(object sender, RoutedEventArgs e) { if (ViewModel.ActiveLayerId != Guid.Empty) ViewModel.SelectLayerAlpha(ViewModel.ActiveLayerId); }
    private void MenuRefineSelection_Click(object sender, RoutedEventArgs e) => ViewModel.RequestRefineSelectionDialog();

    private void MenuFit_Click(object sender, RoutedEventArgs e) => ViewModel.FitToWindow();
    private void MenuActual_Click(object sender, RoutedEventArgs e) => ViewModel.ActualPixels();
    private void MenuZoomIn_Click(object sender, RoutedEventArgs e) => ViewModel.ZoomIn();
    private void MenuZoomOut_Click(object sender, RoutedEventArgs e) => ViewModel.ZoomOut();
    private void MenuFlipH_Click(object sender, RoutedEventArgs e) => ViewModel.FlipViewHorizontal();
    private void MenuFlipV_Click(object sender, RoutedEventArgs e) => ViewModel.FlipViewVertical();
    private void MenuRotateLeft_Click(object sender, RoutedEventArgs e) => ViewModel.RotateViewLeft15();
    private void MenuRotateRight_Click(object sender, RoutedEventArgs e) => ViewModel.RotateViewRight15();
    private void MenuResetOrientation_Click(object sender, RoutedEventArgs e) => ViewModel.ResetViewOrientation();
    private void MenuFullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void MenuDetachPanel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string tag } && Enum.TryParse<StudioPanelKind>(tag, out var kind))
        {
            Studio.DetachPanel(kind);
        }
    }

    private void MenuReferenceImage_Click(object sender, RoutedEventArgs e) => ShowReferenceImage();

    private void ShowReferenceImage()
    {
        if (_referenceImage == null)
        {
            _referenceImage = new ReferenceImageWindow(this, WindowRootGrid.RequestedTheme);
            _referenceImage.Closed += (_, _) => _referenceImage = null;
        }
        _referenceImage.Activate();
    }

    private void MenuTheme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string tag } && Enum.TryParse<ElementTheme>(tag, out var theme))
        {
            WindowRootGrid.RequestedTheme = theme;
            _referenceImage?.UpdateTheme(theme);
            UpdateShortcutManagerTheme(theme);
            UpdateWhatsNewTheme(theme);
            ApplyTitleBarCaptionColors();
        }
    }

    private void MenuShortcuts_Click(object sender, RoutedEventArgs e) => ViewModel.RequestShortcutsDialog();

    private static string CompatibilityPreference => Path.Combine(GalleryVault.DefaultDataRoot, "pen-compatibility.enabled");

    private async void RestorePenCompatibility(object sender, RoutedEventArgs e)
    {
        WindowRootGrid.Loaded -= RestorePenCompatibility;
        if (File.Exists(CompatibilityPreference))
            await ApplyPenCompatibilityAsync(true, save: false);
    }

    private async void MenuPenCompatibility_Click(object sender, RoutedEventArgs e)
    {
        if (!PenCompatibilityItem.IsEnabled) return;
        bool enable = !Studio.CanvasControl.PenCompatibilityEnabled;
        PenCompatibilityItem.IsEnabled = false;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = WindowRootGrid.XamlRoot,
                Title = enable ? "启动兼容模式？" : "关闭兼容模式？",
                Content = enable
                    ? "如果数位笔落笔后要等一下才出墨，可以改用 Windows 原生笔输入。此设置立即生效，并在下次启动时保留。"
                    : "画布将恢复默认的笔输入方式。",
                PrimaryButtonText = enable ? "启动" : "关闭",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                await ApplyPenCompatibilityAsync(enable, save: true);
        }
        finally { if (!_windowClosed) PenCompatibilityItem.IsEnabled = true; }
    }

    private async Task ApplyPenCompatibilityAsync(bool enable, bool save)
    {
        await _penModeChange.WaitAsync();
        try
        {
            if (!_windowClosed) await SwitchPenModeAsync(enable, save);
        }
        finally { _penModeChange.Release(); }
    }

    private async void RestoreDefaultPenAfterFailure(string reason)
    {
        await ApplyPenCompatibilityAsync(false, save: true);
        if (!_windowClosed && !Studio.CanvasControl.PenCompatibilityEnabled)
            Studio.CanvasControl.ShowToast("原生笔输入不可用，已恢复默认模式。" + reason);
    }

    private async Task SwitchPenModeAsync(bool enable, bool save)
    {
        PenCompatibilityItem.IsEnabled = false;
        bool previous = Studio.CanvasControl.PenCompatibilityEnabled;
        try
        {
            await Studio.SetPenCompatibilityAsync(enable, this, StudioMenuBar);
            if (_windowClosed) return;
            if (save)
            {
                try
                {
                    if (enable)
                    {
                        Directory.CreateDirectory(GalleryVault.DefaultDataRoot);
                        File.WriteAllText(CompatibilityPreference, "1");
                    }
                    else File.Delete(CompatibilityPreference);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Studio.CanvasControl.ShowToast("模式已切换，但无法保存下次启动的设置。");
                }
            }
        }
        catch (Exception ex)
        {
            if (!_windowClosed)
            {
                try { await Studio.SetPenCompatibilityAsync(previous, this, StudioMenuBar); }
                catch (Exception restoreError)
                {
                    if (_windowClosed) return;
                    Studio.CanvasControl.ShowToast("恢复笔输入时失败：" + restoreError.Message);
                    return;
                }
                if (!_windowClosed) Studio.CanvasControl.ShowToast("无法切换兼容模式：" + ex.Message);
            }
        }
        finally
        {
            if (!_windowClosed)
            {
                PenCompatibilityItem.Text = Studio.CanvasControl.PenCompatibilityEnabled ? "关闭兼容模式" : "启动兼容模式";
                PenCompatibilityItem.IsEnabled = true;
            }
        }
    }

    private async void MenuAbout_Click(object sender, RoutedEventArgs e)
    {
        var assembly = typeof(MainWindow).Assembly;
        string product = assembly.GetCustomAttribute<AssemblyProductAttribute>()!.Product;
        string version = assembly.GetName().Version!.ToString(3);
        string copyright = assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()!.Copyright;
        var noticesLink = new HyperlinkButton { Content = "查看第三方许可与署名", Padding = new Thickness(0) };
        noticesLink.Click += async (_, _) =>
        {
            try
            {
                string path = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt");
                if (!File.Exists(path))
                {
                    ViewModel.RaiseNotification("未找到第三方许可文件 THIRD-PARTY-NOTICES.txt。");
                    return;
                }
                await Launcher.LaunchFileAsync(await Windows.Storage.StorageFile.GetFileFromPathAsync(path));
            }
            catch (Exception ex)
            {
                ViewModel.RaiseNotification($"无法打开许可文件：{ex.Message}");
            }
        };

        var logsLink = new HyperlinkButton { Content = "打开日志文件夹", Padding = new Thickness(0) };
        logsLink.Click += async (_, _) =>
        {
            try
            {
                string logsDir = CrashDiagnostics.LogsDirectoryPath;
                Directory.CreateDirectory(logsDir);
                await Launcher.LaunchFolderPathAsync(logsDir);
            }
            catch (Exception ex)
            {
                ViewModel.RaiseNotification($"无法打开日志文件夹：{ex.Message}");
            }
        };

        var linksRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        linksRow.Children.Add(noticesLink);
        linksRow.Children.Add(logsLink);

        var details = new StackPanel { Spacing = 8 };
        details.Children.Add(new TextBlock { Text = $"版本 {version}  ·  MIT License" });
        details.Children.Add(new TextBlock { Text = copyright });
        details.Children.Add(linksRow);
        details.Children.Add(new Expander
        {
            Header = "GPU 渲染信息",
            Content = new TextBlock
            {
                Text = ViewModel.Session.GetGpuInfoJson() ?? "Direct3D 12",
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            },
        });

        var dialog = new ContentDialog
        {
            XamlRoot = WindowRootGrid.XamlRoot,
            Title = product,
            CloseButtonText = "确定",
            Content = details,
        };
        await dialog.ShowAsync();
    }
}
