using System;
using System.Collections.Generic;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using InkStone.App.Controls;
using InkStone.App.Models;
using InkStone.App.Native;
using InkStone.App.Shortcuts;

namespace InkStone.App.Views;

public sealed partial class StudioView : UserControl
{
    private const double PreferredCanvasWidth = 320;
    private const double MinimumInspectorWidth = 252;
    private const double MaximumInspectorWidth = 420;
    private const double DefaultInspectorWidth = 304;
    private const double InspectorSplitterWidth = 6;

    private StudioViewModel? _viewModel;
    private readonly WindowThemeChangeListener _themeListener = new();
    private readonly Dictionary<InkTool, Button> _toolButtons = [];
    private readonly Dictionary<InkTool, Border> _toolIndicators = [];
    private readonly Dictionary<StudioPanelKind, FloatingPanelWindow> _floatingWindows = [];
    private Button? _referenceButton;

    private ColorStudioPanel? _colorPanel;
    private BrushStudioPanel? _brushStudioPanel;
    private StrokeOptimizationPanel? _strokeOptimizationPanel;
    private GradientPanel? _gradientPanel;
    private LayersPanel? _layersPanel;
    private BrushLibraryPanel? _brushLibraryPanel;

    private bool _draggingWidthSplitter;
    private double _splitterStartX;
    private double _splitterStartWidth;

    private bool _draggingRowSplitter;
    private double _rowStartY;
    private double _rowStartTopHeight;

    private Window? _ownerWindow;

    public CanvasControl CanvasControl => Canvas;
    public event Action? ReferenceImageRequested;

    public StudioView()
    {
        InitializeComponent();
        BuildToolRail();
        var colorFlyout = ColorSwatch.CreateColorContextFlyout(() => _viewModel);
        FgColorSwatchButton.ContextFlyout = colorFlyout;
        BgColorSwatchButton.ContextFlyout = colorFlyout;
        Canvas.SizeChanged += (_, e) => BottomToolBar.SetCanvasWidth(e.NewSize.Width);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += OnActualThemeChanged;
    }

    public void Initialize(StudioViewModel viewModel, Window ownerWindow)
    {
        _ownerWindow = ownerWindow;
        _viewModel = viewModel;
        Canvas.ViewModel = viewModel;
        BottomToolBar.ViewModel = viewModel;

        _colorPanel = new ColorStudioPanel { ViewModel = viewModel };
        _brushStudioPanel = new BrushStudioPanel { ViewModel = viewModel };
        _strokeOptimizationPanel = new StrokeOptimizationPanel(viewModel);
        _gradientPanel = new GradientPanel { ViewModel = viewModel };
        _layersPanel = new LayersPanel { ViewModel = viewModel };
        _brushLibraryPanel = new BrushLibraryPanel { ViewModel = viewModel };

        ColorPanelSlot.Content = _colorPanel;
        BrushStudioPanelSlot.Content = _brushStudioPanel;
        StrokeOptimizationSlot.Content = _strokeOptimizationPanel;
        GradientPanelSlot.Content = _gradientPanel;
        LayersPanelSlot.Content = _layersPanel;
        BrushLibraryPanelSlot.Content = _brushLibraryPanel;

        viewModel.StateSynced += SyncUI;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.ViewportMetricsChanged += UpdateViewportReadouts;
        viewModel.ShortcutsDisplayChanged += OnShortcutsDisplayChanged;
        viewModel.FocusCanvasRequested += OnFocusCanvasRequested;
        viewModel.PanelDetachRequested += DetachPanel;
        viewModel.PanelDockRequested += DockPanel;
        viewModel.ShowBrushLibraryRequested += ShowBrushLibrary;
        viewModel.ShowBrushParametersRequested += ShowBrushParameters;
        viewModel.ShowGradientPanelRequested += ShowGradientPanel;
        viewModel.FocusBrushSearchRequested += () =>
        {
            ShowBrushLibrary();
            _brushLibraryPanel?.FocusSearch();
        };

        RefreshDynamicShortcuts();
        SyncUI();
        UpdateViewportReadouts();
    }

    private void Canvas_DragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = e.AllowedOperations & DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "添加图片为图层";
        e.Handled = true;
    }

    private async void Canvas_Drop(object sender, DragEventArgs e)
    {
        if (_viewModel == null || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.Handled = true;
        var deferral = e.GetDeferral();
        var project = _viewModel.ActiveProjectId;
        var path = _viewModel.ActiveFilePath;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            if (_viewModel.IsGalleryVisible || _viewModel.ActiveProjectId != project || _viewModel.ActiveFilePath != path) return;
            var files = items.OfType<StorageFile>().Where(RasterImagePicker.Supports).ToList();
            foreach (var file in files) _viewModel.PlaceImage(file.Path);
            if (files.Count == 0) _viewModel.RaiseNotification("请拖入 PNG、JPEG、TIFF、BMP 或 WebP 图片");
        }
        catch (Exception ex)
        {
            _viewModel.RaiseNotification($"无法添加图片：{ex.Message}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        InspectorSplitter.CursorShape = InputSystemCursorShape.SizeWestEast;
        InnerRowSplitter.CursorShape = InputSystemCursorShape.SizeNorthSouth;
        _themeListener.Attach(this, () => DispatcherQueue.TryEnqueue(SyncRailSwatches));
        RefreshDynamicShortcuts();
        SyncRailSwatches();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _themeListener.Detach();
    }

    private void OnShortcutsDisplayChanged()
    {
        if (DispatcherQueue.HasThreadAccess) RefreshDynamicShortcuts();
        else DispatcherQueue.TryEnqueue(RefreshDynamicShortcuts);
    }

    private void OnFocusCanvasRequested()
    {
        if (DispatcherQueue.HasThreadAccess) Canvas.Focus(FocusState.Programmatic);
        else DispatcherQueue.TryEnqueue(() => Canvas.Focus(FocusState.Programmatic));
    }

    private void ToolRailScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double availH = e.NewSize.Height;
        int children = ToolRailStack.Children.Count;
        int dividers = ToolRailStack.Children.OfType<Rectangle>().Count();
        double regularHeight = ToolRailScroll.Padding.Top + ToolRailScroll.Padding.Bottom
            + (children - dividers) * 32 + dividers * 9 + Math.Max(0, children - 1) * 2;
        bool compact = availH > 0 && availH < regularHeight;
        double btnH = compact ? 27.0 : 32.0;
        double divMargin = compact ? 2.0 : 4.0;
        ToolRailStack.Spacing = compact ? 1.0 : 2.0;

        foreach (UIElement child in ToolRailStack.Children)
        {
            if (child is Grid host)
            {
                host.Height = btnH;
                foreach (UIElement inner in host.Children)
                {
                    if (inner is Button b) b.Height = btnH;
                    else if (inner is Border ind) ind.Height = compact ? 14.0 : 16.0;
                }
            }
            else if (child is Rectangle rect)
            {
                rect.Margin = new Thickness(0, divMargin, 0, divMargin);
            }
        }
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        foreach (var win in _floatingWindows.Values)
        {
            win.UpdateTheme(ActualTheme);
        }
        RefreshToolRailBrushes();
        SyncRailSwatches();
    }

    internal void RefreshToolRailBrushes()
    {
        Brush dividerBrush = ThemeResourceHelper.GetBrush(this, "DividerStrokeColorDefaultBrush");
        foreach (UIElement child in ToolRailStack.Children)
        {
            if (child is Rectangle rect) rect.Fill = dividerBrush;
        }
        SyncToolRailSelection();
    }

    private void SyncRailSwatches()
    {
        if (_viewModel == null) return;
        ColorSwatch.SetColor(RailForegroundSwatch, FgColorSwatchButton, _viewModel.ForegroundColor, _viewModel.IsTransparentForeground, isForegroundSlot: true);
        ColorSwatch.SetColor(RailBackgroundSwatch, BgColorSwatchButton, _viewModel.BackgroundColor, _viewModel.IsTransparentBackground, isForegroundSlot: false);
    }

    private void RefreshDynamicShortcuts()
    {
        foreach (var (tool, btn) in _toolButtons)
        {
            if (tool == InkTool.Bucket)
            {
                var fillTool = _viewModel?.ActiveFillTool ?? InkTool.Bucket;
                var action = ShortcutActionMetadata.ActionForTool(fillTool);
                string cycleHint = _viewModel?.ShortcutDisplayProvider?.GetDisplayString(ShortcutAction.ToolCycleFill) is { Length: > 0 } cycleKey
                    ? $"右键切换油漆桶/渐变 ({cycleKey})"
                    : "右键切换油漆桶/渐变";
                ToolTipService.SetToolTip(btn, ColorSwatch.FormatDynamicTooltip(_viewModel, fillTool.Title(), action, cycleHint));
            }
            else if (tool == InkTool.Eraser)
            {
                ToolTipService.SetToolTip(btn, ColorSwatch.FormatDynamicTooltip(_viewModel, tool.Title(), ShortcutAction.ToolEraser, "右键打开橡皮笔刷选项"));
            }
            else
            {
                var action = ShortcutActionMetadata.ActionForTool(tool);
                ToolTipService.SetToolTip(btn, ColorSwatch.FormatDynamicTooltipWithParens(_viewModel, tool.Title(), action));
            }
        }

        if (_referenceButton != null)
        {
            ToolTipService.SetToolTip(_referenceButton, ColorSwatch.FormatDynamicTooltipWithParens(_viewModel, "打开参考图窗口", ShortcutAction.PanelReference));
        }

        ToolTipService.SetToolTip(BgColorSwatchButton, ColorSwatch.FormatDynamicTooltip(_viewModel, "背景色", ShortcutAction.ColorSwap, "点击交换，右键可设透明"));
        ToolTipService.SetToolTip(FgColorSwatchButton, ColorSwatch.FormatDynamicTooltip(_viewModel, "前景色", ShortcutAction.ColorToggleTransparent, "点击打开颜色面板，右键更多操作"));
        ToolTipService.SetToolTip(OrientationResetButton, ColorSwatch.FormatDynamicTooltipWithParens(_viewModel, "点击重置画布旋转与翻转", ShortcutAction.ViewResetOrientation));
        ToolTipService.SetToolTip(FlipHButton, ColorSwatch.FormatDynamicTooltipWithParens(_viewModel, "水平翻转视图", ShortcutAction.ViewFlipHorizontal));
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StudioViewModel.ActiveLayerStatusText)) UpdateLayerStatusReadout();
        if (e.PropertyName == nameof(StudioViewModel.WandTolerance) && _viewModel?.ActiveTool == InkTool.Wand)
            BottomToolBar.Refresh();
        if (e.PropertyName is nameof(StudioViewModel.ForegroundColor)
            or nameof(StudioViewModel.BackgroundColor)
            or nameof(StudioViewModel.IsTransparentForeground)
            or nameof(StudioViewModel.IsTransparentBackground))
        {
            SyncRailSwatches();
        }
    }

    private void UpdateLayerStatusReadout()
    {
        if (_viewModel == null) return;
        StatusBarLayerText.Text = string.IsNullOrEmpty(_viewModel.ActiveLayerStatusText) ? "无活动图层" : _viewModel.ActiveLayerStatusText;
    }

    private void UpdateViewportReadouts()
    {
        if (_viewModel == null) return;
        string zoom = $"{_viewModel.PixelZoomPercent:F1}%";
        if (ZoomPercentText.Text != zoom)
        {
            ZoomPercentText.Text = zoom;
            AutomationProperties.SetItemStatus(ZoomDropDown, zoom);
        }
        if (FlipHButton.IsChecked != _viewModel.IsViewFlippedH) FlipHButton.IsChecked = _viewModel.IsViewFlippedH;
        if (OrientationResetButton.IsEnabled != _viewModel.HasOrientationTransform)
            OrientationResetButton.IsEnabled = _viewModel.HasOrientationTransform;

        double verticalFlipOpacity = _viewModel.IsViewFlippedV ? 1 : 0;
        if (VerticalFlipIndicator.Opacity != verticalFlipOpacity) VerticalFlipIndicator.Opacity = verticalFlipOpacity;
        string rotation = _viewModel.RotationHudText;
        if (OrientationText.Text != rotation) OrientationText.Text = rotation;
        string orientationStatus = _viewModel.OrientationHudText;
        if (AutomationProperties.GetItemStatus(OrientationResetButton) != orientationStatus)
            AutomationProperties.SetItemStatus(OrientationResetButton, orientationStatus);
    }

    public void CloseAllFloatingPanels()
    {
        foreach (var kind in new List<StudioPanelKind>(_floatingWindows.Keys))
        {
            DockPanel(kind);
        }
    }

    // ── Docked Left 13-Tool Fluent Rail (with 3px left accent indicator) ────
    private static readonly (InkTool Tool, string Glyph, bool DividerBefore)[] RailSpec =
    [
        (InkTool.Brush,     "\uEE56", false),
        (InkTool.Smudge,    "PATH:Smudge", false),
        (InkTool.Eraser,    "\uE75C", false),
        (InkTool.Willow,    "PATH:Willow", false),
        (InkTool.Bucket,    "PATH:Bucket", false),
        (InkTool.Picker,    "\uEF3C", false),
        (InkTool.Lasso,     "PATH:Lasso", true),
        (InkTool.Wand,      "PATH:Wand", false),
        (InkTool.Move,      "\uE7C2", true),
        (InkTool.Liquify,   "\uEB42", false), // Drop
        (InkTool.Transform, "\uE7A8", false),
        (InkTool.Hand,      "PATH:Hand", true),
        (InkTool.Zoom,      "\uE71E", false),
    ];

    private static IconElement CreateToolIcon(string spec)
    {
        if (!spec.StartsWith("PATH:", StringComparison.Ordinal))
        {
            return new FontIcon { Glyph = spec, FontSize = 15 };
        }

        string data = spec switch
        {
            "PATH:Willow" =>
                "M1,15 Q3,12.6 4.1,9.5 C4.2,5.2 9.3,2.9 15,1 C14.2,6.3 11,11.6 5.6,12 Q3.7,14.5 2.1,15.8 Z M5.5,11 Q9.1,8.8 12.7,3.9 Q8,7.6 5.5,11 Z",
            "PATH:Wand" =>
                "M1,13.2 L9.7,4.5 Q10.2,4 10.7,4.5 L12,5.8 Q12.5,6.3 12,6.8 L3.3,15.5 Q2.8,16 2.3,15.5 L1,14.2 Q0.5,13.7 1,13.2 Z M8.4,7.3 L9.2,8.1 L11,6.3 L10.2,5.5 Z M4,1 L4.6,3 L6.5,3.7 L4.6,4.3 L4,6.3 L3.3,4.3 L1.4,3.7 L3.3,3 Z M13.9,0 L14.4,1.5 L16,2 L14.4,2.5 L13.9,4 L13.4,2.5 L11.9,2 L13.4,1.5 Z M13.6,9 L14.2,10.8 L16,11.4 L14.2,12 L13.6,13.8 L13,12 L11.2,11.4 L13,10.8 Z",
            "PATH:Bucket" =>
                "M 6.3,1.2 C 6.7,0.8 7.3,0.8 7.7,1.2 L 13.4,6.9 C 13.8,7.3 13.8,7.9 13.4,8.3 L 8.3,13.4 C 7.5,14.2 6.2,14.2 5.4,13.4 L 1.6,9.6 C 0.8,8.8 0.8,7.5 1.6,6.7 L 5.6,2.7 L 4.5,1.6 C 4.2,1.3 4.2,0.8 4.5,0.5 C 4.8,0.2 5.3,0.2 5.6,0.5 Z M 7.0,2.8 L 3.0,6.8 L 11.0,6.8 Z M 13.8,9.8 C 13.8,9.8 15.8,12.2 15.8,13.6 C 15.8,14.7 14.9,15.6 13.8,15.6 C 12.7,15.6 11.8,14.7 11.8,13.6 C 11.8,12.2 13.8,9.8 13.8,9.8 Z",
            "PATH:Gradient" =>
                "M 2,1.5 L 14,1.5 C 14.8,1.5 15.5,2.2 15.5,3 L 15.5,13 C 15.5,13.8 14.8,14.5 14,14.5 L 2,14.5 C 1.2,14.5 0.5,13.8 0.5,13 L 0.5,3 C 0.5,2.2 1.2,1.5 2,1.5 Z M 2,3 L 2,13 L 7.5,13 L 7.5,3 Z M 9.5,3 L 9.5,13 L 11,13 L 11,3 Z M 12.5,3 L 12.5,13 L 14,13 L 14,3 Z",
            "PATH:Smudge" =>
                "M 7.5,1.2 C 8.5,1.2 9.3,2.0 9.3,3.0 L 9.3,6.4 L 10.6,6.4 C 11.4,6.4 12.0,6.9 12.2,7.6 L 13.0,7.6 C 13.8,7.6 14.5,8.3 14.5,9.1 L 14.5,11.8 C 14.5,13.8 12.9,15.4 10.9,15.4 L 7.2,15.4 C 5.6,15.4 4.3,14.4 3.8,12.9 L 2.5,9.5 C 2.2,8.7 2.6,7.8 3.4,7.5 C 4.2,7.2 5.0,7.6 5.4,8.3 L 5.7,9.0 L 5.7,3.0 C 5.7,2.0 6.5,1.2 7.5,1.2 Z M 1.2,3.4 C 2.0,2.7 3.2,2.7 4.0,3.4 L 4.0,4.8 C 3.2,4.2 2.0,4.2 1.2,4.8 Z",
            "PATH:Lasso" =>
                "M 8.5,1.5 C 12.6,1.5 15.5,4.1 15.5,7.3 C 15.5,10.5 12.6,13.0 8.5,13.0 C 7.4,13.0 6.3,12.8 5.4,12.5 C 4.9,13.5 3.9,14.8 2.4,15.2 C 1.8,15.3 1.3,14.9 1.4,14.3 C 1.6,13.4 2.5,12.5 3.7,11.7 C 2.1,10.6 1.2,9.1 1.2,7.3 C 1.2,4.1 4.4,1.5 8.5,1.5 Z M 8.5,3.1 C 5.3,3.1 2.8,5.0 2.8,7.3 C 2.8,9.6 5.3,11.4 8.5,11.4 C 11.7,11.4 13.9,9.6 13.9,7.3 C 13.9,5.0 11.7,3.1 8.5,3.1 Z",
            "PATH:Hand" =>
                "M 7.8,1.0 C 8.4,1.0 8.9,1.5 8.9,2.1 L 8.9,7.2 L 9.6,7.2 L 9.6,2.3 C 9.6,1.7 10.1,1.2 10.7,1.2 C 11.3,1.2 11.8,1.7 11.8,2.3 L 11.8,7.6 L 12.5,7.6 L 12.5,3.8 C 12.5,3.2 13.0,2.7 13.6,2.7 C 14.2,2.7 14.7,3.2 14.7,3.8 L 14.7,10.4 C 14.7,13.2 12.4,15.4 9.6,15.4 L 7.6,15.4 C 5.6,15.4 3.9,14.2 3.1,12.4 L 1.4,8.6 C 1.1,7.9 1.4,7.1 2.1,6.8 C 2.8,6.5 3.6,6.8 3.9,7.5 L 5.0,9.6 L 5.0,2.7 C 5.0,2.1 5.5,1.6 6.1,1.6 C 6.7,1.6 7.2,2.1 7.2,2.7 L 7.2,7.2 L 6.7,7.2 L 6.7,2.1 C 6.7,1.5 7.2,1.0 7.8,1.0 Z",
            _ => "M 2,2 L 14,2 L 14,14 L 2,14 Z",
        };

        string xaml =
            $"<PathIcon xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" Width=\"16\" Height=\"16\" Data=\"{data}\" />";
        return (IconElement)XamlReader.Load(xaml);
    }

    private void BuildToolRail()
    {
        ToolRailStack.Children.Clear();
        _toolButtons.Clear();
        _toolIndicators.Clear();

        foreach (var (tool, glyph, dividerBefore) in RailSpec)
        {
            if (dividerBefore)
            {
                ToolRailStack.Children.Add(new Rectangle
                {
                    Width = 24,
                    Height = 1,
                    Margin = new Thickness(0, 4, 0, 4),
                    Fill = ThemeResourceHelper.GetBrush(this, "DividerStrokeColorDefaultBrush"),
                });
            }

            var host = new Grid { Width = 44, Height = 32 };

            var indicator = new Border
            {
                Width = 3,
                Height = 16,
                CornerRadius = new CornerRadius(1.5),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(1, 0, 0, 0),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
            };

            var btn = CreateRailButton(CreateToolIcon(glyph));
            btn.Tag = tool;

            if (tool == InkTool.Bucket)
            {
                var flyout = new MenuFlyout();
                var bucketItem = new MenuFlyoutItem { Text = "油漆桶", Icon = CreateToolIcon("PATH:Bucket") };
                bucketItem.Click += (_, _) =>
                {
                    _viewModel?.SelectTool(InkTool.Bucket);
                    _viewModel?.RequestFocusCanvas();
                };
                var gradItem = new MenuFlyoutItem { Text = "渐变", Icon = CreateToolIcon("PATH:Gradient") };
                gradItem.Click += (_, _) =>
                {
                    _viewModel?.SelectTool(InkTool.Gradient);
                    _viewModel?.RequestFocusCanvas();
                };
                flyout.Items.Add(bucketItem);
                flyout.Items.Add(gradItem);
                flyout.Opening += (_, _) =>
                {
                    var sp = _viewModel?.ShortcutDisplayProvider;
                    bucketItem.KeyboardAcceleratorTextOverride = sp?.FormatShortcut(ShortcutAction.ToolBucket) ?? string.Empty;
                    gradItem.KeyboardAcceleratorTextOverride = sp?.FormatShortcut(ShortcutAction.ToolGradient) ?? string.Empty;
                };
                btn.ContextFlyout = flyout;
            }
            else if (tool == InkTool.Eraser)
            {
                var eraserFlyout = new MenuFlyout();
                var openLibItem = new MenuFlyoutItem
                {
                    Text = "打开笔刷库选择橡皮…",
                    Icon = new FontIcon { Glyph = "\uE8F1" },
                };
                openLibItem.Click += (_, _) =>
                {
                    if (_viewModel == null) return;
                    _viewModel.SelectTool(InkTool.Eraser);
                    _viewModel.RequestShowBrushLibrary();
                };

                var syncItem = new MenuFlyoutItem
                {
                    Text = "同步当前画笔作为橡皮",
                    Icon = new FontIcon { Glyph = "\uE895" },
                };
                syncItem.Click += (_, _) =>
                {
                    if (_viewModel == null) return;
                    _viewModel.SyncEraserToCurrentBrush();
                    _viewModel.RequestFocusCanvas();
                };

                var resetEraserItem = new MenuFlyoutItem
                {
                    Text = "重置当前橡皮参数",
                    Icon = new FontIcon { Glyph = "\uE777" },
                };
                resetEraserItem.Click += (_, _) =>
                {
                    if (_viewModel == null) return;
                    if (_viewModel.ActiveTool != InkTool.Eraser) _viewModel.SelectTool(InkTool.Eraser);
                    _viewModel.ResetCurrentBrushPreset();
                    _viewModel.RequestFocusCanvas();
                };

                eraserFlyout.Items.Add(openLibItem);
                eraserFlyout.Items.Add(syncItem);
                eraserFlyout.Items.Add(new MenuFlyoutSeparator());
                eraserFlyout.Items.Add(resetEraserItem);
                eraserFlyout.Opening += (_, _) =>
                {
                    var sp = _viewModel?.ShortcutDisplayProvider;
                    openLibItem.KeyboardAcceleratorTextOverride = sp?.FormatShortcut(ShortcutAction.PanelBrushLibrary) ?? string.Empty;
                    syncItem.KeyboardAcceleratorTextOverride = sp?.FormatShortcut(ShortcutAction.EraserSyncToCurrentBrush) ?? string.Empty;
                };
                btn.ContextFlyout = eraserFlyout;
            }

            AutomationProperties.SetAutomationId(btn, $"BtnTool_{tool}");
            AutomationProperties.SetName(btn, tool.Title());
            ToolTipService.SetToolTip(btn, tool.Title());
            btn.Click += (_, _) =>
            {
                if (_viewModel == null) return;
                _viewModel.SelectTool(tool == InkTool.Bucket ? _viewModel.ActiveFillTool : tool);
                _viewModel.RequestFocusCanvas();
            };

            host.Children.Add(btn);
            host.Children.Add(indicator);

            _toolButtons[tool] = btn;
            _toolIndicators[tool] = indicator;
            ToolRailStack.Children.Add(host);
        }

        _referenceButton = CreateRailButton(CreateToolIcon(((char)Symbol.Pictures).ToString()));
        AutomationProperties.SetAutomationId(_referenceButton, "BtnReferenceImage");
        AutomationProperties.SetName(_referenceButton, "参考图窗口");
        ToolTipService.SetToolTip(_referenceButton, "打开参考图窗口");
        _referenceButton.Click += (_, _) => ReferenceImageRequested?.Invoke();
        var referenceHost = new Grid { Width = 44, Height = 32 };
        referenceHost.Children.Add(_referenceButton);
        ToolRailStack.Children.Add(referenceHost);
    }

    private static Button CreateRailButton(IconElement icon) => new()
    {
        Width = 36,
        Height = 32,
        Padding = new Thickness(0),
        CornerRadius = new CornerRadius(4),
        BorderThickness = new Thickness(0),
        HorizontalAlignment = HorizontalAlignment.Center,
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        Content = icon,
    };

    private void SyncToolRailSelection()
    {
        if (_viewModel == null) return;
        Brush activeBg = ThemeResourceHelper.GetBrush(this, "ToolActiveBackgroundBrush");
        Brush activeFg = ThemeResourceHelper.GetBrush(this, "ToolActiveForegroundBrush");
        Brush accentBrush = ThemeResourceHelper.GetBrush(this, "AccentFillColorDefaultBrush");
        var clearBg = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        foreach (var (tool, btn) in _toolButtons)
        {
            bool selected = tool == InkTool.Bucket
                ? _viewModel.ActiveTool is InkTool.Bucket or InkTool.Gradient
                : _viewModel.ActiveTool == tool;

            btn.Background = selected ? activeBg : clearBg;
            if (selected) btn.Foreground = activeFg;
            else btn.ClearValue(Control.ForegroundProperty);

            if (_toolIndicators.TryGetValue(tool, out var indicator))
            {
                indicator.Background = accentBrush;
                indicator.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            }

            if (tool == InkTool.Bucket)
            {
                string desiredSpec = _viewModel.ActiveFillTool == InkTool.Gradient ? "PATH:Gradient" : "PATH:Bucket";
                if (btn.Tag as string != desiredSpec)
                {
                    btn.Content = CreateToolIcon(desiredSpec);
                    btn.Tag = desiredSpec;
                    RefreshDynamicShortcuts();
                }
                AutomationProperties.SetName(btn, _viewModel.ActiveFillTool.Title());
            }
        }
    }

    private void SyncUI()
    {
        if (_viewModel == null) return;

        SyncRailSwatches();

        bool visible = _viewModel.IsInspectorVisible;
        InspectorContainer.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        InspectorSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        SplitterColumn.Width = new GridLength(visible ? InspectorSplitterWidth : 0);
        UpdateInspectorWidth();
        if (!_draggingRowSplitter) ApplyInspectorSplitRatio();

        TabToolItem.Text = _viewModel.ActiveTool == InkTool.Gradient ? "渐变" : "笔刷设置";

        var upperTab = UpperSelectorBar.Items[_viewModel.UpperInspectorTabIndex];
        if (UpperSelectorBar.SelectedItem != upperTab) UpperSelectorBar.SelectedItem = upperTab;

        if (_viewModel.LowerInspectorTabIndex == 0 && !TabLayersItem.IsSelected)
            LowerSelectorBar.SelectedItem = TabLayersItem;
        else if (_viewModel.LowerInspectorTabIndex == 1 && !TabLibraryItem.IsSelected)
            LowerSelectorBar.SelectedItem = TabLibraryItem;

        UpdatePanelSlotVisibility();
        SyncToolRailSelection();
        UpdateLayerStatusReadout();
    }

    private StudioPanelKind CurrentUpperKind() =>
        UpperSelectorBar.SelectedItem == TabStrokeItem ? StudioPanelKind.StrokeOptimization :
        UpperSelectorBar.SelectedItem == TabToolItem ? StudioPanelKind.Parameters : StudioPanelKind.Color;

    private StudioPanelKind CurrentLowerKind() =>
        LowerSelectorBar.SelectedItem == TabLibraryItem ? StudioPanelKind.Library : StudioPanelKind.Layers;

    private void UpdatePanelSlotVisibility()
    {
        if (_viewModel == null) return;
        var upperKind = CurrentUpperKind();
        bool isGradient = upperKind == StudioPanelKind.Parameters && _viewModel.ActiveTool == InkTool.Gradient;
        bool upperDetached = !isGradient && _floatingWindows.ContainsKey(upperKind);

        ColorPanelSlot.Visibility = upperKind == StudioPanelKind.Color && !upperDetached ? Visibility.Visible : Visibility.Collapsed;
        BrushStudioPanelSlot.Visibility = upperKind == StudioPanelKind.Parameters && !isGradient && !upperDetached ? Visibility.Visible : Visibility.Collapsed;
        StrokeOptimizationSlot.Visibility = upperKind == StudioPanelKind.StrokeOptimization && !upperDetached ? Visibility.Visible : Visibility.Collapsed;
        GradientPanelSlot.Visibility = isGradient ? Visibility.Visible : Visibility.Collapsed;
        UpperDetachedNotice.Visibility = upperDetached ? Visibility.Visible : Visibility.Collapsed;
        DetachUpperButton.IsEnabled = !isGradient && !upperDetached;

        bool isLibraryTab = LowerSelectorBar.SelectedItem == TabLibraryItem;
        bool lowerDetached = isLibraryTab
            ? _floatingWindows.ContainsKey(StudioPanelKind.Library)
            : _floatingWindows.ContainsKey(StudioPanelKind.Layers);

        LayersPanelSlot.Visibility = (!isLibraryTab && !lowerDetached) ? Visibility.Visible : Visibility.Collapsed;
        BrushLibraryPanelSlot.Visibility = (isLibraryTab && !lowerDetached) ? Visibility.Visible : Visibility.Collapsed;
        LowerDetachedNotice.Visibility = lowerDetached ? Visibility.Visible : Visibility.Collapsed;
        DetachLowerButton.IsEnabled = !lowerDetached;
    }

    // ── Detach & Dock Floating Tool Windows ──────────────────────────────────
    public void DetachPanel(StudioPanelKind kind)
    {
        if (_ownerWindow == null || _viewModel == null) return;
        if (_floatingWindows.TryGetValue(kind, out var existing))
        {
            existing.Activate();
            return;
        }

        UIElement? element = kind switch
        {
            StudioPanelKind.Color => DetachFromSlot(ColorPanelSlot, _colorPanel),
            StudioPanelKind.Parameters => DetachFromSlot(BrushStudioPanelSlot, _brushStudioPanel),
            StudioPanelKind.StrokeOptimization => DetachFromSlot(StrokeOptimizationSlot, _strokeOptimizationPanel),
            StudioPanelKind.Layers => DetachFromSlot(LayersPanelSlot, _layersPanel),
            StudioPanelKind.Library => DetachFromSlot(BrushLibraryPanelSlot, _brushLibraryPanel),
            _ => null,
        };
        if (element == null) return;

        var floating = new FloatingPanelWindow(kind, element, _ownerWindow, ActualTheme);
        floating.Closed += OnFloatingPanelClosed;
        _floatingWindows[kind] = floating;
        _viewModel.SetPanelDetached(kind, true);
        UpdatePanelSlotVisibility();
        AttachNativePenToFloatingPanel(floating);
        floating.Activate();
    }

    private static UIElement? DetachFromSlot(ContentPresenter slot, UIElement? panel)
    {
        if (panel == null) return null;
        slot.Content = null;
        return panel;
    }

    public void DockPanel(StudioPanelKind kind)
    {
        if (_floatingWindows.TryGetValue(kind, out var floating))
        {
            floating.Close();
        }
    }

    private void OnFloatingPanelClosed(object sender, WindowEventArgs args)
    {
        var floating = (FloatingPanelWindow)sender;
        var kind = floating.PanelKind;
        if (!_floatingWindows.Remove(kind)) return;
        UIElement? content = floating.ReleaseContent();

        switch (kind)
        {
            case StudioPanelKind.Color:
                ColorPanelSlot.Content = content ?? _colorPanel;
                UpperSelectorBar.SelectedItem = TabColorItem;
                break;
            case StudioPanelKind.Parameters:
                BrushStudioPanelSlot.Content = content ?? _brushStudioPanel;
                UpperSelectorBar.SelectedItem = TabToolItem;
                break;
            case StudioPanelKind.StrokeOptimization:
                StrokeOptimizationSlot.Content = content ?? _strokeOptimizationPanel;
                UpperSelectorBar.SelectedItem = TabStrokeItem;
                break;
            case StudioPanelKind.Layers:
                LayersPanelSlot.Content = content ?? _layersPanel;
                LowerSelectorBar.SelectedItem = TabLayersItem;
                break;
            case StudioPanelKind.Library:
                BrushLibraryPanelSlot.Content = content ?? _brushLibraryPanel;
                LowerSelectorBar.SelectedItem = TabLibraryItem;
                break;
        }

        if (_viewModel != null)
        {
            _viewModel.SetPanelDetached(kind, false);
            _viewModel.IsInspectorVisible = true;
        }
        SyncUI();
    }

    private void ShowBrushLibrary()
    {
        if (_viewModel == null) return;
        if (_floatingWindows.TryGetValue(StudioPanelKind.Library, out var win))
        {
            win.Activate();
            return;
        }
        _viewModel.IsInspectorVisible = true;
        _viewModel.LowerInspectorTabIndex = 1;
        LowerSelectorBar.SelectedItem = TabLibraryItem;
        SyncUI();
    }

    private void ShowBrushParameters()
    {
        if (_viewModel == null) return;
        if (!_viewModel.ActiveTool.IsBrushStroke()) _viewModel.SelectTool(InkTool.Brush);
        if (_floatingWindows.TryGetValue(StudioPanelKind.Parameters, out var win))
        {
            win.Activate();
            _brushStudioPanel?.FocusTipControl();
            return;
        }
        _viewModel.IsInspectorVisible = true;
        _viewModel.UpperInspectorTabIndex = 1;
        UpperSelectorBar.SelectedItem = TabToolItem;
        SyncUI();
        _brushStudioPanel?.FocusTipControl();
    }

    private void ShowGradientPanel()
    {
        if (_viewModel == null) return;
        if (_viewModel.ActiveTool != InkTool.Gradient) _viewModel.SelectTool(InkTool.Gradient);
        _viewModel.IsInspectorVisible = true;
        _viewModel.UpperInspectorTabIndex = 1;
        UpperSelectorBar.SelectedItem = TabToolItem;
        SyncUI();
    }

    // ── Event Handlers ───────────────────────────────────────────────────────
    private void FgSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null) return;
        if (_floatingWindows.TryGetValue(StudioPanelKind.Color, out var win))
        {
            win.Activate();
            return;
        }
        _viewModel.IsInspectorVisible = true;
        _viewModel.UpperInspectorTabIndex = 0;
        UpperSelectorBar.SelectedItem = TabColorItem;
        SyncUI();
    }

    private void BgSwatch_Click(object sender, RoutedEventArgs e)
    {
        _viewModel?.SwapColors();
        _viewModel?.RequestFocusCanvas();
    }

    private void UpperSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_viewModel != null && sender.SelectedItem is { } selected)
        {
            _viewModel.UpperInspectorTabIndex = sender.Items.IndexOf(selected);
        }
        UpdatePanelSlotVisibility();
    }

    private void LowerSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_viewModel != null)
        {
            _viewModel.LowerInspectorTabIndex = sender.SelectedItem == TabLibraryItem ? 1 : 0;
        }
        UpdatePanelSlotVisibility();
    }

    private void DetachUpper_Click(object sender, RoutedEventArgs e) => DetachPanel(CurrentUpperKind());
    private void DetachLower_Click(object sender, RoutedEventArgs e) => DetachPanel(CurrentLowerKind());
    private void DockUpper_Click(object sender, RoutedEventArgs e) => DockPanel(CurrentUpperKind());
    private void DockLower_Click(object sender, RoutedEventArgs e) => DockPanel(CurrentLowerKind());

    // Status bar handlers
    private void FlipH_Click(object sender, RoutedEventArgs e)
    {
        _viewModel?.FlipViewHorizontal();
        _viewModel?.RequestFocusCanvas();
    }

    private void OrientationReset_Click(object sender, RoutedEventArgs e)
    {
        _viewModel?.ResetViewOrientation();
        _viewModel?.RequestFocusCanvas();
    }

    private void ZoomFit_Click(object sender, RoutedEventArgs e)
    {
        _viewModel?.FitToWindow();
        _viewModel?.RequestFocusCanvas();
    }

    private void ZoomPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string s } && double.TryParse(s, out double z))
        {
            _viewModel?.SetPixelZoom(z);
            _viewModel?.RequestFocusCanvas();
        }
    }

    private void ZoomMenuFlyout_Opening(object sender, object e)
    {
        var sp = _viewModel?.ShortcutDisplayProvider;
        ZoomFitMenuItem.KeyboardAcceleratorTextOverride = sp?.FormatShortcut(ShortcutAction.ViewFit) ?? string.Empty;
        ZoomActualMenuItem.KeyboardAcceleratorTextOverride = sp?.FormatShortcut(ShortcutAction.ViewActualPixels) ?? string.Empty;
        ZoomResetOrientationMenuItem.KeyboardAcceleratorTextOverride = sp?.FormatShortcut(ShortcutAction.ViewResetOrientation) ?? string.Empty;
    }

    private void WorkspaceRowGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0 && e.NewSize.Width != e.PreviousSize.Width)
        {
            UpdateInspectorWidth();
        }
    }

    private double GetAvailableInspectorWidth()
    {
        if (WorkspaceRowGrid.ActualWidth <= 0) return MaximumInspectorWidth;

        double available = WorkspaceRowGrid.ActualWidth - ToolRailColumn.Width.Value - InspectorSplitterWidth - PreferredCanvasWidth;
        return Math.Clamp(available, MinimumInspectorWidth, MaximumInspectorWidth);
    }

    private void UpdateInspectorWidth()
    {
        if (_viewModel == null) return;

        double width = _viewModel.IsInspectorVisible
            ? Math.Clamp(_viewModel.InspectorWidth, MinimumInspectorWidth, GetAvailableInspectorWidth())
            : 0;
        InspectorColumn.Width = new GridLength(width);
    }

    // Vertical Inspector Width Splitter
    private void Splitter_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _draggingWidthSplitter = true;
        _splitterStartX = e.GetCurrentPoint(WorkspaceRowGrid).Position.X;
        _splitterStartWidth = InspectorContainer.ActualWidth;
        InspectorSplitter.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void Splitter_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingWidthSplitter || _viewModel == null) return;
        ResizeInspector(_splitterStartWidth + _splitterStartX - e.GetCurrentPoint(WorkspaceRowGrid).Position.X);
        e.Handled = true;
    }

    private void Splitter_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _draggingWidthSplitter = false;
        InspectorSplitter.ReleasePointerCapture(e.Pointer);
    }

    private void Splitter_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => _draggingWidthSplitter = false;

    private void Splitter_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => ResetInspectorWidth();

    private void ResetInspectorWidth()
    {
        if (_viewModel == null) return;
        _viewModel.InspectorWidth = DefaultInspectorWidth;
        UpdateInspectorWidth();
    }

    private void ResizeInspector(double width)
    {
        if (_viewModel == null) return;
        _viewModel.InspectorWidth = Math.Clamp(width, MinimumInspectorWidth, GetAvailableInspectorWidth());
        UpdateInspectorWidth();
    }

    // Horizontal Inner Inspector Splitter
    private void RowSplitter_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _draggingRowSplitter = true;
        _rowStartY = e.GetCurrentPoint(InspectorContainer).Position.Y;
        _rowStartTopHeight = UpperInspectorRow.ActualHeight;
        InnerRowSplitter.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void RowSplitter_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingRowSplitter) return;
        ResizeInspectorRows(_rowStartTopHeight + e.GetCurrentPoint(InspectorContainer).Position.Y - _rowStartY);
        e.Handled = true;
    }

    private void ApplyInspectorSplitRatio()
    {
        if (_viewModel == null) return;
        double ratio = WorkspaceMigration.NormalizeInspectorSplitRatio(_viewModel.InspectorSplitRatio);
        UpperInspectorRow.Height = new GridLength(ratio, GridUnitType.Star);
        LowerInspectorRow.Height = new GridLength(1.0 - ratio, GridUnitType.Star);
    }

    private void ResizeInspectorRows(double height)
    {
        double total = Math.Max(360.0, InspectorContainer.ActualHeight - 6.0);
        double topH = Math.Clamp(height, 180.0, total - 180.0);
        double ratio = WorkspaceMigration.NormalizeInspectorSplitRatio(topH / total);
        if (_viewModel != null)
        {
            _viewModel.InspectorSplitRatio = ratio;
        }
        UpperInspectorRow.Height = new GridLength(ratio, GridUnitType.Star);
        LowerInspectorRow.Height = new GridLength(1.0 - ratio, GridUnitType.Star);
    }

    private void RowSplitter_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _draggingRowSplitter = false;
        InnerRowSplitter.ReleasePointerCapture(e.Pointer);
    }

    private void RowSplitter_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => _draggingRowSplitter = false;
}
