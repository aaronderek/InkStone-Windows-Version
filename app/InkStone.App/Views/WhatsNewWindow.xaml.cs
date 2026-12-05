using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;
using InkStone.App.Native;
using InkStone.App.Shortcuts;
using InkStone.App.WhatsNew;

namespace InkStone.App.Views;

/// <summary>
/// Fluent Design 2 + Mica/Mica Alt v1.2.0 "What's New" (砚绘新特性) guidance window.
/// Enforces zero auto-advance timers, live Reduced Motion / theme / High Contrast / shortcut sync,
/// full keyboard navigation, PerMonitorV2 WorkArea clamping, and idempotent zero-leak teardown.
/// </summary>
public sealed partial class WhatsNewWindow : Window
{
    private readonly WhatsNewSystemMonitor _systemMonitor;
    private readonly IShortcutDisplayProvider? _shortcutDisplayProvider;
    private readonly WhatsNewState? _state;
    private readonly string? _assetBaseDirectory;
    private readonly Button[] _chapterRows;
    private readonly Border[] _chapterIndicators;
    private readonly Border[] _chapterIconTiles;
    private readonly FontIcon[] _chapterIcons;
    private readonly TextBlock[] _chapterTitles;
    private readonly TextBlock[] _chapterSubtitles;
    private readonly Button[] _pagerDotButtons;
    private readonly Border[] _pagerDotVisuals;

    private readonly WhatsNewNavigator _navigator = new();
    private Action? _onOpenShortcutSettings;
    private int _mediaLoadRevision;
    private bool _closed;
    private bool _usingBundledScreenshot;
    private bool _usingMicaBackdrop;
    private bool _hasShownEntrance;

    public int SelectedIndex => _navigator.SelectedIndex;
    public string HeadlineText => StageHeadlineText.Text;
    public string BodyText => StageBodyText.Text;
    public string VersionBadge => VersionBadgeText.Text;
    public bool IsChapterActionVisible => ChapterActionButton.Visibility == Visibility.Visible;
    public bool CurrentStageUsesBundledScreenshot => _usingBundledScreenshot;
    public bool AnimationsEnabled => _systemMonitor.AnimationsEnabled;

    public bool? ForceReduceMotionForTesting
    {
        get => _systemMonitor.ForceReduceMotionForTesting;
        set => _systemMonitor.ForceReduceMotionForTesting = value;
    }

    public WhatsNewWindow(
        Window? anchorWindow,
        ElementTheme requestedTheme,
        IShortcutDisplayProvider? shortcutDisplayProvider,
        Action? onOpenShortcutSettings,
        string? assetBaseDirectory = null,
        WhatsNewState? state = null)
    {
        InitializeComponent();

        _state = state;
        _shortcutDisplayProvider = shortcutDisplayProvider;
        _onOpenShortcutSettings = onOpenShortcutSettings;
        _assetBaseDirectory = assetBaseDirectory;

        _chapterRows = [ChapterRow0, ChapterRow1, ChapterRow2];
        _chapterIndicators = [ChapterIndicator0, ChapterIndicator1, ChapterIndicator2];
        _chapterIconTiles = [ChapterIconTile0, ChapterIconTile1, ChapterIconTile2];
        _chapterIcons = [ChapterIcon0, ChapterIcon1, ChapterIcon2];
        _chapterTitles = [ChapterTitle0, ChapterTitle1, ChapterTitle2];
        _chapterSubtitles = [ChapterSubtitle0, ChapterSubtitle1, ChapterSubtitle2];
        _pagerDotButtons = [PagerDotButton0, PagerDotButton1, PagerDotButton2];
        _pagerDotVisuals = [PagerDotVisual0, PagerDotVisual1, PagerDotVisual2];

        Title = WhatsNewContent.WindowTitle;
        VersionBadgeText.Text = WhatsNewState.VersionBadgeText;
        AutomationProperties.SetName(VersionBadgeText, $"版本 {WhatsNewState.CurrentVersion}");
        FooterHintText.Text = WhatsNewContent.FooterHint;
        PrimaryCtaButton.Content = WhatsNewContent.PrimaryCtaTitle;
        SyncAutoPresentCheckBox();

        RootGrid.RequestedTheme = requestedTheme;
        PopulateStaticChapterLabels();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragTitleBar);
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
        }

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }

        SwapChainPanelInterop.ApplyAppIcon(AppWindow);
        if (anchorWindow != null)
        {
            SwapChainPanelInterop.SetOwnerWindow(this, anchorWindow);
        }

        _systemMonitor = new WhatsNewSystemMonitor(this);
        _systemMonitor.PreferencesChanged += OnSystemPreferencesChanged;
        _systemMonitor.DpiChanged += OnWindowDpiChanged;

        RootGrid.ActualThemeChanged += OnActualThemeChanged;
        RootGrid.Loaded += OnRootLoaded;
        FallbackEraserCheckerCanvas.SizeChanged += OnFallbackCheckerSizeChanged;
        if (_shortcutDisplayProvider != null)
        {
            _shortcutDisplayProvider.Changed += OnShortcutsChanged;
        }

        Closed += OnWindowClosed;

        PositionOnAnchor(anchorWindow);
        ApplySystemPreferences();
        SyncAutoPresentCheckBox();
        SelectChapter(0, animate: false);
    }

    public void UpdateTheme(ElementTheme requestedTheme)
    {
        if (_closed) return;
        RootGrid.RequestedTheme = requestedTheme;
        ApplySystemPreferences();
        RefreshChapterVisuals();
    }

    public void RefreshContext(Window? anchorWindow, ElementTheme requestedTheme, Action? onOpenShortcutSettings)
    {
        if (_closed) return;
        _onOpenShortcutSettings = onOpenShortcutSettings;
        RootGrid.RequestedTheme = requestedTheme;
        if (anchorWindow != null)
        {
            PositionOnAnchor(anchorWindow);
        }
        ApplySystemPreferences();
        SyncAutoPresentCheckBox();
        SelectChapter(0, animate: false);
    }

    public void SelectChapter(int index, bool animate = true)
    {
        if (_closed) return;
        _navigator.HasShortcutSettingsCallback = _onOpenShortcutSettings != null;
        bool changed = _navigator.SelectChapter(index);

        WhatsNewChapter chapter = _navigator.CurrentChapter;
        StageHeadlineText.Text = chapter.StageHeadline;
        StageBodyText.Text = chapter.StageBody;
        AutomationProperties.SetName(StageScreenshotImage, chapter.AccessibilityImageDescription);

        ChapterActionButton.Content = chapter.ActionTitle ?? string.Empty;
        ChapterActionButton.Visibility = _navigator.IsChapterActionVisible ? Visibility.Visible : Visibility.Collapsed;

        PagerPrevButton.IsEnabled = _navigator.CanMovePrevious;
        PagerNextButton.IsEnabled = _navigator.CanMoveNext;

        RebuildKeycaps(chapter);
        UpdateChapterRowChrome();
        UpdatePagerChrome();
        RefreshChapterVisuals();

        if (animate && changed)
        {
            PlayStageTransitionIfAllowed();
        }
        else
        {
            SnapVisualsToRest();
        }
    }

    public void PositionOnAnchor(Window? anchorWindow)
    {
        if (_closed) return;

        DisplayArea displayArea = anchorWindow != null
            ? DisplayArea.GetFromWindowId(anchorWindow.AppWindow.Id, DisplayAreaFallback.Primary)
            : DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);

        double dpiScale = anchorWindow != null
            ? SwapChainPanelInterop.GetWindowDpiScale(anchorWindow)
            : SwapChainPanelInterop.GetWindowDpiScale(this);

        RectInt32 workArea = displayArea.WorkArea;
        int? anchorX = anchorWindow?.AppWindow.Position.X;
        int? anchorY = anchorWindow?.AppWindow.Position.Y;
        int? anchorW = anchorWindow?.AppWindow.Size.Width;
        int? anchorH = anchorWindow?.AppWindow.Size.Height;

        ClampedWindowRect rect = WhatsNewContent.ComputeClampedBounds(
            dpiScale,
            workArea.X,
            workArea.Y,
            workArea.Width,
            workArea.Height,
            anchorX,
            anchorY,
            anchorW,
            anchorH);

        AppWindow.MoveAndResize(new RectInt32(rect.X, rect.Y, rect.Width, rect.Height));
    }

    private void PopulateStaticChapterLabels()
    {
        for (int i = 0; i < WhatsNewContent.Chapters.Count; i++)
        {
            WhatsNewChapter chapter = WhatsNewContent.Chapters[i];
            _chapterIcons[i].Glyph = chapter.IconGlyph;
            _chapterTitles[i].Text = chapter.RailTitle;
            _chapterSubtitles[i].Text = chapter.RailSubtitle;
            AutomationProperties.SetName(_chapterRows[i], $"{chapter.RailTitle}，{chapter.RailSubtitle}");
            AutomationProperties.SetName(_pagerDotButtons[i], $"第 {i + 1} 章：{chapter.RailTitle}");
        }
    }

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        RootGrid.Loaded -= OnRootLoaded;
        if (_closed) return;

        BuildFallbackCheckerboard();
        ApplySystemPreferences();
        RefreshChapterVisuals();

        if (!_hasShownEntrance)
        {
            _hasShownEntrance = true;
            PlayEntranceIfAllowed();
        }

        // Default focus on Primary CTA so Enter immediately invokes "开始创作" while arrow/digit keys paginate.
        PrimaryCtaButton.Focus(FocusState.Programmatic);
    }

    private void OnSystemPreferencesChanged()
    {
        if (_closed) return;
        ApplySystemPreferences();
        RefreshChapterVisuals();
        if (_systemMonitor.ReduceMotion)
        {
            SnapVisualsToRest();
        }
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_closed) return;
        ApplySystemPreferences();
        BuildFallbackCheckerboard();
        RefreshChapterVisuals();
    }

    private void OnWindowDpiChanged()
    {
        if (_closed) return;
        ApplyCaptionColors();
    }

    private void OnShortcutsChanged()
    {
        if (_closed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed) return;
            RebuildKeycaps(_navigator.CurrentChapter);
        });
    }

    private void ApplySystemPreferences()
    {
        if (_closed) return;

        bool wantMica = _systemMonitor.ShouldUseMicaBackdrop;
        if (wantMica && !_usingMicaBackdrop)
        {
            try
            {
                SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
                _usingMicaBackdrop = true;
            }
            catch
            {
                SystemBackdrop = null;
                _usingMicaBackdrop = false;
            }
        }
        else if (!wantMica && _usingMicaBackdrop)
        {
            SystemBackdrop = null;
            _usingMicaBackdrop = false;
        }

        RootGrid.Background = _usingMicaBackdrop
            ? new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            : ResolveThemeBrush("WhatsNewSolidWindowBrush");

        LeftRailBorder.Background = _usingMicaBackdrop
            ? ResolveThemeBrush("WhatsNewRailBackgroundBrush")
            : ResolveThemeBrush("WhatsNewRailSolidBackgroundBrush");

        ApplyCaptionColors();
        UpdateChapterRowChrome();
        UpdatePagerChrome();
        RebuildKeycaps(_navigator.CurrentChapter);
    }

    private void ApplyCaptionColors()
    {
        MainWindow.ApplyCaptionColors(AppWindow.TitleBar, RootGrid.ActualTheme, _systemMonitor.IsHighContrast);
    }

    private void UpdateChapterRowChrome()
    {
        Brush selectedBg = ResolveThemeBrush("WhatsNewRowSelectedBgBrush");
        Brush selectedBorder = ResolveThemeBrush("WhatsNewRowSelectedBorderBrush");
        Brush selectedTitle = ResolveThemeBrush("WhatsNewRowSelectedTitleBrush");
        Brush selectedSubtitle = ResolveThemeBrush("WhatsNewRowSelectedSubtitleBrush");
        Brush idleTitle = ResolveThemeBrush("WhatsNewRowTitleBrush");
        Brush idleSubtitle = ResolveThemeBrush("WhatsNewRowSubtitleBrush");
        Brush iconActiveBg = ResolveThemeBrush("WhatsNewRowIconActiveBgBrush");
        Brush iconActiveFg = ResolveThemeBrush("WhatsNewRowIconActiveFgBrush");
        Brush iconIdleBg = ResolveThemeBrush("WhatsNewRowIconIdleBgBrush");
        Brush iconIdleFg = ResolveThemeBrush("WhatsNewRowIconIdleFgBrush");
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        for (int i = 0; i < _chapterRows.Length; i++)
        {
            bool selected = i == _navigator.SelectedIndex;
            _chapterRows[i].Background = selected ? selectedBg : transparent;
            _chapterRows[i].BorderBrush = selected ? selectedBorder : transparent;
            _chapterIndicators[i].Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            _chapterIconTiles[i].Background = selected ? iconActiveBg : iconIdleBg;
            _chapterIcons[i].Foreground = selected ? iconActiveFg : iconIdleFg;
            _chapterTitles[i].Foreground = selected ? selectedTitle : idleTitle;
            _chapterSubtitles[i].Foreground = selected ? selectedSubtitle : idleSubtitle;
            AutomationProperties.SetItemStatus(_chapterRows[i], selected ? "已选中" : "未选中");
        }
    }

    private void UpdatePagerChrome()
    {
        Brush activeBrush = ResolveThemeBrush("WhatsNewPagerDotActiveBrush");
        Brush idleBrush = ResolveThemeBrush("WhatsNewPagerDotIdleBrush");

        for (int i = 0; i < _pagerDotVisuals.Length; i++)
        {
            bool selected = i == _navigator.SelectedIndex;
            _pagerDotVisuals[i].Width = selected ? 22 : 7;
            _pagerDotVisuals[i].Background = selected ? activeBrush : idleBrush;
            AutomationProperties.SetItemStatus(_pagerDotButtons[i], selected ? "当前章节" : "未选中");
        }
    }

    private void RebuildKeycaps(WhatsNewChapter chapter)
    {
        KeycapsPanel.Children.Clear();
        IReadOnlyList<WhatsNewResolvedKeycap> resolved = WhatsNewContent.ResolveKeycaps(chapter, _shortcutDisplayProvider);

        Brush keyBg = ResolveThemeBrush("WhatsNewKeycapBgBrush");
        Brush keyBorder = ResolveThemeBrush("WhatsNewKeycapBorderBrush");
        Brush keyFg = ResolveThemeBrush("WhatsNewKeycapFgBrush");
        Brush labelFg = ResolveThemeBrush("WhatsNewSecondaryTextBrush");

        foreach (WhatsNewResolvedKeycap keycap in resolved)
        {
            var pill = new Border
            {
                Background = keyBg,
                BorderBrush = keyBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 2, 8, 2),
                MinWidth = 24,
                MinHeight = 24,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = keycap.Keys,
                    FontFamily = new FontFamily("Segoe UI Variable"),
                    FontSize = 11.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = keyFg,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };

            var label = new TextBlock
            {
                Text = keycap.Label,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 12,
                Foreground = labelFg,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var item = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
            };
            item.Children.Add(pill);
            item.Children.Add(label);
            AutomationProperties.SetName(item, keycap.AccessibilityLabel);
            KeycapsPanel.Children.Add(item);
        }

        // Keep Chapter 3 vector fallback synced with live resize gesture too.
        string? liveResize = _shortcutDisplayProvider?.GetDisplayString(ShortcutAction.GestureResizeBrush);
        FallbackResizeGestureText.Text = string.IsNullOrWhiteSpace(liveResize) ? "Alt+右键拖动" : liveResize;
    }

    private void RefreshChapterVisuals()
    {
        if (_closed) return;

        WhatsNewChapter chapter = _navigator.CurrentChapter;
        bool isDark = RootGrid.ActualTheme != ElementTheme.Light;

        FallbackEraserArt.Visibility = chapter.Id == WhatsNewChapterId.Eraser ? Visibility.Visible : Visibility.Collapsed;
        FallbackEyedropperArt.Visibility = chapter.Id == WhatsNewChapterId.Eyedropper ? Visibility.Visible : Visibility.Collapsed;
        FallbackShortcutsArt.Visibility = chapter.Id == WhatsNewChapterId.Shortcuts ? Visibility.Visible : Visibility.Collapsed;

        string? assetPath = WhatsNewMediaResolver.ResolveScreenshotPath(
            chapter.ScreenshotBaseName,
            isDark,
            _assetBaseDirectory);

        int revision = ++_mediaLoadRevision;
        if (assetPath == null)
        {
            ShowVectorFallback();
            return;
        }

        try
        {
            var bitmap = new BitmapImage
            {
                CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                UriSource = new Uri(assetPath, UriKind.Absolute),
            };
            bitmap.ImageFailed += (_, _) =>
            {
                if (_closed || revision != _mediaLoadRevision) return;
                ShowVectorFallback();
            };

            StageScreenshotImage.Source = bitmap;
            StageScreenshotImage.Visibility = Visibility.Visible;
            VectorFallbackViewbox.Visibility = Visibility.Collapsed;
            _usingBundledScreenshot = true;
        }
        catch
        {
            ShowVectorFallback();
        }
    }

    private void ShowVectorFallback()
    {
        StageScreenshotImage.Source = null;
        StageScreenshotImage.Visibility = Visibility.Collapsed;
        VectorFallbackViewbox.Visibility = Visibility.Visible;
        _usingBundledScreenshot = false;
    }

    private void OnFallbackCheckerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_closed) BuildFallbackCheckerboard();
    }

    private void RightStageGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_closed) return;
        double innerWidth = e.NewSize.Width - RightStageGrid.Padding.Left - RightStageGrid.Padding.Right;
        if (innerWidth > 2.0)
        {
            // Match exact 944:592 screenshot aspect ratio (+2 DIP for StageMatCard's 1px border)
            // so the card fills the full stage width without horizontal pillarbox or vertical dead space.
            double idealHeight = Math.Ceiling((innerWidth - 2.0) * 592.0 / 944.0) + 2.0;
            StageMediaRow.MaxHeight = Math.Max(136.0, idealHeight);
        }
    }

    private void BuildFallbackCheckerboard()
    {
        FallbackEraserCheckerCanvas.Children.Clear();
        Brush darkCell = ResolveThemeBrush("WhatsNewCheckerDarkBrush");
        const int cell = 14;
        double width = FallbackEraserCheckerCanvas.ActualWidth > 0 ? FallbackEraserCheckerCanvas.ActualWidth : 280;
        double height = FallbackEraserCheckerCanvas.ActualHeight > 0 ? FallbackEraserCheckerCanvas.ActualHeight : 230;
        int cols = (int)Math.Ceiling(width / cell);
        int rows = (int)Math.Ceiling(height / cell);
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (((r + c) & 1) == 0) continue;
                double w = Math.Min(cell, Math.Max(0, width - c * cell));
                double h = Math.Min(cell, Math.Max(0, height - r * cell));
                if (w <= 0 || h <= 0) continue;
                var rect = new Rectangle
                {
                    Width = w,
                    Height = h,
                    Fill = darkCell,
                };
                Canvas.SetLeft(rect, c * cell);
                Canvas.SetTop(rect, r * cell);
                FallbackEraserCheckerCanvas.Children.Add(rect);
            }
        }
    }

    private void PlayEntranceIfAllowed()
    {
        if (_closed) return;
        if (_systemMonitor.ReduceMotion)
        {
            SnapVisualsToRest();
            return;
        }

        Visual rootVisual = ElementCompositionPreview.GetElementVisual(RootGrid);
        Compositor compositor = rootVisual.Compositor;
        CubicBezierEasingFunction ease = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.1f, 0.9f),
            new Vector2(0.2f, 1.0f));

        ScalarKeyFrameAnimation fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(180);
        rootVisual.StartAnimation("Opacity", fade);
    }

    private void PlayStageTransitionIfAllowed()
    {
        if (_closed) return;
        if (_systemMonitor.ReduceMotion)
        {
            SnapVisualsToRest();
            return;
        }

        AnimateElementSettle(StageVisualHost, 0.45f, 4f, 160);
        AnimateElementSettle(StageCopyPanel, 0.35f, 6f, 180);
    }

    private static void AnimateElementSettle(UIElement element, float startOpacity, float startOffsetY, int durationMs)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        Visual visual = ElementCompositionPreview.GetElementVisual(element);
        Compositor compositor = visual.Compositor;
        CubicBezierEasingFunction ease = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.1f, 0.9f),
            new Vector2(0.2f, 1.0f));

        ScalarKeyFrameAnimation opacity = compositor.CreateScalarKeyFrameAnimation();
        opacity.InsertKeyFrame(0f, startOpacity);
        opacity.InsertKeyFrame(1f, 1f, ease);
        opacity.Duration = TimeSpan.FromMilliseconds(durationMs);

        Vector3KeyFrameAnimation translate = compositor.CreateVector3KeyFrameAnimation();
        translate.InsertKeyFrame(0f, new Vector3(0f, startOffsetY, 0f));
        translate.InsertKeyFrame(1f, Vector3.Zero, ease);
        translate.Duration = TimeSpan.FromMilliseconds(durationMs);

        visual.StartAnimation("Opacity", opacity);
        visual.StartAnimation("Translation", translate);
    }

    private void SnapVisualsToRest()
    {
        SnapSingleVisual(RootGrid);
        SnapSingleVisual(StageVisualHost);
        SnapSingleVisual(StageCopyPanel);
    }

    private static void SnapSingleVisual(UIElement element)
    {
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            Visual visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");
            visual.Opacity = 1f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
        catch { }
    }

    private Brush ResolveThemeBrush(string resourceKey)
    {
        string themeKey = _systemMonitor.IsHighContrast
            ? "HighContrast"
            : RootGrid.ActualTheme == ElementTheme.Light ? "Light" : "Dark";

        if (RootGrid.Resources.ThemeDictionaries.TryGetValue(themeKey, out object? dictObj) &&
            dictObj is ResourceDictionary themeDict &&
            themeDict.TryGetValue(resourceKey, out object? themeVal) &&
            themeVal is Brush themeBrush)
        {
            return themeBrush;
        }

        if (RootGrid.Resources.TryGetValue(resourceKey, out object? localObj) && localObj is Brush localBrush)
        {
            return localBrush;
        }

        if (Application.Current?.Resources.TryGetValue(resourceKey, out object? appObj) == true && appObj is Brush appBrush)
        {
            return appBrush;
        }

        return new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private static bool IsKeyDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_closed) return;

        bool ctrl = IsKeyDown(VirtualKey.Control);
        bool alt = IsKeyDown(VirtualKey.Menu);
        bool shift = IsKeyDown(VirtualKey.Shift);

        // Preserve standard Windows Alt+F4 close behavior.
        if (alt && e.Key == VirtualKey.F4)
        {
            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }

        if (ctrl && !alt && e.Key == VirtualKey.W)
        {
            e.Handled = true;
            Close();
            return;
        }

        if (e.Key == VirtualKey.Enter && !ctrl && !alt)
        {
            object? focused = FocusManager.GetFocusedElement(RootGrid.XamlRoot);
            if (ReferenceEquals(focused, ChapterActionButton))
            {
                return; // Let Chapter 3 CTA button invoke Shortcut Manager cleanly.
            }
            e.Handled = true;
            Close();
            return;
        }

        if (!ctrl && !alt)
        {
            switch (e.Key)
            {
                case VirtualKey.Left:
                case VirtualKey.Up:
                    SelectChapter(_navigator.SelectedIndex - 1);
                    e.Handled = true;
                    return;

                case VirtualKey.Right:
                case VirtualKey.Down:
                    SelectChapter(_navigator.SelectedIndex + 1);
                    e.Handled = true;
                    return;
            }

            if (!shift)
            {
                int? digitChapter = e.Key switch
                {
                    VirtualKey.Number1 or VirtualKey.NumberPad1 => 0,
                    VirtualKey.Number2 or VirtualKey.NumberPad2 => 1,
                    VirtualKey.Number3 or VirtualKey.NumberPad3 => 2,
                    _ => null,
                };
                if (digitChapter is { } target)
                {
                    SelectChapter(target);
                    e.Handled = true;
                }
            }
        }
    }

    private void ChapterRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && int.TryParse(tag, out int index))
        {
            SelectChapter(index);
        }
    }

    private void PagerPrev_Click(object sender, RoutedEventArgs e) => SelectChapter(_navigator.SelectedIndex - 1);

    private void PagerNext_Click(object sender, RoutedEventArgs e) => SelectChapter(_navigator.SelectedIndex + 1);

    private void PrimaryCta_Click(object sender, RoutedEventArgs e) => Close();

    private void SyncAutoPresentCheckBox()
    {
        AutoPresentErrorText.Visibility = Visibility.Collapsed;
        AutoPresentErrorText.Text = string.Empty;
        if (_state == null)
        {
            AutoPresentDisabledCheckBox.Visibility = Visibility.Collapsed;
            return;
        }

        AutoPresentDisabledCheckBox.Visibility = Visibility.Visible;
        AutoPresentDisabledCheckBox.IsChecked = _state.AutoPresentDisabled;
    }

    private void AutoPresentDisabledCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_closed || _state == null) return;

        bool disabled = AutoPresentDisabledCheckBox.IsChecked == true;
        if (_state.TrySetAutoPresentDisabled(disabled, out string? error))
        {
            AutoPresentErrorText.Visibility = Visibility.Collapsed;
            AutoPresentErrorText.Text = string.Empty;
            return;
        }

        AutoPresentErrorText.Text = string.IsNullOrWhiteSpace(error)
            ? "无法保存新特性显示偏好。"
            : error;
        AutoPresentErrorText.Visibility = Visibility.Visible;

        // Defer checkbox revert outside Click handling so WinUI's ToggleButton state machine
        // never re-enters an endless toggle loop when storage remains unwritable.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || _state == null) return;
            AutoPresentDisabledCheckBox.IsChecked = _state.AutoPresentDisabled;
        });
    }

    private void ChapterAction_Click(object sender, RoutedEventArgs e)
    {
        _onOpenShortcutSettings?.Invoke();
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (_closed) return;
        _closed = true;

        _mediaLoadRevision++;
        SnapVisualsToRest();

        RootGrid.Loaded -= OnRootLoaded;
        RootGrid.ActualThemeChanged -= OnActualThemeChanged;
        FallbackEraserCheckerCanvas.SizeChanged -= OnFallbackCheckerSizeChanged;

        if (_shortcutDisplayProvider != null)
        {
            _shortcutDisplayProvider.Changed -= OnShortcutsChanged;
        }

        _systemMonitor.PreferencesChanged -= OnSystemPreferencesChanged;
        _systemMonitor.DpiChanged -= OnWindowDpiChanged;
        _systemMonitor.Dispose();

        StageScreenshotImage.Source = null;
        SystemBackdrop = null;
        _usingMicaBackdrop = false;
        _onOpenShortcutSettings = null;
    }
}
