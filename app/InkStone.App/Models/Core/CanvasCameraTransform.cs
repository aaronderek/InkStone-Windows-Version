using System;

namespace InkStone.App.Models.Core;

internal readonly record struct CanvasCameraState(
    double OffsetX,
    double OffsetY,
    double Zoom,
    double Rotation,
    bool FlippedH,
    bool FlippedV);

/// <summary>
/// Pure WinUI-free camera coordinate transform and gesture kinematics for CanvasControl.
/// Shared by touchscreen gestures, touchpad gestures, and keyboard/pen R-drag rotation.
/// </summary>
internal static class CanvasCameraTransform
{
    internal const double MinZoom = 0.0125;
    internal const double MaxZoom = 32.0;

    internal static double ScreenRotation(CanvasCameraState state) =>
        (state.FlippedH != state.FlippedV) ? -state.Rotation : state.Rotation;

    internal static double NormalizeAngle(double radians)
    {
        double r = radians % (2.0 * Math.PI);
        if (r <= -Math.PI) r += 2.0 * Math.PI;
        if (r > Math.PI) r -= 2.0 * Math.PI;
        return Math.Abs(r) < 1e-6 ? 0.0 : r;
    }

    internal static (double X, double Y) DocToView(CanvasCameraState state, double docX, double docY)
    {
        double sx = state.FlippedH ? -1.0 : 1.0;
        double sy = state.FlippedV ? -1.0 : 1.0;
        double c = Math.Cos(state.Rotation) * state.Zoom;
        double s = Math.Sin(state.Rotation) * state.Zoom;
        double a = sx * c, b = sy * s, cc = -sx * s, d = sy * c;
        return (a * docX + cc * docY + state.OffsetX, b * docX + d * docY + state.OffsetY);
    }

    internal static (double X, double Y) ViewToDoc(CanvasCameraState state, double viewX, double viewY)
    {
        double sx = state.FlippedH ? -1.0 : 1.0;
        double sy = state.FlippedV ? -1.0 : 1.0;
        double c = Math.Cos(state.Rotation) * state.Zoom;
        double s = Math.Sin(state.Rotation) * state.Zoom;
        double a = sx * c, b = sy * s, cc = -sx * s, d = sy * c;
        double det = a * d - b * cc;
        if (Math.Abs(det) < 1e-10) return (0.0, 0.0);
        double dx = viewX - state.OffsetX;
        double dy = viewY - state.OffsetY;
        return ((d * dx - cc * dy) / det, (-b * dx + a * dy) / det);
    }

    internal static CanvasCameraState Reanchor(
        CanvasCameraState state,
        double docX,
        double docY,
        double viewAnchorX,
        double viewAnchorY)
    {
        double sx = state.FlippedH ? -1.0 : 1.0;
        double sy = state.FlippedV ? -1.0 : 1.0;
        double c = Math.Cos(state.Rotation) * state.Zoom;
        double s = Math.Sin(state.Rotation) * state.Zoom;
        double mx = sx * c * docX - sx * s * docY;
        double my = sy * s * docX + sy * c * docY;
        return state with { OffsetX = viewAnchorX - mx, OffsetY = viewAnchorY - my };
    }

    internal static CanvasCameraState SetScreenRotation(
        CanvasCameraState state,
        double screenRadians,
        double anchorX,
        double anchorY)
    {
        var (docX, docY) = ViewToDoc(state, anchorX, anchorY);
        double nextRotation = NormalizeAngle((state.FlippedH != state.FlippedV) ? -screenRadians : screenRadians);
        return Reanchor(state with { Rotation = nextRotation }, docX, docY, anchorX, anchorY);
    }

    internal static CanvasCameraState RotateBy(
        CanvasCameraState state,
        double deltaScreenRadians,
        double anchorX,
        double anchorY) =>
        SetScreenRotation(state, ScreenRotation(state) + deltaScreenRadians, anchorX, anchorY);

    /// <summary>
    /// Applies simultaneous unconstrained pan, zoom, and rotation anchored directly to the gesture points.
    /// The document point at (beforeX, beforeY) lands at (afterX, afterY) while scaling and rotating around it.
    /// </summary>
    internal static CanvasCameraState ApplyGesture(
        CanvasCameraState state,
        double beforeX,
        double beforeY,
        double afterX,
        double afterY,
        double scale,
        double screenRotation)
    {
        if (!double.IsFinite(beforeX) || !double.IsFinite(beforeY) ||
            !double.IsFinite(afterX) || !double.IsFinite(afterY))
            return state;

        if (!double.IsFinite(scale) || scale <= 0.0) scale = 1.0;
        if (!double.IsFinite(screenRotation)) screenRotation = 0.0;
        if (beforeX == afterX && beforeY == afterY && scale == 1.0 && screenRotation == 0.0)
            return state;

        var (docX, docY) = ViewToDoc(state, beforeX, beforeY);
        double nextZoom = Math.Clamp(state.Zoom * scale, MinZoom, MaxZoom);
        double signedDelta = (state.FlippedH != state.FlippedV) ? -screenRotation : screenRotation;
        double nextRotation = NormalizeAngle(state.Rotation + signedDelta);
        return Reanchor(state with { Zoom = nextZoom, Rotation = nextRotation }, docX, docY, afterX, afterY);
    }
}
