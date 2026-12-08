using System;
using System.Collections.Generic;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Path = Microsoft.UI.Xaml.Shapes.Path;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;
using InkStone.App.Models;
using InkStone.App.Native;

namespace InkStone.App.Controls;

/// <summary>
/// Crisp DPI-aware vector overlay renderer for CanvasControl:
/// - Brush & Eraser cursor (round, flat, bristle, charcoal grain, exact obtuse triangle for 19 号笔刷)
///   with pixel-aligned dual-contrast dashed outline when erasing (and < 6 DIP solid + 3×3 Accent dot)
/// - Dual-color Eyedropper loupe ring with nullable checkerboard halves and viewport-clamped mode badge
/// - Hold-drag Brush Resize anchored preview ring, interior hardness radial fill, and viewport-clamped HUD
/// - Live Willow polygon preview, Lasso dashed polygon preview, Gradient vector guide, Free Transform handles
/// </summary>
public sealed class OverlayRenderer
{
    private const double MinDashedRadiusDip = 6.0;
    private const double MinHardnessFillRadiusDip = 3.5;
    private const double DashLengthDip = 5.0;
    private const double GapLengthDip = 3.0;

    private readonly Canvas _canvas;
    private readonly AccessibilitySettings _accessibility = new();
    private readonly UISettings _uiSettings = new();
    private readonly WindowThemeChangeListener _themeListener = new();
    private bool _attached;

    private readonly MatrixTransform _outerCursorTransform = new();
    private readonly MatrixTransform _innerCursorTransform = new();
    private (InkBrushTipShape Shape, double RadiusX, double RadiusY)? _cursorSize;
    private (bool IsDashed, double OuterThick, double InnerThick)? _cursorDashState;

    private readonly MatrixTransform _resizeFillTransform = new();
    private readonly MatrixTransform _resizeOuterTransform = new();
    private readonly MatrixTransform _resizeInnerTransform = new();
    private (InkBrushTipShape Shape, double RadiusX, double RadiusY)? _resizeSize;
    private (bool IsDashed, double OuterThick, double InnerThick)? _resizeDashState;

    // Brush / Eraser cursor dual-stroke paths (outer dark + inner light for universal contrast)
    private readonly Path _cursorOuter = new()
    {
        Stroke = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)),
        StrokeThickness = 2.0,
        StrokeDashCap = PenLineCap.Flat,
        Fill = null,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };

    private readonly Path _cursorInner = new()
    {
        Stroke = new SolidColorBrush(Color.FromArgb(242, 255, 255, 255)),
        StrokeThickness = 1.0,
        StrokeDashCap = PenLineCap.Flat,
        Fill = null,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };

    private readonly Ellipse _cursorCenterDot = new()
    {
        Width = 3.0,
        Height = 3.0,
        StrokeThickness = 0.0,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };

    // Hold-drag Brush Resize anchored preview (interior fill + dual ring + < 6 DIP center dot + HUD pill)
    private readonly Path _resizeFill = new()
    {
        Stroke = null,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };

    private readonly Path _resizeOuter = new()
    {
        Stroke = new SolidColorBrush(Color.FromArgb(175, 0, 0, 0)),
        StrokeThickness = 2.2,
        StrokeDashCap = PenLineCap.Flat,
        Fill = null,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };

    private readonly Path _resizeInner = new()
    {
        Stroke = new SolidColorBrush(Color.FromArgb(245, 255, 255, 255)),
        StrokeThickness = 1.0,
        StrokeDashCap = PenLineCap.Flat,
        Fill = null,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };

    private readonly Ellipse _resizeCenterDot = new()
    {
        Width = 3.0,
        Height = 3.0,
        StrokeThickness = 0.0,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };

    private readonly TextBlock _resizeHudText = new()
    {
        FontSize = 12,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        FontFamily = new FontFamily("Segoe UI Variable, Segoe UI"),
    };

    private readonly Border _resizeHudPill = new()
    {
        Padding = new Thickness(10, 4, 10, 4),
        CornerRadius = new CornerRadius(12),
        BorderThickness = new Thickness(1),
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };

    // Eyedropper dual-color loupe + viewport-clamped mode badge
    private readonly Path _loupeLeft = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly Path _loupeRight = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly SolidColorBrush _loupeLeftSolid = new(Colors.Transparent);
    private readonly SolidColorBrush _loupeRightSolid = new(Colors.Transparent);
    private readonly Ellipse _loupeRingOuter = new()
    {
        Width = 38,
        Height = 38,
        Stroke = new SolidColorBrush(Color.FromArgb(165, 0, 0, 0)),
        StrokeThickness = 2.5,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };
    private readonly Ellipse _loupeRingInner = new()
    {
        Width = 36,
        Height = 36,
        Stroke = new SolidColorBrush(Colors.White),
        StrokeThickness = 2.0,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };
    private readonly TextBlock _loupeBadgeText = new()
    {
        FontSize = 11,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
    };
    private readonly Border _loupeBadgePill = new()
    {
        Padding = new Thickness(8, 2, 8, 2),
        CornerRadius = new CornerRadius(10),
        BorderThickness = new Thickness(1),
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };

    // Willow live polygon outline (incrementally mutated once per frame)
    private readonly Polygon _willowOuter = new()
    {
        Stroke = new SolidColorBrush(Color.FromArgb(180, 0, 0, 0)),
        StrokeThickness = 2.0,
        StrokeLineJoin = PenLineJoin.Bevel,
        Fill = null,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };
    private readonly Polygon _willowInner = new()
    {
        Stroke = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)),
        StrokeThickness = 1.0,
        StrokeLineJoin = PenLineJoin.Bevel,
        Fill = null,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };
    private bool _willowHasLiveTip;

    // Lasso polygon outline
    private readonly Path _lassoOuter = new()
    {
        Stroke = new SolidColorBrush(Color.FromArgb(204, 0, 0, 0)),
        StrokeThickness = 1.6,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };
    private readonly Path _lassoInner = new()
    {
        Stroke = new SolidColorBrush(Colors.White),
        StrokeThickness = 1.0,
        StrokeDashArray = [4.0, 4.0],
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };

    // Gradient drag guide
    private readonly Path _gradientOuter = new()
    {
        Stroke = new SolidColorBrush(Color.FromArgb(196, 0, 0, 0)),
        StrokeThickness = 3.0,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };
    private readonly Path _gradientInner = new()
    {
        Stroke = new SolidColorBrush(Colors.White),
        StrokeThickness = 1.1,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };
    private readonly Ellipse _gradientStartHandle = new()
    {
        Width = 9,
        Height = 9,
        Stroke = new SolidColorBrush(Colors.White),
        StrokeThickness = 1.5,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };
    private readonly Ellipse _gradientEndHandle = new()
    {
        Width = 9,
        Height = 9,
        Stroke = new SolidColorBrush(Colors.White),
        StrokeThickness = 1.5,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };

    // Free Transform quad + 9 handles (0..7 square, 8 circular rotation handle)
    private readonly Path _transformBox = new()
    {
        Stroke = new SolidColorBrush(Color.FromArgb(255, 0, 120, 212)),
        StrokeThickness = 1.5,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };
    private readonly Shape[] _transformHandles = new Shape[9];

    public OverlayRenderer(Canvas canvas)
    {
        _canvas = canvas;
        _loupeBadgePill.Child = _loupeBadgeText;
        _resizeHudPill.Child = _resizeHudText;

        _canvas.Children.Add(_gradientOuter);
        _canvas.Children.Add(_gradientInner);
        _canvas.Children.Add(_gradientStartHandle);
        _canvas.Children.Add(_gradientEndHandle);

        _canvas.Children.Add(_willowOuter);
        _canvas.Children.Add(_willowInner);

        _canvas.Children.Add(_lassoOuter);
        _canvas.Children.Add(_lassoInner);

        _canvas.Children.Add(_transformBox);
        for (int i = 0; i < 9; i++)
        {
            Shape shape = i == 8
                ? new Ellipse { Width = 8, Height = 8 }
                : new Rectangle { Width = 8, Height = 8, RadiusX = 1.5, RadiusY = 1.5 };
            shape.Fill = new SolidColorBrush(Colors.White);
            shape.Stroke = new SolidColorBrush(Color.FromArgb(255, 24, 24, 28));
            shape.StrokeThickness = 1.2;
            shape.IsHitTestVisible = false;
            shape.Visibility = Visibility.Collapsed;
            _transformHandles[i] = shape;
            _canvas.Children.Add(shape);
        }

        _canvas.Children.Add(_loupeLeft);
        _canvas.Children.Add(_loupeRight);
        _canvas.Children.Add(_loupeRingOuter);
        _canvas.Children.Add(_loupeRingInner);
        _canvas.Children.Add(_loupeBadgePill);

        _canvas.Children.Add(_resizeFill);
        _canvas.Children.Add(_resizeOuter);
        _canvas.Children.Add(_resizeInner);
        _canvas.Children.Add(_resizeCenterDot);
        _canvas.Children.Add(_resizeHudPill);

        _canvas.Children.Add(_cursorOuter);
        _canvas.Children.Add(_cursorInner);
        _canvas.Children.Add(_cursorCenterDot);

        RefreshSystemBrushes();
    }

    public void Attach()
    {
        if (_attached) return;
        _attached = true;
        _themeListener.Attach(_canvas, () => _canvas.DispatcherQueue?.TryEnqueue(RefreshSystemBrushes));
        RefreshSystemBrushes();
    }

    public void Detach()
    {
        if (!_attached) return;
        _attached = false;
        _themeListener.Detach();
    }

    public void RefreshSystemBrushes()
    {
        bool hc = _accessibility.HighContrast;
        Color accent = ResolveAccentColor();

        _cursorCenterDot.Fill = new SolidColorBrush(accent);
        _resizeCenterDot.Fill = new SolidColorBrush(accent);

        if (hc)
        {
            Color bg = _uiSettings.GetColorValue(UIColorType.Background);
            Color fg = _uiSettings.GetColorValue(UIColorType.Foreground);
            _cursorOuter.Stroke = new SolidColorBrush(bg);
            _cursorInner.Stroke = new SolidColorBrush(fg);
            _resizeOuter.Stroke = new SolidColorBrush(bg);
            _resizeInner.Stroke = new SolidColorBrush(fg);
            _loupeRingOuter.Stroke = new SolidColorBrush(bg);
            _loupeRingInner.Stroke = new SolidColorBrush(fg);
            _cursorCenterDot.Stroke = new SolidColorBrush(bg);
            _cursorCenterDot.StrokeThickness = 0.75;
            _resizeCenterDot.Stroke = new SolidColorBrush(bg);
            _resizeCenterDot.StrokeThickness = 0.75;

            var pillBg = new SolidColorBrush(bg);
            var pillFg = new SolidColorBrush(fg);
            _loupeBadgePill.Background = pillBg;
            _loupeBadgePill.BorderBrush = pillFg;
            _loupeBadgeText.Foreground = pillFg;
            _resizeHudPill.Background = pillBg;
            _resizeHudPill.BorderBrush = pillFg;
            _resizeHudText.Foreground = pillFg;
        }
        else
        {
            _cursorOuter.Stroke = new SolidColorBrush(Color.FromArgb(165, 0, 0, 0));
            _cursorInner.Stroke = new SolidColorBrush(Color.FromArgb(242, 255, 255, 255));
            _resizeOuter.Stroke = new SolidColorBrush(Color.FromArgb(178, 0, 0, 0));
            _resizeInner.Stroke = new SolidColorBrush(Color.FromArgb(245, 255, 255, 255));
            _loupeRingOuter.Stroke = new SolidColorBrush(Color.FromArgb(165, 0, 0, 0));
            _loupeRingInner.Stroke = new SolidColorBrush(Colors.White);
            _cursorCenterDot.StrokeThickness = 0.0;
            _resizeCenterDot.StrokeThickness = 0.0;

            Brush chromeBg = ThemeResourceHelper.GetBrush(_canvas, "FloatingChromeBrush");
            Brush chromeBorder = ThemeResourceHelper.GetBrush(_canvas, "FloatingChromeBorderBrush");
            Brush textFg = ThemeResourceHelper.GetBrush(_canvas, "TextFillColorPrimaryBrush");
            _loupeBadgePill.Background = chromeBg;
            _loupeBadgePill.BorderBrush = chromeBorder;
            _loupeBadgeText.Foreground = textFg;
            _resizeHudPill.Background = chromeBg;
            _resizeHudPill.BorderBrush = chromeBorder;
            _resizeHudText.Foreground = textFg;
        }
    }

    private Color ResolveAccentColor()
    {
        try
        {
            return _uiSettings.GetColorValue(UIColorType.Accent);
        }
        catch
        {
            return Color.FromArgb(255, 0, 120, 212);
        }
    }

    private static double QuantizeThickness(double logicalDip, double scale)
    {
        if (scale <= 0 || !double.IsFinite(scale)) scale = 1.0;
        double px = Math.Max(1.0, Math.Round(logicalDip * scale));
        return px / scale;
    }

    private static Geometry BuildTipOutline(InkBrushTipShape shape, double rx, double ry) => shape switch
    {
        InkBrushTipShape.ObtuseTriangle => CreateObtuseTriangleGeometry(rx, ry / Math.Max(1e-4, rx)),
        InkBrushTipShape.Flat => CreateRoundedRectGeometry(rx, ry, Math.Min(rx, ry) * 0.28),
        InkBrushTipShape.Bristle => CreateRoundedRectGeometry(rx, ry, Math.Min(rx, ry) * 0.53),
        _ => new EllipseGeometry { RadiusX = rx, RadiusY = ry },
    };

    private static (InkBrushTipShape Shape, double Rx, double Ry, Matrix Matrix) ComputeTipGeometry(
        Point viewPos,
        double radiusPx,
        InkTool tool,
        InkBrushFamily family,
        InkBrushProfile profile,
        float pressure,
        float tiltX,
        float tiltY,
        float lastAngle,
        double viewRotationRadians,
        bool flippedH,
        bool flippedV)
    {
        InkBrushTipShape shape = InkBrushTipShape.Round;
        double rx = tool == InkTool.Liquify ? radiusPx : Math.Max(2.0, radiusPx);
        double ry = rx;
        Matrix matrix = Matrix.Identity;
        matrix.OffsetX = viewPos.X;
        matrix.OffsetY = viewPos.Y;

        if (tool.IsBrushStroke())
        {
            var (widthScale, aspect) = ComputeTipScale(profile, family, pressure, tiltX, tiltY);
            rx = Math.Max(2.0, radiusPx * widthScale);
            ry = Math.Max(1.5, rx * aspect);
            shape = profile.TipShape;

            float? tiltDir = ComputeTiltDirection(profile, family, tiltX, tiltY);
            double direction = tiltDir ?? (profile.IsFollowDirection ? lastAngle : 0f);
            double totalAngle = direction + profile.Angle * Math.PI / 180.0;

            double cTip = Math.Cos(totalAngle), sTip = Math.Sin(totalAngle);
            double sx = flippedH ? -1.0 : 1.0;
            double sy = flippedV ? -1.0 : 1.0;
            double cView = Math.Cos(viewRotationRadians), sView = Math.Sin(viewRotationRadians);

            double u11 = sx * cView, u12 = sy * sView;
            double u21 = -sx * sView, u22 = sy * cView;

            matrix = new Matrix(
                cTip * u11 + sTip * u21,
                cTip * u12 + sTip * u22,
                -sTip * u11 + cTip * u21,
                -sTip * u12 + cTip * u22,
                viewPos.X,
                viewPos.Y);
        }

        return (shape, rx, ry, matrix);
    }

    private static void ApplyDualStrokeStyle(
        Path outer,
        Path inner,
        bool useDashed,
        double dpiScale,
        bool highContrast,
        ref (bool IsDashed, double OuterThick, double InnerThick)? cached)
    {
        double outerThick = QuantizeThickness(highContrast ? 2.6 : 2.1, dpiScale);
        double innerThick = QuantizeThickness(highContrast ? 1.2 : 1.0, dpiScale);

        var next = (useDashed, outerThick, innerThick);
        if (cached == next) return;
        cached = next;

        outer.StrokeThickness = outerThick;
        inner.StrokeThickness = innerThick;

        if (useDashed)
        {
            // WinUI StrokeDashArray is measured in multiples of StrokeThickness.
            // Dividing DIP lengths by each path's quantized thickness aligns outer & inner dashes pixel-for-pixel.
            outer.StrokeDashArray = [DashLengthDip / outerThick, GapLengthDip / outerThick];
            inner.StrokeDashArray = [DashLengthDip / innerThick, GapLengthDip / innerThick];
        }
        else
        {
            outer.StrokeDashArray = null;
            inner.StrokeDashArray = null;
        }
    }

    public void HideCursor()
    {
        _cursorOuter.Visibility = Visibility.Collapsed;
        _cursorInner.Visibility = Visibility.Collapsed;
        _cursorCenterDot.Visibility = Visibility.Collapsed;
    }

    public void UpdateBrushCursor(
        Point viewPos,
        double radiusPx,
        InkTool tool,
        InkBrushFamily family,
        InkBrushProfile profile,
        float pressure,
        float tiltX,
        float tiltY,
        float lastAngle,
        double viewRotationRadians,
        bool flippedH,
        bool flippedV,
        bool isErasingCursor = false,
        double dpiScale = 1.0)
    {
        var (shape, rx, ry, matrix) = ComputeTipGeometry(
            viewPos, radiusPx, tool, family, profile,
            pressure, tiltX, tiltY, lastAngle,
            viewRotationRadians, flippedH, flippedV);

        if (_cursorSize != (shape, rx, ry))
        {
            _cursorOuter.Data = BuildTipOutline(shape, rx, ry);
            _cursorOuter.Data.Transform = _outerCursorTransform;
            _cursorInner.Data = BuildTipOutline(shape, rx, ry);
            _cursorInner.Data.Transform = _innerCursorTransform;
            _cursorSize = (shape, rx, ry);
        }

        double minRadius = Math.Min(rx, ry);
        bool useDashed = isErasingCursor && minRadius >= MinDashedRadiusDip;
        bool showCenterDot = isErasingCursor && minRadius < MinDashedRadiusDip;

        ApplyDualStrokeStyle(_cursorOuter, _cursorInner, useDashed, dpiScale, _accessibility.HighContrast, ref _cursorDashState);

        _outerCursorTransform.Matrix = matrix;
        _innerCursorTransform.Matrix = matrix;
        _cursorOuter.Visibility = Visibility.Visible;
        _cursorInner.Visibility = Visibility.Visible;

        if (showCenterDot)
        {
            Canvas.SetLeft(_cursorCenterDot, viewPos.X - 1.5);
            Canvas.SetTop(_cursorCenterDot, viewPos.Y - 1.5);
            _cursorCenterDot.Visibility = Visibility.Visible;
        }
        else
        {
            _cursorCenterDot.Visibility = Visibility.Collapsed;
        }
    }

    // ── Hold-Drag Brush Resize Preview & Viewport-Clamped HUD ────────────────
    public void HideResizePreview()
    {
        _resizeFill.Visibility = Visibility.Collapsed;
        _resizeOuter.Visibility = Visibility.Collapsed;
        _resizeInner.Visibility = Visibility.Collapsed;
        _resizeCenterDot.Visibility = Visibility.Collapsed;
        _resizeHudPill.Visibility = Visibility.Collapsed;
    }

    public void UpdateResizePreview(
        Point anchorView,
        double radiusDip,
        InkTool tool,
        InkBrushFamily family,
        InkBrushProfile profile,
        float? hardness,
        bool isErasingStyle,
        double viewRotationRadians,
        bool flippedH,
        bool flippedV,
        double diameterPx,
        double dpiScale = 1.0)
    {
        var (shape, rx, ry, matrix) = ComputeTipGeometry(
            anchorView, radiusDip, tool, family, profile,
            pressure: 1.0f, tiltX: 0f, tiltY: 0f, lastAngle: 0f,
            viewRotationRadians, flippedH, flippedV);

        if (_resizeSize != (shape, rx, ry))
        {
            _resizeFill.Data = BuildTipOutline(shape, rx, ry);
            _resizeFill.Data.Transform = _resizeFillTransform;
            _resizeOuter.Data = BuildTipOutline(shape, rx, ry);
            _resizeOuter.Data.Transform = _resizeOuterTransform;
            _resizeInner.Data = BuildTipOutline(shape, rx, ry);
            _resizeInner.Data.Transform = _resizeInnerTransform;
            _resizeSize = (shape, rx, ry);
        }

        bool hc = _accessibility.HighContrast;
        double minRadius = Math.Min(rx, ry);
        bool useDashed = isErasingStyle && minRadius >= MinDashedRadiusDip;
        bool showCenterDot = isErasingStyle && minRadius < MinDashedRadiusDip;

        ApplyDualStrokeStyle(_resizeOuter, _resizeInner, useDashed, dpiScale, hc, ref _resizeDashState);

        _resizeFillTransform.Matrix = matrix;
        _resizeOuterTransform.Matrix = matrix;
        _resizeInnerTransform.Matrix = matrix;

        if (minRadius >= MinHardnessFillRadiusDip)
        {
            Color baseColor = isErasingStyle
                ? Color.FromArgb(255, 220, 53, 69)
                : ResolveAccentColor();
            byte aCenter = (byte)Math.Round((hc ? 0.42 : 0.30) * 255.0);
            byte aMid = (byte)Math.Round((hc ? 0.34 : 0.24) * 255.0);
            byte aEdge = (byte)Math.Round(0.02 * 255.0);

            if (hardness is { } h && _uiSettings.AdvancedEffectsEnabled)
            {
                double innerStop = Math.Clamp(h * 0.88, 0.05, 0.94);
                var radial = new RadialGradientBrush
                {
                    MappingMode = BrushMappingMode.RelativeToBoundingBox,
                    Center = new Point(0.5, 0.5),
                    GradientOrigin = new Point(0.5, 0.5),
                    RadiusX = 0.5,
                    RadiusY = 0.5,
                };
                radial.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(aCenter, baseColor.R, baseColor.G, baseColor.B) });
                radial.GradientStops.Add(new GradientStop { Offset = innerStop, Color = Color.FromArgb(aMid, baseColor.R, baseColor.G, baseColor.B) });
                radial.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(aEdge, baseColor.R, baseColor.G, baseColor.B) });
                _resizeFill.Fill = radial;
            }
            else
            {
                _resizeFill.Fill = new SolidColorBrush(Color.FromArgb(aMid, baseColor.R, baseColor.G, baseColor.B));
            }
            _resizeFill.Visibility = Visibility.Visible;
        }
        else
        {
            _resizeFill.Visibility = Visibility.Collapsed;
        }

        _resizeOuter.Visibility = Visibility.Visible;
        _resizeInner.Visibility = Visibility.Visible;

        if (showCenterDot)
        {
            Canvas.SetLeft(_resizeCenterDot, anchorView.X - 1.5);
            Canvas.SetTop(_resizeCenterDot, anchorView.Y - 1.5);
            _resizeCenterDot.Visibility = Visibility.Visible;
        }
        else
        {
            _resizeCenterDot.Visibility = Visibility.Collapsed;
        }

        string diameterText = diameterPx >= 100.0 || Math.Abs(diameterPx - Math.Round(diameterPx)) < 0.05
            ? $"{Math.Round(diameterPx):F0}"
            : $"{diameterPx:F1}";
        _resizeHudText.Text = hardness is { } hVal
            ? $"{diameterText} px · 硬度 {(int)MathF.Round(Math.Clamp(hVal, 0f, 1f) * 100f)}%"
            : $"{diameterText} px";

        _resizeHudPill.Visibility = Visibility.Visible;
        _resizeHudPill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double hudW = Math.Max(72.0, _resizeHudPill.DesiredSize.Width);
        double hudH = Math.Max(26.0, _resizeHudPill.DesiredSize.Height);

        double canvasW = _canvas.ActualWidth > 0 ? _canvas.ActualWidth : 1280.0;
        double canvasH = _canvas.ActualHeight > 0 ? _canvas.ActualHeight : 720.0;
        double maxX = Math.Max(12.0, canvasW - hudW - 12.0);
        double maxY = Math.Max(12.0, canvasH - hudH - 12.0);

        double preferredX = anchorView.X - 16.0;
        double maxRadius = Math.Max(rx, ry);
        double rawY = anchorView.Y - maxRadius - hudH - 10.0;
        double preferredY;
        if (rawY >= 46.0 && maxRadius <= canvasH * 0.4)
        {
            preferredY = rawY;
        }
        else
        {
            double belowY = anchorView.Y + maxRadius + 10.0;
            preferredY = belowY <= maxY
                ? belowY
                : Math.Max(46.0, anchorView.Y - Math.Min(rx, ry) + 12.0);
        }

        Canvas.SetLeft(_resizeHudPill, Math.Clamp(preferredX, 12.0, maxX));
        Canvas.SetTop(_resizeHudPill, Math.Clamp(preferredY, 12.0, maxY));
    }

    // ── Eyedropper Loupe + Nullable Checkerboard + Viewport-Clamped Badge ───
    public void HideEyedropper()
    {
        _loupeLeft.Visibility = Visibility.Collapsed;
        _loupeRight.Visibility = Visibility.Collapsed;
        _loupeRingOuter.Visibility = Visibility.Collapsed;
        _loupeRingInner.Visibility = Visibility.Collapsed;
        _loupeBadgePill.Visibility = Visibility.Collapsed;
    }

    public void UpdateEyedropper(Point viewPos, RgbColor previousColor, RgbColor currentColor) =>
        UpdateEyedropper(viewPos, (RgbColor?)previousColor, (RgbColor?)currentColor, badgeText: null);

    public void UpdateEyedropper(Point viewPos, RgbColor? previousColor, RgbColor? sampledColor, string? badgeText = null)
    {
        const double r = 18.0;
        double canvasW = _canvas.ActualWidth > 0 ? _canvas.ActualWidth : 1280.0;
        double canvasH = _canvas.ActualHeight > 0 ? _canvas.ActualHeight : 720.0;

        double cx = Math.Clamp(viewPos.X, r + 6.0, Math.Max(r + 6.0, canvasW - r - 6.0));
        double cy = viewPos.Y - 34.0;
        if (cy < r + 6.0)
        {
            cy = Math.Min(canvasH - r - 6.0, viewPos.Y + 34.0);
        }

        // Left semicircle = previousColor (or checkerboard if previous FG was transparent)
        var leftFig = new PathFigure { StartPoint = new Point(cx, cy - r), IsClosed = true, IsFilled = true };
        leftFig.Segments.Add(new ArcSegment
        {
            Point = new Point(cx, cy + r),
            Size = new Size(r, r),
            SweepDirection = SweepDirection.Counterclockwise,
            IsLargeArc = false,
        });
        _loupeLeft.Data = new PathGeometry { Figures = [leftFig] };
        if (previousColor is { } prev)
        {
            _loupeLeftSolid.Color = prev.ToWinUIColor();
            _loupeLeft.Fill = _loupeLeftSolid;
        }
        else
        {
            _loupeLeft.Fill = CheckerboardBrushFactory.CreateBrush(_canvas, r * 2.0, r * 2.0, cellDip: 4.5);
        }

        // Right semicircle = sampledColor (or checkerboard if transparent/un-sampled)
        var rightFig = new PathFigure { StartPoint = new Point(cx, cy - r), IsClosed = true, IsFilled = true };
        rightFig.Segments.Add(new ArcSegment
        {
            Point = new Point(cx, cy + r),
            Size = new Size(r, r),
            SweepDirection = SweepDirection.Clockwise,
            IsLargeArc = false,
        });
        _loupeRight.Data = new PathGeometry { Figures = [rightFig] };
        if (sampledColor is { } cur)
        {
            _loupeRightSolid.Color = cur.ToWinUIColor();
            _loupeRight.Fill = _loupeRightSolid;
        }
        else
        {
            _loupeRight.Fill = CheckerboardBrushFactory.CreateBrush(_canvas, r * 2.0, r * 2.0, cellDip: 4.5);
        }

        Canvas.SetLeft(_loupeRingOuter, cx - 19.0);
        Canvas.SetTop(_loupeRingOuter, cy - 19.0);
        Canvas.SetLeft(_loupeRingInner, cx - 18.0);
        Canvas.SetTop(_loupeRingInner, cy - 18.0);

        _loupeLeft.Visibility = Visibility.Visible;
        _loupeRight.Visibility = Visibility.Visible;
        _loupeRingOuter.Visibility = Visibility.Visible;
        _loupeRingInner.Visibility = Visibility.Visible;

        if (!string.IsNullOrEmpty(badgeText))
        {
            _loupeBadgeText.Text = badgeText;
            _loupeBadgePill.Visibility = Visibility.Visible;
            _loupeBadgePill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double bw = Math.Max(36.0, _loupeBadgePill.DesiredSize.Width);
            double bh = Math.Max(20.0, _loupeBadgePill.DesiredSize.Height);

            double bx = Math.Clamp(cx - bw * 0.5, 8.0, Math.Max(8.0, canvasW - bw - 8.0));
            double by = cy + r + 6.0;
            if (by + bh > canvasH - 8.0)
            {
                by = Math.Max(8.0, cy - r - bh - 6.0);
            }
            Canvas.SetLeft(_loupeBadgePill, bx);
            Canvas.SetTop(_loupeBadgePill, by);
        }
        else
        {
            _loupeBadgePill.Visibility = Visibility.Collapsed;
        }
    }

    public void ClearWillowPolygon()
    {
        if (_willowOuter.Points.Count > 0)
        {
            _willowOuter.Points.Clear();
            _willowInner.Points.Clear();
        }
        _willowHasLiveTip = false;
        _willowOuter.Visibility = Visibility.Collapsed;
        _willowInner.Visibility = Visibility.Collapsed;
    }

    public void SetWillowPolygon(IReadOnlyList<Point> committedViewPoints, Point? liveTip)
    {
        var outer = new PointCollection();
        var inner = new PointCollection();
        for (int i = 0; i < committedViewPoints.Count; i++)
        {
            Point p = committedViewPoints[i];
            outer.Add(p);
            inner.Add(p);
        }
        _willowHasLiveTip = false;
        if (liveTip is { } tip && (outer.Count == 0 ||
            Math.Abs(outer[^1].X - tip.X) > 0.01 || Math.Abs(outer[^1].Y - tip.Y) > 0.01))
        {
            outer.Add(tip);
            inner.Add(tip);
            _willowHasLiveTip = true;
        }
        _willowOuter.Points = outer;
        _willowInner.Points = inner;
        Visibility vis = outer.Count >= 2 ? Visibility.Visible : Visibility.Collapsed;
        _willowOuter.Visibility = vis;
        _willowInner.Visibility = vis;
    }

    public void AppendWillowPoints(ReadOnlySpan<Point> newCommitted, Point? liveTip)
    {
        var outer = _willowOuter.Points;
        var inner = _willowInner.Points;
        if (newCommitted.IsEmpty && _willowHasLiveTip && liveTip is { } sameTip && outer.Count > 0 &&
            Math.Abs(outer[^1].X - sameTip.X) <= 0.01 && Math.Abs(outer[^1].Y - sameTip.Y) <= 0.01)
        {
            return;
        }
        if (_willowHasLiveTip && outer.Count > 0)
        {
            outer.RemoveAt(outer.Count - 1);
            inner.RemoveAt(inner.Count - 1);
            _willowHasLiveTip = false;
        }
        for (int i = 0; i < newCommitted.Length; i++)
        {
            Point p = newCommitted[i];
            outer.Add(p);
            inner.Add(p);
        }
        if (liveTip is { } tip && (outer.Count == 0 ||
            Math.Abs(outer[^1].X - tip.X) > 0.01 || Math.Abs(outer[^1].Y - tip.Y) > 0.01))
        {
            outer.Add(tip);
            inner.Add(tip);
            _willowHasLiveTip = true;
        }
        Visibility vis = outer.Count >= 2 ? Visibility.Visible : Visibility.Collapsed;
        if (_willowOuter.Visibility != vis)
        {
            _willowOuter.Visibility = vis;
            _willowInner.Visibility = vis;
        }
    }

    public void UpdateWillowPolygon(IReadOnlyList<Point>? viewPoints)
    {
        if (viewPoints == null || viewPoints.Count < 2)
        {
            ClearWillowPolygon();
            return;
        }
        SetWillowPolygon(viewPoints, null);
    }

    public void UpdateLassoPolygon(IReadOnlyList<Point>? viewPoints)
    {
        if (viewPoints == null || viewPoints.Count < 2)
        {
            _lassoOuter.Visibility = Visibility.Collapsed;
            _lassoInner.Visibility = Visibility.Collapsed;
            return;
        }
        _lassoOuter.Data = BuildPolygonGeometry(viewPoints, closed: true);
        _lassoInner.Data = BuildPolygonGeometry(viewPoints, closed: true);
        _lassoOuter.Visibility = Visibility.Visible;
        _lassoInner.Visibility = Visibility.Visible;
    }

    public void UpdateGradientGuide(Point? startView, Point? endView, InkGradientOp shape, RgbColor startColor, RgbColor endColor)
    {
        if (startView is not { } s || endView is not { } e)
        {
            _gradientOuter.Visibility = Visibility.Collapsed;
            _gradientInner.Visibility = Visibility.Collapsed;
            _gradientStartHandle.Visibility = Visibility.Collapsed;
            _gradientEndHandle.Visibility = Visibility.Collapsed;
            return;
        }

        Geometry BuildGuide()
        {
            var group = new GeometryGroup();
            group.Children.Add(new LineGeometry { StartPoint = s, EndPoint = e });
            if (shape == InkGradientOp.Radial)
            {
                double rad = double.Hypot(e.X - s.X, e.Y - s.Y);
                if (rad > 1.0)
                {
                    group.Children.Add(new EllipseGeometry { Center = s, RadiusX = rad, RadiusY = rad });
                }
            }
            return group;
        }

        _gradientOuter.Data = BuildGuide();
        _gradientInner.Data = BuildGuide();
        _gradientStartHandle.Fill = startColor.A < 0.01f
            ? CheckerboardBrushFactory.CreateBrush(_canvas, 12, 12, cellDip: 3.0)
            : new SolidColorBrush(startColor.ToWinUIColor());
        _gradientEndHandle.Fill = endColor.A < 0.01f
            ? CheckerboardBrushFactory.CreateBrush(_canvas, 12, 12, cellDip: 3.0)
            : new SolidColorBrush(endColor.ToWinUIColor());
        Canvas.SetLeft(_gradientStartHandle, s.X - 4.5);
        Canvas.SetTop(_gradientStartHandle, s.Y - 4.5);
        Canvas.SetLeft(_gradientEndHandle, e.X - 4.5);
        Canvas.SetTop(_gradientEndHandle, e.Y - 4.5);

        _gradientOuter.Visibility = Visibility.Visible;
        _gradientInner.Visibility = Visibility.Visible;
        _gradientStartHandle.Visibility = Visibility.Visible;
        _gradientEndHandle.Visibility = Visibility.Visible;
    }

    public void UpdateTransformHandles(Point[]? handles9)
    {
        if (handles9 == null || handles9.Length < 9)
        {
            _transformBox.Visibility = Visibility.Collapsed;
            for (int i = 0; i < 9; i++) _transformHandles[i].Visibility = Visibility.Collapsed;
            return;
        }

        var quad = new PathFigure { StartPoint = handles9[0], IsClosed = true, IsFilled = false };
        quad.Segments.Add(new LineSegment { Point = handles9[2] });
        quad.Segments.Add(new LineSegment { Point = handles9[4] });
        quad.Segments.Add(new LineSegment { Point = handles9[6] });

        var stem = new PathFigure { StartPoint = handles9[1], IsClosed = false, IsFilled = false };
        stem.Segments.Add(new LineSegment { Point = handles9[8] });

        _transformBox.Data = new PathGeometry { Figures = [quad, stem] };
        _transformBox.Visibility = Visibility.Visible;

        for (int i = 0; i < 9; i++)
        {
            Canvas.SetLeft(_transformHandles[i], handles9[i].X - 4.0);
            Canvas.SetTop(_transformHandles[i], handles9[i].Y - 4.0);
            _transformHandles[i].Visibility = Visibility.Visible;
        }
    }

    /// <summary>
    /// Exact obtuse triangle outline matching InkStone macOS BrushTipShape.obtuseTriangleCGPath
    /// and the HLSL 19 号笔刷 tip mask: vertices (-0.83, 0.55), (0.84, 0.39), (0.25, -0.71), cornerRadius 0.11.
    /// </summary>
    public static PathGeometry CreateObtuseTriangleGeometry(double radius, double aspect)
    {
        ReadOnlySpan<(double X, double Y)> vertices = [(-0.83, 0.55), (0.84, 0.39), (0.25, -0.71)];
        const double cornerRadius = 0.11;

        static double OutwardAngle((double X, double Y) start, (double X, double Y) end) =>
            Math.Atan2(end.X - start.X, start.Y - end.Y);

        var figure = new PathFigure { IsClosed = true, IsFilled = true };
        double scaleX = radius;
        double scaleY = radius * aspect;

        for (int i = 0; i < 3; i++)
        {
            var v = vertices[i];
            var prev = vertices[(i + 2) % 3];
            var next = vertices[(i + 1) % 3];
            double startAngle = OutwardAngle(prev, v);
            double endAngle = OutwardAngle(v, next);

            double sx = (v.X + cornerRadius * Math.Cos(startAngle)) * scaleX;
            double sy = (v.Y + cornerRadius * Math.Sin(startAngle)) * scaleY;
            double ex = (v.X + cornerRadius * Math.Cos(endAngle)) * scaleX;
            double ey = (v.Y + cornerRadius * Math.Sin(endAngle)) * scaleY;

            if (i == 0)
            {
                figure.StartPoint = new Point(sx, sy);
            }
            else
            {
                figure.Segments.Add(new LineSegment { Point = new Point(sx, sy) });
            }

            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(ex, ey),
                Size = new Size(cornerRadius * scaleX, cornerRadius * scaleY),
                SweepDirection = SweepDirection.Counterclockwise,
                IsLargeArc = false,
            });
        }

        return new PathGeometry { Figures = [figure] };
    }

    internal static PathGeometry CreateRoundedRectGeometry(double rx, double ry, double cr)
    {
        cr = Math.Clamp(cr, 0.5, Math.Min(rx, ry));
        var fig = new PathFigure { StartPoint = new Point(-rx + cr, -ry), IsClosed = true, IsFilled = true };
        fig.Segments.Add(new LineSegment { Point = new Point(rx - cr, -ry) });
        fig.Segments.Add(new ArcSegment { Point = new Point(rx, -ry + cr), Size = new Size(cr, cr), SweepDirection = SweepDirection.Clockwise });
        fig.Segments.Add(new LineSegment { Point = new Point(rx, ry - cr) });
        fig.Segments.Add(new ArcSegment { Point = new Point(rx - cr, ry), Size = new Size(cr, cr), SweepDirection = SweepDirection.Clockwise });
        fig.Segments.Add(new LineSegment { Point = new Point(-rx + cr, ry) });
        fig.Segments.Add(new ArcSegment { Point = new Point(-rx, ry - cr), Size = new Size(cr, cr), SweepDirection = SweepDirection.Clockwise });
        fig.Segments.Add(new LineSegment { Point = new Point(-rx, -ry + cr) });
        fig.Segments.Add(new ArcSegment { Point = new Point(-rx + cr, -ry), Size = new Size(cr, cr), SweepDirection = SweepDirection.Clockwise });
        return new PathGeometry { Figures = [fig] };
    }

    private static PathGeometry BuildPolygonGeometry(IReadOnlyList<Point> points, bool closed)
    {
        var poly = new PolyLineSegment();
        var pts = poly.Points;
        for (int i = 1; i < points.Count; i++)
        {
            pts.Add(points[i]);
        }
        var fig = new PathFigure { StartPoint = points[0], IsClosed = closed, IsFilled = false };
        fig.Segments.Add(poly);
        return new PathGeometry { Figures = [fig] };
    }

    private static (float Width, float Aspect) ComputeTipScale(InkBrushProfile profile, InkBrushFamily brush, float pressure, float tiltX, float tiltY)
    {
        float p = Math.Clamp(pressure, 0.001f, 1f);
        float width = profile.IsPressureSizeEnabled
            ? profile.SizePressureMin + (1f - profile.SizePressureMin) * MathF.Pow(p, profile.SizePressureCurve)
            : 1f;
        float aspect = profile.Roundness;
        if (profile.TipShape == InkBrushTipShape.Bristle && profile.IsPressureSizeEnabled)
        {
            aspect *= 0.76f + 0.24f * MathF.Sqrt(p);
        }
        if (profile.IsTiltEnabled && (brush == InkBrushFamily.Pencil || profile.TipShape == InkBrushTipShape.Grain))
        {
            float amount = MathF.Min(1f, float.Hypot(tiltX, tiltY));
            width *= 1f + 1.45f * amount;
            aspect *= 1f - 0.65f * amount;
        }
        return (width, Math.Clamp(aspect, 0.10f, 1.0f));
    }

    internal static float? ComputeTiltDirection(InkBrushProfile profile, InkBrushFamily brush, float tiltX, float tiltY)
    {
        if (!profile.IsFollowDirection && !profile.IsTiltEnabled) return null;
        float min = (brush == InkBrushFamily.Pencil || profile.TipShape == InkBrushTipShape.Grain) ? 0.08f : 0.18f;
        return float.Hypot(tiltX, tiltY) > min ? MathF.Atan2(tiltY, tiltX) : null;
    }
}
