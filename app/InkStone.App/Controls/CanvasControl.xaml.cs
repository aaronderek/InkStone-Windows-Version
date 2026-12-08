using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;
using InkStone.App.Models;
using InkStone.App.Models.Core;
using InkStone.App.Controls.Input;
using InkStone.App.Native;

namespace InkStone.App.Controls;

/// <summary>
/// Hosts WinUI 3 SwapChainPanel bound to inkstone_core.dll's G-Sync/VRR-safe D3D12 presenter,
/// synced to CompositionTarget.Rendering (dirty-only present — NEVER spin-renders).
/// Handles Windows Pen/Ink/Mouse/Touch, smooth pan/zoom/rotate, and vector overlays.
/// </summary>
public sealed partial class CanvasControl : UserControl
{
    private enum GestureState
    {
        Idle,
        Paint,
        Liquify,
        Willow,
        Gradient,
        Pan,
        Zoom,
        Rotate,
        Pick,
        Lasso,
        Transform,
        Wand,
        ResizeBrush,
        ResizeReleased,
    }

    private static readonly Lazy<InputCursor?> TransparentPenCursor = new(TransparentCursor.TryCreate);
    private readonly OverlayRenderer _overlay;
    private TouchpadGesture? _touchpadGesture;
    private CompositionTouchpad? _compositionTouchpad;
    private StudioViewModel? _viewModel;
    private bool _isPanelAttached;
    private bool _isRenderingHooked;
    private bool _viewportUpdatePending;
    private bool _isWindowActive = true;
    private bool _isFitted = true;
    private Size _lastViewportSize;

    // Camera state (matching macOS CanvasStage)
    private double _zoom = 1.0;
    private Point _offset = new(0, 0);
    private double _rotation;
    private bool _flippedH;
    private bool _flippedV;
    private float _antsPhase;

    // Input & Gesture state
    private GestureState _gesture = GestureState.Idle;
    private uint? _activePointerId;
    private Point _pressView;
    private Point _panStartOffset;
    private double _zoomDragLastY;
    private bool _zoomDragged;
    private bool _zoomClickOut;
    private CanvasPoint? _hoverPoint;
    private bool _isPenCursorSuppressed;
    private InkTool _strokeTool;
    private float _lastStrokeAngle;
    private InkPenSample _lastPenSample;
    private bool _hasLastPenSample;
    private const int AirbrushIdleDelayMs = 75;
    private Point _airbrushMotionAnchor;
    private long _airbrushHoldFromMs;

    private bool _spaceHeld;
    private bool _rotateKeyHeld;
    private bool _altHeld;

    private double _rotateStartScreen;
    private double? _rotateStartPointerAngle;
    private RgbColor? _pickPreviousColor;

    private readonly record struct WillowCameraSnapshot(
        double Zoom, Point Offset, double Rotation, bool FlippedH, bool FlippedV, double Width, double Height);

    private readonly List<Point> _willowDocPoints = [];
    private Point _lastWillowOverlayView;
    private Point? _willowLiveTipDoc;
    private int _willowOverlaySyncedCount;
    private bool _willowOverlayDirty;
    private WillowCameraSnapshot _willowOverlayCamera;
    private readonly List<Point> _lassoDocPoints = [];
    private Point _gradientStartDoc;
    private Point _gradientEndDoc;

    private InkAffineTransform _transformStartMatrix = InkAffineTransform.Identity;
    private InkRect _transformSourceBounds;
    private int _transformHandleIndex = -1;

    private sealed class WandGesture(WandDragHandle handle, int tolerance)
    {
        public readonly WandDragHandle Handle = handle;
        public readonly int InitialTolerance = tolerance;
        public int Tolerance = tolerance;
        public int? ComputedTolerance;
        public bool Dragged, Finished, Computing;
    }

    private WandGesture? _wand;
    private readonly SemaphoreSlim _wandWorker = new(1);
    private InkMaskOp _lassoMaskOp;

    // Timers (never run when idle!)
    private readonly DispatcherTimer _antsTimer;
    private readonly DispatcherTimer _airbrushTimer;
    private readonly DispatcherTimer _toastTimer;

    public CanvasControl()
    {
        InitializeComponent();
        _overlay = new OverlayRenderer(OverlayCanvas);

        _antsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(66) }; // 15 Hz marching ants only when selection active
        _antsTimer.Tick += OnAntsTick;

        _airbrushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(18) }; // 55 Hz only while holding airbrush
        _airbrushTimer.Tick += OnAirbrushTick;
        _liquifyTimer.Tick += OnLiquifyHold;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.8) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            MessageBanner.Visibility = Visibility.Collapsed;
        };

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        LostFocus += OnCanvasLostFocus;
        ActualThemeChanged += OnActualThemeChanged;

        SurfacePanel.SizeChanged += OnSurfaceSizeChanged;
        SurfacePanel.CompositionScaleChanged += OnCompositionScaleChanged;
        SurfacePanel.PointerEntered += OnSurfacePointerEntered;
        SurfacePanel.PointerPressed += OnSurfacePointerPressed;
        SurfacePanel.PointerMoved += OnSurfacePointerMoved;
        SurfacePanel.PointerReleased += OnSurfacePointerReleased;
        SurfacePanel.PointerCanceled += OnSurfacePointerCanceled;
        SurfacePanel.PointerCaptureLost += OnSurfacePointerCaptureLost;
        SurfacePanel.PointerExited += OnSurfacePointerExited;
        SurfacePanel.PointerWheelChanged += OnSurfacePointerWheelChanged;

        RootGrid.ManipulationDelta += OnManipulationDelta;
    }

    public StudioViewModel? ViewModel
    {
        get => _viewModel;
        set
        {
            if (ReferenceEquals(_viewModel, value)) return;
            InvalidatePenEvents();
            if (_viewModel != null)
            {
                _viewModel.PropertyChanged -= OnPenContextChanged;
                ClearPointerHover();
                CancelActiveGesture();
            }
            UnhookViewModel();
            _viewModel = value;
            if (value != null) value.PropertyChanged += OnPenContextChanged;
            HookViewModel();
        }
    }

    public double ScreenRotation => (_flippedH != _flippedV) ? -_rotation : _rotation;
    public double PixelZoom => _zoom * Math.Max(1.0, SurfacePanel.CompositionScaleX);

    public void SetWindowActive(bool active)
    {
        if (_isWindowActive && !active)
        {
            InvalidatePenEvents();
            FinishLiquify(commit: true);
        }
        _isWindowActive = active;
        UpdatePenBounds();
        if (!active)
        {
            _touchpadGesture?.Reset();
            _compositionTouchpad?.StopInertia();
            ClearPointerHover();
            CancelActiveGesture();
        }
        UpdateAntsTimer();
    }

    public void ShowToast(string message)
    {
        MessageBannerText.Text = message;
        MessageBanner.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ── ViewModel Wiring ─────────────────────────────────────────────────────
    private void OnZoomFactorRequested(double factor) => SetZoom(_zoom * factor);
    private void OnFlipHorizontalRequested() => FlipHorizontal();
    private void OnFlipVerticalRequested() => FlipVertical();
    private void OnRotateStepRequested(double rad) => RotateBy(rad);
    private void OnResetOrientationRequested() => ResetOrientation();

    private void HookViewModel()
    {
        if (_viewModel == null) return;
        _viewModel.Session.DeviceLost += OnDeviceLost;
        _viewModel.DeviceRestored += OnDeviceRestored;
        _viewModel.CanvasRedrawRequested += OnCanvasRedrawRequested;
        _viewModel.FitToWindowRequested += FitToWindow;
        _viewModel.PixelZoomRequested += SetPixelZoom;
        _viewModel.ZoomFactorRequested += OnZoomFactorRequested;
        _viewModel.FlipHorizontalRequested += OnFlipHorizontalRequested;
        _viewModel.FlipVerticalRequested += OnFlipVerticalRequested;
        _viewModel.RotateStepRequested += OnRotateStepRequested;
        _viewModel.ResetOrientationRequested += OnResetOrientationRequested;
        _viewModel.NotificationRaised += ShowToast;
        _viewModel.StateSynced += OnViewModelStateSynced;
        _viewModel.CursorOverlayInvalidated += OnCursorOverlayInvalidated;
        _viewModel.InteractiveTipResized += OnCursorOverlayInvalidated;
    }

    private void UnhookViewModel()
    {
        if (_viewModel == null) return;
        _viewModel.Session.DeviceLost -= OnDeviceLost;
        _viewModel.DeviceRestored -= OnDeviceRestored;
        _viewModel.CanvasRedrawRequested -= OnCanvasRedrawRequested;
        _viewModel.FitToWindowRequested -= FitToWindow;
        _viewModel.PixelZoomRequested -= SetPixelZoom;
        _viewModel.ZoomFactorRequested -= OnZoomFactorRequested;
        _viewModel.FlipHorizontalRequested -= OnFlipHorizontalRequested;
        _viewModel.FlipVerticalRequested -= OnFlipVerticalRequested;
        _viewModel.RotateStepRequested -= OnRotateStepRequested;
        _viewModel.ResetOrientationRequested -= OnResetOrientationRequested;
        _viewModel.NotificationRaised -= ShowToast;
        _viewModel.StateSynced -= OnViewModelStateSynced;
        _viewModel.CursorOverlayInvalidated -= OnCursorOverlayInvalidated;
        _viewModel.InteractiveTipResized -= OnCursorOverlayInvalidated;
    }

    private void OnDeviceLost()
    {
        SuspendPenInput();
        _isPanelAttached = false;
        CancelRenderRetry(resetBackoff: true);
        StopFrameCallbacks();
        CancelActiveGesture();
        ClearPointerHover();
    }

    private bool OnDeviceRestored()
    {
        if (!IsLoaded) return true;
        EnsurePanelAttached();
        return _isPanelAttached;
    }

    private void OnViewModelStateSynced()
    {
        if (_gesture == GestureState.Liquify && !_viewModel!.Session.IsLiquifying())
            FinishLiquify(commit: false);
        if (_viewModel?.IsGalleryVisible != false)
        {
            CancelRenderRetry(resetBackoff: true);
            ClearPointerHover();
        }
        if (_wand != null && _viewModel is not { ActiveTool: InkTool.Wand, IsGalleryVisible: false })
            CancelActiveGesture();
        UpdateAntsTimer();
        RefreshTransformOverlay();
        RefreshCursorOverlay();
        if (_gesture == GestureState.Pick && _hoverPoint is { } pickHover)
        {
            SampleColorAt(ViewToDoc(pickHover.Position), pickHover.Position, forceSample: true);
        }
        RequestFrame();
    }

    private void OnCanvasRedrawRequested()
    {
        UpdateAntsTimer();
        RequestFrame();
        RefreshTransformOverlay();
    }

    // ── Lifecycle & G-Sync-Safe D3D12 Presentation ───────────────────────────
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _overlay.Attach();
        EnsurePanelAttached();
        FitToWindow();
        UpdateAntsTimer();
        var root = XamlRoot;
        nint window = Microsoft.UI.Win32Interop.GetWindowFromWindowId(root.ContentIslandEnvironment.AppWindowId);
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(SurfacePanel);
        _compositionTouchpad ??= new CompositionTouchpad(visual, ApplyTouchpadNavigation);
        _touchpadGesture ??= new TouchpadGesture(
            window,
            TouchpadAnchor,
            ApplyTouchpadNavigation,
            IsPenInputWindow,
            OnRawTouchpadTrackingChanged);
    }

    private void OnRawTouchpadTrackingChanged(bool active)
    {
        if (active) _compositionTouchpad?.BeginRawOverride();
        else _compositionTouchpad?.EndRawOverride();
    }

    private void ApplyTouchpadNavigation(Point before, Point after, double scale, double rotation)
    {
        if (!_isWindowActive || _viewModel?.IsGalleryVisible != false || _gesture != GestureState.Idle) return;
        ApplyCameraGesture(before, after, scale, rotation);
    }

    private Point? TouchpadAnchor(Point clientPixels)
    {
        if (!_isWindowActive || _viewModel?.IsGalleryVisible != false || _gesture != GestureState.Idle || XamlRoot is not { } root)
            return null;
        Point at = new(clientPixels.X / root.RasterizationScale, clientPixels.Y / root.RasterizationScale);
        if (!IsSurfaceAtPoint(at)) return null;
        Point local = root.Content.TransformToVisual(SurfacePanel).TransformPoint(at);
        if (local.X < 0 || local.Y < 0 || local.X >= SurfacePanel.ActualWidth || local.Y >= SurfacePanel.ActualHeight)
            return null;
        return local;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _overlay.Detach();
        SuspendPenInput();
        ClearPointerHover();
        CancelActiveGesture();
        _touchpadGesture?.Dispose();
        _touchpadGesture = null;
        _compositionTouchpad?.Dispose();
        _compositionTouchpad = null;
        _antsTimer.Stop();
        _airbrushTimer.Stop();
        _toastTimer.Stop();
        CancelRenderRetry(resetBackoff: true);
        StopFrameCallbacks();
        if (_isPanelAttached && _viewModel != null)
        {
            _viewModel.Session.DetachPanel();
            _isPanelAttached = false;
        }
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        _overlay.RefreshSystemBrushes();
        QueueViewportUpdate();
    }

    private void EnsurePanelAttached()
    {
        if (_isPanelAttached || _viewModel == null || !_viewModel.Session.IsNativeLoaded) return;
        if (SurfacePanel.ActualWidth < 1 || SurfacePanel.ActualHeight < 1) return;

        float scaleX = MathF.Max(1f, SurfacePanel.CompositionScaleX);
        float scaleY = MathF.Max(1f, SurfacePanel.CompositionScaleY);
        uint wPx = (uint)Math.Max(1, Math.Round(SurfacePanel.ActualWidth * scaleX));
        uint hPx = (uint)Math.Max(1, Math.Round(SurfacePanel.ActualHeight * scaleY));

        nint unk = SwapChainPanelInterop.GetSwapChainPanelUnknown(SurfacePanel);
        try
        {
            InkStatus st = _viewModel.Session.AttachPanel(unk, wPx, hPx, scaleX, scaleY);
            if (st == InkStatus.Ok)
            {
                _isPanelAttached = true;
                UpdatePenBounds();
                QueueViewportUpdate();
            }
        }
        finally
        {
            if (unk != 0) Marshal.Release(unk);
        }
    }

    private void RequestFrame()
    {
        if (_isRenderingHooked || !IsLoaded || !_isPanelAttached ||
            _viewModel is not { IsGalleryVisible: false } viewModel ||
            (!_viewportUpdatePending && !_willowOverlayDirty && !viewModel.Session.IsPresentDirty())) return;
        CancelRenderRetry(resetBackoff: false);
        CompositionTarget.Rendering += OnCompositionTargetRendering;
        _isRenderingHooked = true;
    }

    private void StopFrameCallbacks()
    {
        if (!_isRenderingHooked) return;
        CompositionTarget.Rendering -= OnCompositionTargetRendering;
        _isRenderingHooked = false;
    }

    private void OnCompositionTargetRendering(object? sender, object e)
    {
        if (_isPanelAttached && _viewModel is { IsGalleryVisible: false } viewModel)
        {
            if (_viewportUpdatePending)
            {
                _viewportUpdatePending = false;
                SubmitViewport(viewModel);
            }

            if (_willowOverlayDirty)
            {
                _willowOverlayDirty = false;
                UpdateWillowOverlay();
            }

            var session = viewModel.Session;
            if (session.IsPresentDirty())
            {
                InkStatus status = session.RenderIfDirty(out bool presented);
                if (status == InkStatus.Ok)
                {
                    CancelRenderRetry(resetBackoff: true);
                    if (presented) OnPenFramePresented();
                    if (session.IsPresentDirty()) return; // DXGI is busy; retry on the next composition tick.
                }
                else
                {
                    StopFrameCallbacks();
                    ScheduleRenderRetry(status);
                    return;
                }
            }
            if (_viewportUpdatePending || _willowOverlayDirty) return;
        }
        StopFrameCallbacks();
    }

    private void OnSurfaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isPanelAttached)
        {
            EnsurePanelAttached();
        }
        else if (_viewModel != null && e.NewSize.Width >= 1 && e.NewSize.Height >= 1)
        {
            float sx = MathF.Max(1f, SurfacePanel.CompositionScaleX);
            float sy = MathF.Max(1f, SurfacePanel.CompositionScaleY);
            uint wPx = (uint)Math.Max(1, Math.Round(e.NewSize.Width * sx));
            uint hPx = (uint)Math.Max(1, Math.Round(e.NewSize.Height * sy));
            _viewModel.Session.ResizePresenter(wPx, hPx, sx, sy);
        }

        if (_lastViewportSize.Width > 0 && _lastViewportSize.Height > 0)
        {
            if (_isFitted)
            {
                FitToWindow();
            }
            else
            {
                _offset = new Point(
                    _offset.X + (e.NewSize.Width - _lastViewportSize.Width) * 0.5,
                    _offset.Y + (e.NewSize.Height - _lastViewportSize.Height) * 0.5);
                QueueViewportUpdate();
            }
        }
        else if (e.NewSize.Width > 1 && e.NewSize.Height > 1)
        {
            FitToWindow();
        }

        _lastViewportSize = e.NewSize;
    }

    private void OnCompositionScaleChanged(SwapChainPanel sender, object args)
    {
        if (!_isPanelAttached || _viewModel == null) return;
        if (SurfacePanel.ActualWidth < 1 || SurfacePanel.ActualHeight < 1) return;
        float sx = MathF.Max(1f, SurfacePanel.CompositionScaleX);
        float sy = MathF.Max(1f, SurfacePanel.CompositionScaleY);
        uint wPx = (uint)Math.Max(1, Math.Round(SurfacePanel.ActualWidth * sx));
        uint hPx = (uint)Math.Max(1, Math.Round(SurfacePanel.ActualHeight * sy));
        _viewModel.Session.ResizePresenter(wPx, hPx, sx, sy);
        QueueViewportUpdate();
    }

    private void OnAntsTick(object? sender, object e)
    {
        if (_viewModel is not { HasSelection: true, IsGalleryVisible: false } || !_isWindowActive)
        {
            _antsTimer.Stop();
            return;
        }
        _antsPhase = (_antsPhase + 0.08f) % 1.0f;
        QueueViewportUpdate();
    }

    private void UpdateAntsTimer()
    {
        bool shouldAnimate = IsLoaded && _viewModel is { HasSelection: true, IsGalleryVisible: false } && _isWindowActive;
        if (shouldAnimate && !_antsTimer.IsEnabled) _antsTimer.Start();
        else if (!shouldAnimate && _antsTimer.IsEnabled) _antsTimer.Stop();
    }

    private void OnAirbrushTick(object? sender, object e)
    {
        if (_gesture != GestureState.Paint || _viewModel == null || !_hasLastPenSample ||
            !_strokeTool.IsBrushStroke() || _viewModel.GetEffectiveBrushFamily(_strokeTool) != InkBrushFamily.Air)
        {
            _airbrushTimer.Stop();
            return;
        }
        long now = Environment.TickCount64;
        if (now <= _airbrushHoldFromMs) return;
        double elapsed = (now - _airbrushHoldFromMs) / 1000.0;
        _airbrushHoldFromMs = now;
        _viewModel.Session.AirbrushHold(in _lastPenSample, elapsed);
        RequestFrame();
    }

    // ── Camera & Coordinate Transforms (1:1 parity with macOS CanvasStage) ──
    private Point ViewCenter => new(SurfacePanel.ActualWidth * 0.5, SurfacePanel.ActualHeight * 0.5);
    private CanvasCameraState CameraState => new(_offset.X, _offset.Y, _zoom, _rotation, _flippedH, _flippedV);

    private Point DocToView(Point doc)
    {
        double sx = _flippedH ? -1.0 : 1.0;
        double sy = _flippedV ? -1.0 : 1.0;
        double c = Math.Cos(_rotation) * _zoom;
        double s = Math.Sin(_rotation) * _zoom;
        double a = sx * c, b = sy * s, cc = -sx * s, d = sy * c;
        return new Point(a * doc.X + cc * doc.Y + _offset.X, b * doc.X + d * doc.Y + _offset.Y);
    }

    private Point ViewToDoc(Point view)
    {
        double sx = _flippedH ? -1.0 : 1.0;
        double sy = _flippedV ? -1.0 : 1.0;
        double c = Math.Cos(_rotation) * _zoom;
        double s = Math.Sin(_rotation) * _zoom;
        double a = sx * c, b = sy * s, cc = -sx * s, d = sy * c;
        double det = a * d - b * cc;
        if (Math.Abs(det) < 1e-10) return new Point(0, 0);
        double dx = view.X - _offset.X;
        double dy = view.Y - _offset.Y;
        return new Point((d * dx - cc * dy) / det, (-b * dx + a * dy) / det);
    }

    private void Reanchor(Point docPt, Point viewAnchor)
    {
        double sx = _flippedH ? -1.0 : 1.0;
        double sy = _flippedV ? -1.0 : 1.0;
        double c = Math.Cos(_rotation) * _zoom;
        double s = Math.Sin(_rotation) * _zoom;
        double mx = sx * c * docPt.X - sx * s * docPt.Y;
        double my = sy * s * docPt.X + sy * c * docPt.Y;
        _offset = new Point(viewAnchor.X - mx, viewAnchor.Y - my);
    }

    private static double NormalizeAngle(double a)
    {
        double r = a % (2.0 * Math.PI);
        if (r <= -Math.PI) r += 2.0 * Math.PI;
        if (r > Math.PI) r -= 2.0 * Math.PI;
        return Math.Abs(r) < 1e-6 ? 0.0 : r;
    }

    public void FitToWindow()
    {
        if (_viewModel == null || SurfacePanel.ActualWidth < 10 || SurfacePanel.ActualHeight < 10) return;
        const double pad = 24.0;
        double usableW = Math.Max(1.0, SurfacePanel.ActualWidth - pad * 2.0);
        double usableH = Math.Max(1.0, SurfacePanel.ActualHeight - pad * 2.0);
        double docW = Math.Max(1.0, _viewModel.DocumentWidth);
        double docH = Math.Max(1.0, _viewModel.DocumentHeight);
        double absCos = Math.Abs(Math.Cos(_rotation));
        double absSin = Math.Abs(Math.Sin(_rotation));
        double rotW = docW * absCos + docH * absSin;
        double rotH = docW * absSin + docH * absCos;
        _zoom = Math.Max(0.01, Math.Min(usableW / Math.Max(1.0, rotW), usableH / Math.Max(1.0, rotH)));
        Point center = new(pad + usableW * 0.5, pad + usableH * 0.5);
        Reanchor(new Point(docW * 0.5, docH * 0.5), center);
        _isFitted = true;
        QueueViewportUpdate();
    }

    public void SetPixelZoom(double pixelZoom)
    {
        double scale = Math.Max(1.0, SurfacePanel.CompositionScaleX);
        SetZoom(pixelZoom / scale);
    }

    public void SetZoom(double value, Point? anchor = null)
    {
        double zoom = Math.Clamp(value, 0.0125, 32.0);
        _isFitted = false;
        if (zoom == _zoom) return;

        Point a = anchor ?? ViewCenter;
        Point docA = ViewToDoc(a);
        _zoom = zoom;
        Reanchor(docA, a);
        QueueViewportUpdate();
    }

    public void FlipHorizontal(Point? anchor = null)
    {
        Point a = anchor ?? ViewCenter;
        Point docA = ViewToDoc(a);
        _flippedH = !_flippedH;
        Reanchor(docA, a);
        _isFitted = false;
        QueueViewportUpdate();
    }

    public void FlipVertical(Point? anchor = null)
    {
        Point a = anchor ?? ViewCenter;
        Point docA = ViewToDoc(a);
        _flippedV = !_flippedV;
        Reanchor(docA, a);
        _isFitted = false;
        QueueViewportUpdate();
    }

    public void RotateBy(double deltaScreenRadians, Point? anchor = null) =>
        SetScreenRotation(ScreenRotation + deltaScreenRadians, anchor);

    public void SetScreenRotation(double screenRadians, Point? anchor = null)
    {
        Point a = anchor ?? ViewCenter;
        var next = CanvasCameraTransform.SetScreenRotation(CameraState, screenRadians, a.X, a.Y);
        _offset = new Point(next.OffsetX, next.OffsetY);
        _rotation = next.Rotation;
        _isFitted = false;
        QueueViewportUpdate();
    }

    public void ResetOrientation(Point? anchor = null)
    {
        Point a = anchor ?? ViewCenter;
        Point docA = ViewToDoc(a);
        _rotation = 0.0;
        _flippedH = false;
        _flippedV = false;
        Reanchor(docA, a);
        _isFitted = false;
        QueueViewportUpdate();
    }

    private void QueueViewportUpdate()
    {
        if (_gesture == GestureState.Liquify && _liquifyCamera != LiquifyCamera)
            FinishLiquify(commit: true);
        // Hit testing uses the camera fields immediately. Only presentation and its readouts wait for a frame.
        _viewportUpdatePending = true;
        RequestFrame();
    }

    private void SubmitViewport(StudioViewModel viewModel)
    {
        bool isDark = ActualTheme == ElementTheme.Dark;
        var matte = isDark ? InkColor.FromHex(0x1F2022) : InkColor.FromHex(0xE5E6E8);
        var vp = new InkViewport
        {
            OffsetX = (float)_offset.X,
            OffsetY = (float)_offset.Y,
            Zoom = (float)_zoom,
            Rotation = (float)_rotation,
            DpiScaleX = MathF.Max(1f, SurfacePanel.CompositionScaleX),
            DpiScaleY = MathF.Max(1f, SurfacePanel.CompositionScaleY),
            MatteColor = matte,
            AntsPhase = _antsPhase,
            FlippedH = _flippedH ? (byte)1 : (byte)0,
            FlippedV = _flippedV ? (byte)1 : (byte)0,
            DarkMode = isDark ? (byte)1 : (byte)0,
        };
        viewModel.Session.SetViewport(in vp);
        viewModel.UpdateViewportMetrics(PixelZoom, ScreenRotation, _flippedH, _flippedV);
        RefreshTransformOverlay();
        RefreshCursorOverlay();
    }

    // ── Pointer, High-Frequency Windows Pen & Touch Input ───────────────────
    private (float TiltX, float TiltY) DocumentTilt(CanvasPoint props)
    {
        float rawX = MathF.Sin(props.XTilt * MathF.PI / 180f);
        float rawY = MathF.Sin(props.YTilt * MathF.PI / 180f);
        float sx = _flippedH ? -1f : 1f;
        float sy = _flippedV ? -1f : 1f;
        float c = (float)Math.Cos(_rotation);
        float s = (float)Math.Sin(_rotation);
        float a = sx * c, b = sy * s, cc = -sx * s, d = sy * c;
        return (a * rawX + b * rawY, cc * rawX + d * rawY);
    }

    private InkPenSample ToPenSample(CanvasPoint pt)
    {
        Point doc = ViewToDoc(pt.Position);
        bool isPen = pt.PointerDeviceType == PointerDeviceType.Pen;
        float pressure = isPen ? Math.Clamp(pt.Pressure, 0.001f, 1f) : 1f;
        var (tx, ty) = isPen ? DocumentTilt(pt) : (0f, 0f);
        float roll = isPen ? pt.Twist * MathF.PI / 180f : 0f;
        return new InkPenSample
        {
            X = (float)doc.X,
            Y = (float)doc.Y,
            Pressure = pressure,
            TiltX = tx,
            TiltY = ty,
            Roll = roll,
            Timestamp = pt.Timestamp / 1_000_000.0,
            IsEraser = (isPen && pt.IsEraser) ? (byte)1 : (byte)0,
        };
    }

    private bool IsDocPointInBounds(Point doc) =>
        _viewModel != null && doc.X >= 0 && doc.Y >= 0 && doc.X <= _viewModel.DocumentWidth && doc.Y <= _viewModel.DocumentHeight;

    private static bool IsKeyDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private static InkMaskOp CurrentMaskOp(VirtualKeyModifiers modifiers)
    {
        bool shift = modifiers.HasFlag(VirtualKeyModifiers.Shift);
        bool alt = modifiers.HasFlag(VirtualKeyModifiers.Menu);
        if (shift && alt) return InkMaskOp.Intersect;
        if (shift) return InkMaskOp.Add;
        if (alt) return InkMaskOp.Subtract;
        return InkMaskOp.Replace;
    }

    private void OnSurfacePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (UseRoutedPointer(e)) HandlePointerEntered(new CanvasPointerEvent(SurfacePanel, e));
    }

    private void HandlePointerEntered(CanvasPointerEvent e)
    {
        var point = e.Current;
        UpdatePointerHover(point, hoverOnly: true);
        if (_gesture == GestureState.Idle) UpdateHoverTipDirection();
        RefreshCursorOverlay();
    }

    private void OnSurfacePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (UseRoutedPointer(e)) HandlePointerPressed(new CanvasPointerEvent(SurfacePanel, e));
    }

    private void HandlePointerPressed(CanvasPointerEvent e)
    {
        _compositionTouchpad?.StopInertia();
        _touchpadGesture?.Reset();
        if (_viewModel == null || _gesture != GestureState.Idle) return;
        _viewModel.MarkUserActivity();
        Focus(FocusState.Programmatic);

        var pt = e.Current;
        Point view = pt.Position;
        Point doc = ViewToDoc(view);
        UpdatePointerHover(pt);
        RefreshCursorOverlay();
        _pressView = view;
        _panStartOffset = _offset;

        // Specificity-driven canvas gestures (ResizeBrush, Rotate, Pan, Spring Zoom, Temp Eyedropper)
        if (TryBeginShortcutGesture(e, pt, doc, view, out var effectiveMods))
        {
            return;
        }

        // Prevent unmatched mouse non-left clicks or pen barrel/right presses from painting stray strokes.
        if ((!pt.IsLeftButtonPressed && pt.PointerDeviceType == PointerDeviceType.Mouse) ||
            (pt.PointerDeviceType == PointerDeviceType.Pen && (pt.IsRightButtonPressed || pt.IsBarrelButtonPressed)))
        {
            return;
        }

        InkTool tool = _viewModel.ActiveTool;
        if (tool == InkTool.Hand)
        {
            StartPan(e, pt.PointerId);
            return;
        }

        if (tool == InkTool.Zoom)
        {
            StartZoomGesture(e, pt, view, effectiveMods.HasFlag(InkStone.App.Shortcuts.WinModifiers.Alt));
            return;
        }

        if (tool == InkTool.Liquify)
        {
            StartLiquify(e);
            return;
        }

        if (tool is InkTool.Transform or InkTool.Move)
        {
            if (!_viewModel.HasFloatingTransform)
            {
                if (!_viewModel.Session.BeginTransform(out _transformSourceBounds)) return;
                _viewModel.SyncFromEngine();
            }
            if (!_viewModel.Session.TryGetTransformState(out var corners, out _transformSourceBounds, out _transformStartMatrix))
            {
                return;
            }
            _transformHandleIndex = -1;
            if (tool == InkTool.Transform)
            {
                Point[] handles = ComputeTransformHandles(corners);
                double bestDist = 14.0;
                for (int i = 0; i < handles.Length; i++)
                {
                    double d = double.Hypot(handles[i].X - view.X, handles[i].Y - view.Y);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        _transformHandleIndex = i;
                    }
                }
            }
            _gesture = GestureState.Transform;
            _activePointerId = pt.PointerId;
            e.Capture();
            e.MarkHandled();
            return;
        }

        if (!IsDocPointInBounds(doc)) return;

        // Eyedropper tool (temporary eyedropper gesture is resolved above via ShortcutStore)
        if (tool == InkTool.Picker)
        {
            StartPickGesture(e, pt.PointerId, doc, view);
            return;
        }

        // Willow
        if (tool == InkTool.Willow)
        {
            BeginWillowGesture(e, pt, doc);
            return;
        }

        // Lasso
        if (tool == InkTool.Lasso)
        {
            _gesture = GestureState.Lasso;
            _activePointerId = pt.PointerId;
            e.Capture();
            _lassoMaskOp = CurrentMaskOp(e.Modifiers);
            _lassoDocPoints.Clear();
            _lassoDocPoints.Add(doc);
            UpdateLassoOverlay();
            e.MarkHandled();
            return;
        }

        // Magic Wand (click + drag horizontally for live tolerance)
        if (tool == InkTool.Wand)
        {
            CancelWand();
            var opts = _viewModel.BuildNativeWandOptions();
            var handle = _viewModel.Session.BeginWandDrag(new InkPoint((float)doc.X, (float)doc.Y), in opts, CurrentMaskOp(e.Modifiers));
            if (handle == null) return;
            _wand = new WandGesture(handle, opts.Tolerance);
            _gesture = GestureState.Wand;
            _activePointerId = pt.PointerId;
            e.Capture();
            UpdateWandPreview(_wand);
            e.MarkHandled();
            return;
        }

        // Bucket Fill / Transparent Clear
        if (tool == InkTool.Bucket)
        {
            PerformBucketAction(doc);
            e.MarkHandled();
            return;
        }

        // Gradient drag
        if (tool == InkTool.Gradient)
        {
            _gesture = GestureState.Gradient;
            _activePointerId = pt.PointerId;
            e.Capture();
            _gradientStartDoc = doc;
            _gradientEndDoc = doc;
            UpdateGradientOverlay();
            e.MarkHandled();
            return;
        }

        // Brush / Eraser / Smudge stroke
        BeginPaintStroke(e, pt, tool);
    }

    private void StartPan(CanvasPointerEvent e, uint pointerId)
    {
        _gesture = GestureState.Pan;
        _activePointerId = pointerId;
        e.Capture();
        RefreshCursorOverlay();
        e.MarkHandled();
    }

    private void UpdateZoomDrag(Point view)
    {
        double deltaY = _zoomDragLastY - view.Y;
        const double clickSlop = 3.0;
        if (!_zoomDragged && Math.Max(Math.Abs(view.X - _pressView.X), Math.Abs(deltaY)) < clickSlop)
            return;

        // Incremental deltas allow immediate reversal at either zoom limit.
        _zoomDragged = true;
        _zoomDragLastY = view.Y;
        if (deltaY != 0)
            SetZoom(_zoom * Math.Pow(2.0, deltaY / 120.0), _pressView);
    }

    private void OnSurfacePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (UseRoutedPointer(e)) HandlePointerMoved(new CanvasPointerEvent(SurfacePanel, e));
    }

    private void HandlePointerMoved(CanvasPointerEvent e)
    {
        if (_viewModel == null) return;
        var pt = e.Current;
        Point view = pt.Position;
        UpdatePointerHover(pt, hoverOnly: true);

        if (_gesture == GestureState.Idle || _activePointerId != pt.PointerId)
        {
            if (_gesture == GestureState.Idle)
            {
                UpdateHoverTipDirection();
            }
            RefreshCursorOverlay();
            return;
        }

        _viewModel.MarkUserActivity();

        switch (_gesture)
        {
            case GestureState.Liquify:
                if (pt.PointerDeviceType == PointerDeviceType.Pen && !pt.IsInRange)
                    FinishLiquify(commit: true);
                else
                    PushLiquifySamples(e, released: false);
                RefreshCursorOverlay();
                break;

            case GestureState.Paint:
                PushIntermediatePenSamples(e);
                RefreshCursorOverlay();
                break;

            case GestureState.Pan:
                _isFitted = false;
                _offset = new Point(_panStartOffset.X + view.X - _pressView.X, _panStartOffset.Y + view.Y - _pressView.Y);
                QueueViewportUpdate();
                break;

            case GestureState.Zoom:
                UpdateZoomDrag(view);
                break;

            case GestureState.Rotate:
                if (RotationAngleAt(view) is { } curAngle)
                {
                    double startA = _rotateStartPointerAngle ?? curAngle;
                    _rotateStartPointerAngle = startA;
                    double nextScreen = _rotateStartScreen + (curAngle - startA);
                    if (e.Modifiers.HasFlag(VirtualKeyModifiers.Shift))
                    {
                        nextScreen = Math.Round(nextScreen / (Math.PI / 12.0)) * (Math.PI / 12.0);
                    }
                    SetScreenRotation(nextScreen);
                    ShowTransientHud($"{(int)Math.Round(ScreenRotation * 180.0 / Math.PI)}°", view);
                }
                break;

            case GestureState.Pick:
                SampleColorAt(ViewToDoc(view), view);
                break;

            case GestureState.Willow:
                PushIntermediateWillowPoints(e);
                break;

            case GestureState.Lasso:
                Point doc = ViewToDoc(view);
                if (_lassoDocPoints.Count == 0 ||
                    double.Hypot(doc.X - _lassoDocPoints[^1].X, doc.Y - _lassoDocPoints[^1].Y) * _zoom >= 1.5)
                {
                    _lassoDocPoints.Add(doc);
                    UpdateLassoOverlay();
                }
                break;

            case GestureState.Gradient:
                _gradientEndDoc = ConstrainGradientEnd(ViewToDoc(view), _gradientStartDoc, e.Modifiers.HasFlag(VirtualKeyModifiers.Shift));
                UpdateGradientOverlay();
                break;

            case GestureState.Transform:
                DragTransform(ViewToDoc(view), e.Modifiers.HasFlag(VirtualKeyModifiers.Shift), e.Modifiers.HasFlag(VirtualKeyModifiers.Menu));
                RequestFrame();
                break;

            case GestureState.Wand:
                if (_wand is { } wand)
                {
                    UpdateWandTolerance(wand, view);
                    UpdateWandPreview(wand);
                }
                break;

            case GestureState.ResizeBrush:
                UpdateBrushResizeGesture(view);
                break;

            case GestureState.ResizeReleased:
                // Anti-paint guard after Esc cancellation: ignore movement until pointer lift.
                break;
        }
        e.MarkHandled();
    }

    private void OnSurfacePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (UseRoutedPointer(e)) HandlePointerReleased(new CanvasPointerEvent(SurfacePanel, e));
    }

    private void HandlePointerReleased(CanvasPointerEvent e)
    {
        if (_viewModel == null) return;
        var pt = e.Current;
        if (_activePointerId != pt.PointerId) return;
        UpdatePointerHover(pt);

        Point view = pt.Position;
        Point doc = ViewToDoc(view);

        switch (_gesture)
        {
            case GestureState.Liquify:
                PushLiquifySamples(e, released: true);
                FinishLiquify(commit: true, releaseCapture: false);
                break;

            case GestureState.Paint:
                _airbrushTimer.Stop();
                PushIntermediatePenSamples(e);
                _viewModel.Session.EndStroke();
                if (_strokeTool != _viewModel.ActiveTool) _viewModel.ApplyActiveBrushToEngine();
                _viewModel.SyncFromEngine();
                break;

            case GestureState.Willow:
                PushIntermediateWillowPoints(e, updateOverlay: false);
                _viewModel.Session.FinishWillow();
                ClearWillowOverlayState();
                _viewModel.SyncFromEngine();
                break;

            case GestureState.Lasso:
                _lassoDocPoints.Add(doc);
                if (_lassoDocPoints.Count >= 3)
                {
                    InkPoint[] pts = new InkPoint[_lassoDocPoints.Count];
                    for (int i = 0; i < _lassoDocPoints.Count; i++)
                    {
                        pts[i] = new InkPoint((float)_lassoDocPoints[i].X, (float)_lassoDocPoints[i].Y);
                    }
                    _viewModel.Session.SelectionLasso(pts, _lassoMaskOp);
                    _viewModel.SyncFromEngine();
                }
                _lassoDocPoints.Clear();
                _overlay.UpdateLassoPolygon(null);
                break;

            case GestureState.Gradient:
                _gradientEndDoc = ConstrainGradientEnd(doc, _gradientStartDoc, e.Modifiers.HasFlag(VirtualKeyModifiers.Shift));
                CommitGradientDrag(_gradientEndDoc);
                _overlay.UpdateGradientGuide(null, null, _viewModel.GradientShape, default, default);
                break;

            case GestureState.Pick:
                FinishPickGesture(doc, view);
                break;

            case GestureState.Transform:
                if (_viewModel.ActiveTool == InkTool.Move)
                {
                    _viewModel.ApplyTransform();
                }
                break;

            case GestureState.Wand:
                if (_wand is { } wand)
                {
                    UpdateWandTolerance(wand, view);
                    wand.Finished = true;
                    UpdateWandPreview(wand);
                }
                HideTransientHud();
                break;

            case GestureState.Rotate:
                HideTransientHud();
                break;

            case GestureState.Zoom:
                UpdateZoomDrag(view);
                if (!_zoomDragged)
                    SetZoom(_zoom * (_zoomClickOut ? 0.8 : 1.25), _pressView);
                break;

            case GestureState.ResizeBrush:
                FinishBrushResizeGesture();
                break;

            case GestureState.ResizeReleased:
                FinishResizeReleasedGesture();
                break;
        }

        _gesture = GestureState.Idle;
        _activePointerId = null;
        _hasLastPenSample = false;
        e.Release();
        UpdateHoverTipDirection();
        RefreshCursorOverlay();
        e.MarkHandled();
    }

    private void OnSurfacePointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!UseRoutedPointer(e)) return;
        if (_hoverPoint?.PointerId == e.Pointer.PointerId) ClearPointerHover();
        if (_activePointerId == e.Pointer.PointerId) CancelActiveGesture();
    }
    private void OnSurfacePointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!UseRoutedPointer(e)) return;
        if (_activePointerId != e.Pointer.PointerId) return;
        if (_hoverPoint?.PointerId == e.Pointer.PointerId) ClearPointerHover();
        CancelActiveGesture();
    }

    private void OnSurfacePointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (UseRoutedPointer(e)) HandlePointerExited(CanvasPoint.Read(e.GetCurrentPoint(SurfacePanel)));
    }

    private void OnSurfacePointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(SurfacePanel);
        UpdatePointerHover(CanvasPoint.Read(pt));
        if (_gesture == GestureState.Idle) UpdateHoverTipDirection();
        RefreshCursorOverlay();
        if (ApplyWheel(pt.Position, pt.Properties.MouseWheelDelta, pt.Properties.IsHorizontalMouseWheel))
            e.Handled = true;
    }

    private bool ApplyWheel(Point position, int delta, bool horizontal)
    {
        if (delta == 0) return false;

        bool ctrl = IsKeyDown(VirtualKey.Control);
        bool alt = IsKeyDown(VirtualKey.Menu);
        bool shift = IsKeyDown(VirtualKey.Shift);

        if (ctrl || alt || !horizontal)
        {
            if (ctrl || alt)
            {
                double factor = Math.Exp(Math.Clamp(delta / 120.0 * 0.16, -0.7, 0.7));
                SetZoom(_zoom * factor, position);
            }
            else if (shift)
            {
                _offset = new Point(_offset.X + delta * 0.4, _offset.Y);
                _isFitted = false;
                QueueViewportUpdate();
            }
            else
            {
                // Standard wheel zooms smoothly in painting mode (Photoshop/Clip Studio/InkStone desktop feel)
                double factor = Math.Exp(Math.Clamp(delta / 120.0 * 0.14, -0.7, 0.7));
                SetZoom(_zoom * factor, position);
            }
            return true;
        }
        return false;
    }

    private void OnManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
    {
        if (e.PointerDeviceType != PointerDeviceType.Touch || !_isWindowActive || _viewModel?.IsGalleryVisible != false)
            return;
        Point center = e.Position;
        var before = new Point(center.X - e.Delta.Translation.X, center.Y - e.Delta.Translation.Y);
        ApplyCameraGesture(before, center, e.Delta.Scale, e.Delta.Rotation * Math.PI / 180.0);
        e.Handled = true;
    }

    private void ApplyCameraGesture(Point before, Point after, double scale, double screenRotation)
    {
        var current = CameraState;
        var next = CanvasCameraTransform.ApplyGesture(
            current,
            before.X, before.Y,
            after.X, after.Y,
            scale,
            screenRotation);
        if (next == current) return;
        _offset = new Point(next.OffsetX, next.OffsetY);
        _zoom = next.Zoom;
        _rotation = next.Rotation;
        _isFitted = false;
        QueueViewportUpdate();
    }

    private void PushIntermediatePenSamples(CanvasPointerEvent e)
    {
        if (_viewModel == null) return;
        var raw = e.GetHistory();
        int capacity = raw.Length + 1;
        Span<InkPenSample> buffer = capacity <= 65 ? stackalloc InkPenSample[capacity] : new InkPenSample[capacity];
        int written = 0;
        bool airbrush = _strokeTool.IsBrushStroke() && _viewModel.GetEffectiveBrushFamily(_strokeTool) == InkBrushFamily.Air;
        bool moved = false;
        foreach (var point in e.ContactHistory(raw))
        {
            var sample = ToPenSample(point);
            if (_hasLastPenSample && sample.Timestamp < _lastPenSample.Timestamp) continue;
            // Ignore digitizer jitter within one DIP, but count a slow drift away from the anchor.
            if (airbrush && ((!_hasLastPenSample && written == 0) ||
                double.Hypot(point.Position.X - _airbrushMotionAnchor.X, point.Position.Y - _airbrushMotionAnchor.Y) > 1.0))
            {
                _airbrushMotionAnchor = point.Position;
                moved = true;
            }
            buffer[written++] = sample;
        }
        if (written == 0) return;
        var batch = buffer[..written];
        _lastPenSample = batch[^1];
        _hasLastPenSample = true;
        _viewModel.Session.PushStrokeSamples(batch, out _lastStrokeAngle);
        if (moved) _airbrushHoldFromMs = Environment.TickCount64 + AirbrushIdleDelayMs;
        var profile = _viewModel.GetEffectiveBrushProfile(_strokeTool);
        var family = _viewModel.GetEffectiveBrushFamily(_strokeTool);
        _viewModel.LiveTipDirectionRadians = _strokeTool.IsBrushStroke() && profile.IsFollowDirection
            ? OverlayRenderer.ComputeTiltDirection(profile, family, _lastPenSample.TiltX, _lastPenSample.TiltY) ?? _lastStrokeAngle
            : null;
        RequestFrame();
    }

    private void PushIntermediateWillowPoints(CanvasPointerEvent e, bool updateOverlay = true)
    {
        if (_viewModel == null) return;
        var raw = e.GetHistory();
        int capacity = raw.Length + 1;
        Span<InkPoint> points = capacity <= 65 ? stackalloc InkPoint[capacity] : new InkPoint[capacity];
        int written = 0;
        foreach (var point in e.ContactHistory(raw))
        {
            Point doc = ViewToDoc(point.Position);
            points[written++] = new InkPoint((float)doc.X, (float)doc.Y);
            if (updateOverlay)
            {
                if (_willowDocPoints.Count == 0 ||
                    double.Hypot(point.Position.X - _lastWillowOverlayView.X, point.Position.Y - _lastWillowOverlayView.Y) >= 2.0)
                {
                    _willowDocPoints.Add(doc);
                    _lastWillowOverlayView = point.Position;
                }
                _willowLiveTipDoc = doc;
            }
        }
        if (written == 0) return;
        _viewModel.Session.AppendWillow(points[..written]);
        if (updateOverlay) _willowOverlayDirty = true;
        RequestFrame();
    }

    private void UpdateWandTolerance(WandGesture wand, Point view)
    {
        if (!wand.Dragged && double.Hypot(view.X - _pressView.X, view.Y - _pressView.Y) < 4) return;
        wand.Dragged = true;
        wand.Tolerance = Math.Clamp(wand.InitialTolerance + (int)Math.Round((view.X - _pressView.X) / 2.2), 0, 255);
        _viewModel!.WandTolerance = wand.Tolerance;
        ShowTransientHud($"容差 {wand.Tolerance}", view);
    }

    private async void UpdateWandPreview(WandGesture wand)
    {
        if (wand.Computing || (wand.ComputedTolerance == wand.Tolerance && !wand.Finished)) return;
        wand.Computing = true;
        await _wandWorker.WaitAsync();
        try
        {
            while (_wand == wand && _viewModel is { } vm)
            {
                int tolerance = wand.Tolerance;
                if (wand.ComputedTolerance != tolerance)
                {
                    var status = await Task.Run(() => InkStoneNative.inkstone_wand_drag_compute(wand.Handle, tolerance));
                    if (_wand != wand) return;
                    if (status != InkStatus.Ok)
                        throw new InvalidOperationException($"魔棒选区计算失败（{status}）");
                    wand.ComputedTolerance = tolerance;
                }
                bool latest = tolerance == wand.Tolerance;
                bool commit = latest && wand.Finished;
                if (latest || !wand.Finished)
                {
                    // The native preview only affects the marching ants. History changes on commit.
                    var status = vm.Session.ShowWandResult(wand.Handle, commit);
                    if (status != InkStatus.Ok)
                    {
                        CancelWand();
                        return;
                    }
                    if (commit)
                    {
                        _wand = null;
                        vm.SyncFromEngine();
                    }
                    RequestFrame();
                }
                if (latest) return;
            }
        }
        catch (Exception ex)
        {
            if (_wand == wand)
            {
                CancelWand();
                ShowToast(ex.Message);
            }
        }
        finally
        {
            wand.Computing = false;
            if (_wand != wand) wand.Handle.Dispose();
            _wandWorker.Release();
        }
    }

    private void CancelWand()
    {
        if (_wand is not { } wand) return;
        _wand = null;
        _viewModel?.Session.CancelWandPreview();
        if (!wand.Computing) wand.Handle.Dispose();
        HideTransientHud();
        RequestFrame();
    }

    public void CancelActiveGesture()
    {
        CancelBrushResizeHard();
        FinishLiquify(commit: false);
        CancelWand();
        _airbrushTimer.Stop();
        if (_viewModel != null)
        {
            if (_gesture == GestureState.Paint)
            {
                _viewModel.Session.CancelStroke();
                if (_strokeTool != _viewModel.ActiveTool) _viewModel.ApplyActiveBrushToEngine();
                _viewModel.SyncFromEngine();
            }
            else if (_gesture == GestureState.Willow)
            {
                _viewModel.Session.CancelWillow();
                RequestFrame();
            }
            else if (_gesture == GestureState.Rotate) SetScreenRotation(_rotateStartScreen);
        }
        _gesture = GestureState.Idle;
        _activePointerId = null;
        _hasLastPenSample = false;
        ResetShortcutGestureKeys();
        if (_viewModel != null) _viewModel.LiveTipDirectionRadians = null;
        ClearWillowOverlayState();
        _lassoDocPoints.Clear();
        ResetPickState();
        _overlay.HideResizePreview();
        _overlay.UpdateLassoPolygon(null);
        _overlay.UpdateGradientGuide(null, null, InkGradientOp.Linear, default, default);
        HideTransientHud();
        SurfacePanel.ReleasePointerCaptures();
        RefreshCursorOverlay();
    }

    // ── Keyboard Shortcut Modifiers (called from MainWindow / StudioView) ───
    public void OnModifierKeyDown(VirtualKey key)
    {
        if (key == VirtualKey.Space) { _spaceHeld = true; RefreshCursorOverlay(); }
        else if (key == VirtualKey.R) { _rotateKeyHeld = true; RefreshCursorOverlay(); }
        else if (key == VirtualKey.Menu) { _altHeld = true; RefreshCursorOverlay(); }
    }

    public void OnModifierKeyUp(VirtualKey key)
    {
        if (key == VirtualKey.Space) { _spaceHeld = false; RefreshCursorOverlay(); }
        else if (key == VirtualKey.R) { _rotateKeyHeld = false; RefreshCursorOverlay(); }
        else if (key == VirtualKey.Menu) { _altHeld = false; RefreshCursorOverlay(); }
    }

    public bool HandleEscapeKey()
    {
        if (CancelBrushResizeByEscape())
            return true;
        if (_gesture != GestureState.Idle || _wand != null)
        {
            CancelActiveGesture();
            return true;
        }
        if (_viewModel == null) return false;
        if (_viewModel.HasFloatingTransform)
        {
            _viewModel.CancelTransform();
            return true;
        }
        if (_viewModel.HasSelection)
        {
            _viewModel.ClearSelection();
            return true;
        }
        return false;
    }

    public bool HandleArrowNudge(VirtualKey key, bool shift)
    {
        if (_viewModel == null || _viewModel.ActiveTool is not (InkTool.Move or InkTool.Transform)) return false;
        if (!_viewModel.HasFloatingTransform)
        {
            if (!_viewModel.Session.BeginTransform(out _)) return false;
            _viewModel.SyncFromEngine();
        }
        if (!_viewModel.Session.TryGetTransformState(out _, out _, out var mat)) return false;
        float step = shift ? 10f : 1f;
        var delta = key switch
        {
            VirtualKey.Left => InkAffineTransform.Translation(-step, 0f),
            VirtualKey.Right => InkAffineTransform.Translation(step, 0f),
            VirtualKey.Up => InkAffineTransform.Translation(0f, -step),
            VirtualKey.Down => InkAffineTransform.Translation(0f, step),
            _ => InkAffineTransform.Identity,
        };
        _viewModel.Session.SetTransformMatrix(mat.Concat(delta));
        RequestFrame();
        if (_viewModel.ActiveTool == InkTool.Move)
        {
            _viewModel.ApplyTransform();
        }
        else
        {
            RefreshTransformOverlay();
        }
        return true;
    }

    // ── Transform & Overlay Helpers ──────────────────────────────────────────
    private Point[] ComputeTransformHandles(InkPoint[] corners)
    {
        Point[] c = new Point[4];
        for (int i = 0; i < 4; i++) c[i] = DocToView(new Point(corners[i].X, corners[i].Y));
        static Point Mid(Point a, Point b) => new((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5);
        Point top = Mid(c[0], c[1]);
        Point center = Mid(c[0], c[2]);
        double len = Math.Max(0.1, double.Hypot(top.X - center.X, top.Y - center.Y));
        return
        [
            c[0], top, c[1], Mid(c[1], c[2]), c[2], Mid(c[2], c[3]), c[3], Mid(c[3], c[0]),
            new Point(top.X + (top.X - center.X) / len * 25.0, top.Y + (top.Y - center.Y) / len * 25.0),
        ];
    }

    private void DragTransform(Point pDoc, bool shift, bool skew)
    {
        if (_viewModel == null) return;
        Point initial = ViewToDoc(_pressView);
        var b = _transformSourceBounds;
        InkPoint bCenter = _transformStartMatrix.TransformPoint(new InkPoint(b.X + b.Width * 0.5f, b.Y + b.Height * 0.5f));

        if (_transformHandleIndex < 0)
        {
            var mat = _transformStartMatrix.Concat(InkAffineTransform.Translation((float)(pDoc.X - initial.X), (float)(pDoc.Y - initial.Y)));
            _viewModel.Session.SetTransformMatrix(mat);
            RefreshTransformOverlay();
            return;
        }

        if (_transformHandleIndex == 8)
        {
            float angle = MathF.Atan2((float)pDoc.Y - bCenter.Y, (float)pDoc.X - bCenter.X)
                        - MathF.Atan2((float)initial.Y - bCenter.Y, (float)initial.X - bCenter.X);
            if (shift) angle = MathF.Round(angle / (MathF.PI / 12f)) * (MathF.PI / 12f);
            var rot = InkAffineTransform.Translation(-bCenter.X, -bCenter.Y)
                .Concat(InkAffineTransform.Rotation(angle))
                .Concat(InkAffineTransform.Translation(bCenter.X, bCenter.Y));
            _viewModel.Session.SetTransformMatrix(_transformStartMatrix.Concat(rot));
            RefreshTransformOverlay();
            return;
        }

        float[] nxArr = [0f, 0.5f, 1f, 1f, 1f, 0.5f, 0f, 0f];
        float[] nyArr = [0f, 0f, 0f, 0.5f, 1f, 1f, 1f, 0.5f];
        float nx = nxArr[_transformHandleIndex];
        float ny = nyArr[_transformHandleIndex];
        InkPoint anchor = new(b.X + b.Width * (1f - nx), b.Y + b.Height * (1f - ny));
        InkAffineTransform inv = _transformStartMatrix.Invert();
        InkPoint a = inv.TransformPoint(new InkPoint((float)initial.X, (float)initial.Y));
        InkPoint d = inv.TransformPoint(new InkPoint((float)pDoc.X, (float)pDoc.Y));

        if (skew && (nx == 0.5f || ny == 0.5f))
        {
            InkAffineTransform shear = nx == 0.5f
                ? new InkAffineTransform { A = 1f, B = 0f, C = (d.X - a.X) / MathF.Max(1e-4f, MathF.Abs(a.Y - anchor.Y)) * MathF.Sign(a.Y - anchor.Y), D = 1f }
                : new InkAffineTransform { A = 1f, B = (d.Y - a.Y) / MathF.Max(1e-4f, MathF.Abs(a.X - anchor.X)) * MathF.Sign(a.X - anchor.X), C = 0f, D = 1f };
            if (!float.IsFinite(shear.B) || !float.IsFinite(shear.C)) return;
            var t = InkAffineTransform.Translation(-anchor.X, -anchor.Y)
                .Concat(shear)
                .Concat(InkAffineTransform.Translation(anchor.X, anchor.Y));
            _viewModel.Session.SetTransformMatrix(t.Concat(_transformStartMatrix));
            RefreshTransformOverlay();
            return;
        }

        float sx = nx == 0.5f ? 1f : (d.X - anchor.X) / (a.X - anchor.X);
        float sy = ny == 0.5f ? 1f : (d.Y - anchor.Y) / (a.Y - anchor.Y);
        if (shift && nx != 0.5f && ny != 0.5f)
        {
            float m = MathF.Max(MathF.Abs(sx), MathF.Abs(sy));
            sx = sx < 0 ? -m : m;
            sy = sy < 0 ? -m : m;
        }
        if (!float.IsFinite(sx) || !float.IsFinite(sy) || MathF.Abs(sx) < 0.005f || MathF.Abs(sy) < 0.005f) return;
        var scaled = InkAffineTransform.Translation(-anchor.X, -anchor.Y)
            .Concat(InkAffineTransform.Scale(sx, sy))
            .Concat(InkAffineTransform.Translation(anchor.X, anchor.Y));
        _viewModel.Session.SetTransformMatrix(scaled.Concat(_transformStartMatrix));
        RefreshTransformOverlay();
    }

    private void RefreshTransformOverlay()
    {
        if (_viewModel == null || _viewModel.ActiveTool != InkTool.Transform || !_viewModel.HasFloatingTransform)
        {
            _overlay.UpdateTransformHandles(null);
            return;
        }
        if (_viewModel.Session.TryGetTransformState(out var corners, out _, out _))
        {
            _overlay.UpdateTransformHandles(ComputeTransformHandles(corners));
        }
        else
        {
            _overlay.UpdateTransformHandles(null);
        }
    }

    private void UpdatePointerHover(CanvasPoint point, bool hoverOnly = false)
    {
        if (point.PointerDeviceType == PointerDeviceType.Touch && _activePointerId is { } activeId && activeId != point.PointerId)
            return;

        Point p = point.Position;
        if (p.X < 0 || p.Y < 0 || p.X >= SurfacePanel.ActualWidth || p.Y >= SurfacePanel.ActualHeight)
        {
            ClearPointerHover();
            return;
        }

        // Windows can hand the pen's stationary position to the mouse on proximity loss.
        if (hoverOnly && point.PointerDeviceType == PointerDeviceType.Mouse &&
            _hoverPoint is { PointerDeviceType: PointerDeviceType.Pen } pen &&
            Math.Abs(p.X - pen.Position.X) * SurfacePanel.CompositionScaleX <= 1.0 &&
            Math.Abs(p.Y - pen.Position.Y) * SurfacePanel.CompositionScaleY <= 1.0)
            return;

        // Capture routes moves over sibling controls to SurfacePanel. Use the real hit target for the pen tip.
        if (_isPenCursorSuppressed && point.PointerDeviceType == PointerDeviceType.Pen &&
            _activePointerId == point.PointerId && !IsSurfaceAtViewPoint(p))
        {
            ClearPointerHover();
            return;
        }

        _hoverPoint = point;
    }

    private void HandlePointerExited(CanvasPoint point)
    {
        if (_gesture == GestureState.Liquify && _activePointerId == point.PointerId
            && (point.PointerDeviceType != PointerDeviceType.Pen || !point.IsInRange))
            FinishLiquify(commit: !point.IsCanceled);
        if (_hoverPoint is not { } hover) return;
        if (hover.PointerId != point.PointerId || hover.PointerDeviceType != point.PointerDeviceType)
        {
            // The first mouse movement after a lift can jump straight into neighboring UI.
            if (hover is { PointerDeviceType: PointerDeviceType.Pen, IsInRange: false } &&
                point.PointerDeviceType == PointerDeviceType.Mouse && !IsSurfaceAtViewPoint(point.Position))
                ClearPointerHover();
            return;
        }

        if (point is { PointerDeviceType: PointerDeviceType.Pen, IsInRange: false, IsCanceled: false } &&
            !hover.IsEraser && !point.IsEraser &&
            _gesture == GestureState.Idle && _isPenCursorSuppressed &&
            IsSurfaceAtViewPoint(point.Position) && IsSurfaceAtViewPoint(hover.Position))
        {
            // Keep the outline at the last pen position while there is no live hover.
            _hoverPoint = hover with { IsInRange = false };
            UpdateHoverTipDirection();
            return;
        }

        ClearPointerHover();
    }

    private bool IsSurfaceAtViewPoint(Point position) =>
        IsSurfaceAtPoint(SurfacePanel.TransformToVisual(null).TransformPoint(position));

    private bool IsSurfaceAtPoint(Point position) =>
        XamlRoot is { Content: { } content } root &&
        ReferenceEquals(VisualTreeHelper.FindElementsInHostCoordinates(position, content, false).FirstOrDefault(), SurfacePanel) &&
        !VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.IsLightDismissEnabled || p.Child is ContentDialog);

    private void UpdateHoverTipDirection()
    {
        if (_viewModel == null) return;
        float? direction = null;
        if (_hoverPoint is { PointerDeviceType: PointerDeviceType.Pen, IsInRange: true } point &&
            IsDocPointInBounds(ViewToDoc(point.Position)))
        {
            InkTool tool = point.IsEraser && _viewModel.ActiveTool != InkTool.Liquify ? InkTool.Eraser : _viewModel.ActiveTool;
            if (tool.IsBrushStroke())
            {
                var profile = _viewModel.GetEffectiveBrushProfile(tool);
                var family = _viewModel.GetEffectiveBrushFamily(tool);
                if (profile.IsFollowDirection)
                {
                    var (tiltX, tiltY) = DocumentTilt(point);
                    direction = OverlayRenderer.ComputeTiltDirection(profile, family, tiltX, tiltY);
                }
            }
        }
        _viewModel.LiveTipDirectionRadians = direction;
    }

    private void ClearPointerHover()
    {
        _hoverPoint = null;
        if (_gesture == GestureState.Idle) UpdateHoverTipDirection();
        HideBrushCursor();
    }

    private void SetPenCursorSuppressed(bool suppressed)
    {
        if (_isPenCursorSuppressed == suppressed) return;
        ProtectedCursor = suppressed ? TransparentPenCursor.Value : null;
        UpdatePenSourceCursor(suppressed);
        _isPenCursorSuppressed = suppressed;
    }

    private void HideBrushCursor()
    {
        _overlay.HideCursor();
        SetPenCursorSuppressed(false);
    }

    private void RefreshCursorOverlay()
    {
        if (_gesture == GestureState.ResizeBrush)
        {
            _overlay.HideCursor();
            return;
        }

        if (!_isWindowActive || _viewModel is not { IsGalleryVisible: false } viewModel || _hoverPoint is not { } point)
        {
            HideBrushCursor();
            return;
        }

        Point p = point.Position;
        bool isPen = point.PointerDeviceType == PointerDeviceType.Pen;
        if (isPen && !point.IsInRange && !IsSurfaceAtViewPoint(p))
        {
            ClearPointerHover();
            return;
        }

        bool painting = _gesture == GestureState.Paint && _activePointerId == point.PointerId;
        bool liquifying = _gesture == GestureState.Liquify && _activePointerId == point.PointerId;
        InkTool tool = painting ? _strokeTool : viewModel.ActiveTool;
        if (!painting && isPen && point.IsEraser &&
            tool is InkTool.Brush or InkTool.Eraser or InkTool.Smudge or InkTool.Willow)
        {
            tool = InkTool.Eraser;
        }

        // The pen replaces the system cursor across the work area, including the canvas matte.
        if (tool is not (InkTool.Brush or InkTool.Eraser or InkTool.Smudge or InkTool.Liquify) ||
            IsShortcutGestureSuppressingHoverCursor(viewModel.ActiveTool, painting, liquifying) ||
            (!isPen && !IsDocPointInBounds(ViewToDoc(p))))
        {
            HideBrushCursor();
            return;
        }

        float size = tool switch
        {
            InkTool.Liquify => liquifying ? _liquifyDiameter : viewModel.LiquifyDiameter,
            _ => viewModel.GetEffectiveBrushSize(tool),
        };
        var family = viewModel.GetEffectiveBrushFamily(tool);
        var profile = viewModel.GetEffectiveBrushProfile(tool);
        bool isErasingCursor = tool == InkTool.Eraser || (tool == InkTool.Brush && viewModel.IsTransparentForeground);
        var (tiltX, tiltY) = isPen ? DocumentTilt(point) : (0f, 0f);

        _overlay.UpdateBrushCursor(
            p,
            size * _zoom * 0.5,
            tool,
            family,
            profile,
            painting && isPen ? Math.Clamp(point.Pressure, 0.001f, 1f) : 1f,
            tiltX,
            tiltY,
            _lastStrokeAngle,
            _rotation,
            _flippedH,
            _flippedV,
            isErasingCursor,
            CurrentDpiScale);
        SetPenCursorSuppressed(isPen);
    }

    private WillowCameraSnapshot CaptureWillowCamera() =>
        new(_zoom, _offset, _rotation, _flippedH, _flippedV, SurfacePanel.ActualWidth, SurfacePanel.ActualHeight);

    private void ClearWillowOverlayState()
    {
        _willowOverlayDirty = false;
        _willowDocPoints.Clear();
        _willowLiveTipDoc = null;
        _willowOverlaySyncedCount = 0;
        _overlay.ClearWillowPolygon();
    }

    private void UpdateWillowOverlay()
    {
        if (_willowDocPoints.Count == 0)
        {
            _overlay.ClearWillowPolygon();
            _willowOverlaySyncedCount = 0;
            return;
        }
        var camera = CaptureWillowCamera();
        Point? liveTipView = _willowLiveTipDoc is { } tipDoc ? DocToView(tipDoc) : null;
        if (camera != _willowOverlayCamera || _willowOverlaySyncedCount > _willowDocPoints.Count)
        {
            _willowOverlayCamera = camera;
            List<Point> viewPts = new(_willowDocPoints.Count);
            foreach (var d in _willowDocPoints) viewPts.Add(DocToView(d));
            _overlay.SetWillowPolygon(viewPts, liveTipView);
            _willowOverlaySyncedCount = _willowDocPoints.Count;
            return;
        }
        int delta = _willowDocPoints.Count - _willowOverlaySyncedCount;
        if (delta == 0)
        {
            _overlay.AppendWillowPoints([], liveTipView);
            return;
        }
        Span<Point> newPts = delta <= 64 ? stackalloc Point[delta] : new Point[delta];
        for (int i = 0; i < delta; i++)
        {
            newPts[i] = DocToView(_willowDocPoints[_willowOverlaySyncedCount + i]);
        }
        _willowOverlaySyncedCount = _willowDocPoints.Count;
        _overlay.AppendWillowPoints(newPts, liveTipView);
    }

    private void UpdateLassoOverlay()
    {
        List<Point> viewPts = new(_lassoDocPoints.Count);
        foreach (var d in _lassoDocPoints) viewPts.Add(DocToView(d));
        _overlay.UpdateLassoPolygon(viewPts);
    }

    private void UpdateGradientOverlay()
    {
        if (_viewModel == null) return;
        _overlay.UpdateGradientGuide(
            DocToView(_gradientStartDoc),
            DocToView(_gradientEndDoc),
            _viewModel.GradientShape,
            _viewModel.SampleGradientColor(0f),
            _viewModel.SampleGradientColor(1f));
    }

    private Point ConstrainGradientEnd(Point end, Point start, bool shift)
    {
        if (!shift || _viewModel?.GradientShape != InkGradientOp.Linear) return end;
        double dx = end.X - start.X, dy = end.Y - start.Y;
        double len = double.Hypot(dx, dy);
        double step = Math.PI / 4.0;
        double angle = Math.Round(Math.Atan2(dy, dx) / step) * step;
        return new Point(start.X + Math.Cos(angle) * len, start.Y + Math.Sin(angle) * len);
    }

    private double? RotationAngleAt(Point view)
    {
        Point c = ViewCenter;
        return double.Hypot(view.X - c.X, view.Y - c.Y) >= 8.0 ? Math.Atan2(view.Y - c.Y, view.X - c.X) : null;
    }

    private void ShowTransientHud(string text, Point viewAnchor)
    {
        TransientHudText.Text = text;
        TransientHudPill.Visibility = Visibility.Visible;
        double x = Math.Clamp(viewAnchor.X + 18.0, 12.0, Math.Max(12.0, SurfacePanel.ActualWidth - 110.0));
        double y = Math.Clamp(viewAnchor.Y - 34.0, 12.0, Math.Max(12.0, SurfacePanel.ActualHeight - 40.0));
        Canvas.SetLeft(TransientHudPill, x);
        Canvas.SetTop(TransientHudPill, y);
    }

    private void HideTransientHud()
    {
        TransientHudPill.Visibility = Visibility.Collapsed;
    }
}
