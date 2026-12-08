using System;
using System.Diagnostics;
using InkStone.App.Controls.Input;
using InkStone.App.Models;
using InkStone.App.Native;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Windows.Foundation;

namespace InkStone.App.Controls;

/// <summary>
/// Transparent ink painting/erasing, dual-slot Brush-Library Eraser stroke routing,
/// Alpha-Lock enforcement, Current-Layer/All-Layers Eyedropper sampling, and
/// bounded G-Sync-safe render-error backoff retry for CanvasControl.
/// </summary>
public sealed partial class CanvasControl
{
    private RgbColor? _pickLastSampledColor;
    private bool _pickDidSample;
    private (int X, int Y)? _pickLastDocPixel;
    private bool _pickShowedHiddenToast;
    private readonly RenderErrorBackoffPolicy _renderErrorBackoff = new();
    private DispatcherQueueTimer? _renderRetryTimer;

    private void ScheduleRenderRetry(InkStatus status)
    {
        string? detail = InkStoneNative.GetLastError();
        Debug.WriteLine($"[InkStone] RenderIfDirty failed ({status}): {detail}");

        var (shouldRetry, delayMs, shouldEscalate) = _renderErrorBackoff.RecordError();
        if (shouldRetry)
        {
            if (_renderRetryTimer == null)
            {
                _renderRetryTimer = DispatcherQueue.CreateTimer();
                _renderRetryTimer.IsRepeating = false;
                _renderRetryTimer.Tick += OnRenderRetryTick;
            }
            _renderRetryTimer.Stop();
            _renderRetryTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
            _renderRetryTimer.Start();
            return;
        }

        if (shouldEscalate && _viewModel != null)
        {
            bool handledByDeviceRecovery = _viewModel.EscalateRenderErrorToDeviceCheck();
            if (!handledByDeviceRecovery)
            {
                _viewModel.RaiseNotification(string.IsNullOrWhiteSpace(detail)
                    ? "画布渲染暂时失败，请稍后重试。"
                    : $"画布渲染暂时失败：{detail}");
            }
        }
    }

    private void OnRenderRetryTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (!IsLoaded || !_isPanelAttached || _viewModel is not { IsGalleryVisible: false } vm) return;
        if (_viewportUpdatePending || vm.Session.IsPresentDirty())
        {
            RequestFrame();
        }
    }

    private void CancelRenderRetry(bool resetBackoff)
    {
        _renderRetryTimer?.Stop();
        if (resetBackoff)
        {
            _renderErrorBackoff.Reset();
        }
    }

    internal OverlayRenderer Overlay => _overlay;
    internal double CameraZoom => _zoom;
    internal double CameraRotation => _rotation;
    internal bool CameraFlippedH => _flippedH;
    internal bool CameraFlippedV => _flippedV;
    internal double CurrentDpiScale => XamlRoot?.RasterizationScale ?? Math.Max(1.0, SurfacePanel.CompositionScaleX);

    internal void HideCursorForExternalGesture() => HideBrushCursor();
    internal void RefreshCursorAfterExternalGesture() => RefreshCursorOverlay();

    private void OnCursorOverlayInvalidated()
    {
        if (DispatcherQueue.HasThreadAccess) RefreshCursorOverlay();
        else DispatcherQueue.TryEnqueue(RefreshCursorOverlay);
    }

    private void BeginPaintStroke(CanvasPointerEvent e, CanvasPoint pt, InkTool activeTool)
    {
        if (_viewModel == null) return;
        bool penEraserEnd = pt.PointerDeviceType == PointerDeviceType.Pen && pt.IsEraser;
        InkTool strokeTool = penEraserEnd ? InkTool.Eraser : activeTool;
        bool erasing = strokeTool == InkTool.Eraser || (strokeTool == InkTool.Brush && _viewModel.IsTransparentForeground);

        if (!_viewModel.CheckAlphaLockForTool(strokeTool, penEraserEnd))
        {
            e.MarkHandled();
            return;
        }

        // Pass the exact recipe for strokeTool directly into BeginStrokeEx
        // (supports Brush-Library Eraser & pen tail without clobbering active slot).
        var settings = _viewModel.BuildNativeBrushSettingsForTool(strokeTool);
        _viewModel.Session.SetForegroundColor(_viewModel.ForegroundColor);

        if (_viewModel.Session.BeginStrokeEx(strokeTool, erasing, settingsOverride: settings, grainSeed: 0) == InkStatus.Ok)
        {
            _gesture = GestureState.Paint;
            _strokeTool = strokeTool;
            _lastStrokeAngle = 0;
            _activePointerId = pt.PointerId;
            e.Capture();
            PushIntermediatePenSamples(e);
            RefreshCursorOverlay();
            if (strokeTool.IsBrushStroke() && _viewModel.GetEffectiveBrushFamily(strokeTool) == InkBrushFamily.Air)
            {
                _airbrushTimer.Start();
            }
        }
        e.MarkHandled();
    }

    private void BeginWillowGesture(CanvasPointerEvent e, CanvasPoint pt, Point doc)
    {
        if (_viewModel == null) return;
        bool eraserEnd = pt.PointerDeviceType == PointerDeviceType.Pen && pt.IsEraser;
        if (!_viewModel.CheckAlphaLockForTool(InkTool.Willow, eraserEnd))
        {
            e.MarkHandled();
            return;
        }

        InkWillowMode mode = (eraserEnd || _viewModel.IsTransparentForeground)
            ? InkWillowMode.Erase
            : _viewModel.WillowMode;
        bool pigment = _viewModel.PigmentMixing && mode != InkWillowMode.Erase;

        if (_viewModel.Session.BeginWillow((float)doc.X, (float)doc.Y, (float)_zoom, mode, _viewModel.WillowOpacity, pigment) == InkStatus.Ok)
        {
            RequestFrame();
            _gesture = GestureState.Willow;
            _activePointerId = pt.PointerId;
            e.Capture();
            _willowDocPoints.Clear();
            _willowDocPoints.Add(doc);
            _lastWillowOverlayView = pt.Position;
            _willowLiveTipDoc = null;
            _willowOverlaySyncedCount = 0;
            _willowOverlayDirty = false;
            _willowOverlayCamera = CaptureWillowCamera();
            _overlay.ClearWillowPolygon();
        }
        e.MarkHandled();
    }

    private void PerformBucketAction(Point doc)
    {
        if (_viewModel == null) return;
        if (!_viewModel.CheckAlphaLockForTool(InkTool.Bucket)) return;

        var opts = _viewModel.BuildNativeBucketOptions();
        if (_viewModel.IsTransparentForeground)
        {
            _viewModel.Session.BucketClear((float)doc.X, (float)doc.Y, in opts, out _);
        }
        else
        {
            _viewModel.Session.BucketFill((float)doc.X, (float)doc.Y, _viewModel.ForegroundColor, in opts);
        }
        _viewModel.SyncFromEngine();
    }

    private void CommitGradientDrag(Point endDoc)
    {
        if (_viewModel == null) return;
        if (!_viewModel.CanApplyCurrentGradient) return;

        if (double.Hypot(endDoc.X - _gradientStartDoc.X, endDoc.Y - _gradientStartDoc.Y) * _zoom >= 2.0)
        {
            var stops = _viewModel.GetNativeGradientStops();
            _viewModel.Session.ApplyGradientEx(
                stops,
                _viewModel.GradientReversed,
                _viewModel.GradientShape,
                new InkPoint((float)_gradientStartDoc.X, (float)_gradientStartDoc.Y),
                new InkPoint((float)endDoc.X, (float)endDoc.Y),
                _viewModel.GradientOpacity,
                out _);
            _viewModel.SyncFromEngine();
        }
    }

    // ── Eyedropper Sampling (AllLayers / CurrentLayer / Mask) ────────────────
    private void StartPickGesture(CanvasPointerEvent e, uint pointerId, Point doc, Point view)
    {
        if (_viewModel == null) return;
        _gesture = GestureState.Pick;
        _activePointerId = pointerId;
        e.Capture();

        _pickPreviousColor = _viewModel.IsTransparentForeground ? null : _viewModel.ForegroundColor;
        _pickLastSampledColor = null;
        _pickDidSample = false;
        _pickLastDocPixel = null;
        _pickShowedHiddenToast = false;

        RefreshCursorOverlay();
        SampleColorAt(doc, view, forceSample: true);
        e.MarkHandled();
    }

    private void SampleColorAt(Point doc, Point view, bool forceSample = false)
    {
        if (_viewModel == null) return;

        string? badgeText = _viewModel.IsEditingMask
            ? "蒙版"
            : (_viewModel.EyedropperSampleSource == InkEyedropperSampleSource.CurrentLayer ? "当前图层" : null);

        bool hiddenCurrentLayer = !_viewModel.IsEditingMask
            && _viewModel.EyedropperSampleSource == InkEyedropperSampleSource.CurrentLayer
            && !_viewModel.IsActiveLayerEffectivelyVisible;

        if (hiddenCurrentLayer)
        {
            if (!_pickShowedHiddenToast)
            {
                _pickShowedHiddenToast = true;
                _viewModel.RaiseNotification("当前图层已隐藏");
            }
            _pickLastSampledColor = null;
            _overlay.UpdateEyedropper(view, _pickPreviousColor, sampledColor: null, badgeText: badgeText);
            return;
        }

        int ix = (int)Math.Floor(doc.X);
        int iy = (int)Math.Floor(doc.Y);
        if (forceSample || _pickLastDocPixel != (ix, iy))
        {
            _pickLastDocPixel = (ix, iy);
            RgbColor? sampled = _viewModel.Session.SampleColor(
                (float)doc.X,
                (float)doc.Y,
                _viewModel.EyedropperSampleSource,
                _viewModel.IsEditingMask);

            if (sampled is { } c)
            {
                _pickLastSampledColor = c;
                _pickDidSample = true;
                _viewModel.SetForegroundColor(c, remember: false);
            }
            else
            {
                // Transparent hit: non-destructive (preserves previous FG / transparent state)
                _pickLastSampledColor = null;
            }
        }

        _overlay.UpdateEyedropper(view, _pickPreviousColor, _pickLastSampledColor, badgeText);
    }

    private void FinishPickGesture(Point doc, Point view)
    {
        if (_viewModel == null) return;
        SampleColorAt(doc, view, forceSample: false);
        if (_pickDidSample)
        {
            _viewModel.RememberCurrentColor();
        }
        ResetPickState();
    }

    private void ResetPickState()
    {
        _pickPreviousColor = null;
        _pickLastSampledColor = null;
        _pickDidSample = false;
        _pickLastDocPixel = null;
        _pickShowedHiddenToast = false;
        _overlay.HideEyedropper();
    }
}
