using System.Runtime.InteropServices;
using InkStone.App.Models.Core;
using Windows.Foundation;
using static InkStone.App.Native.SwapChainPanelInterop;

namespace InkStone.App.Native;

/// <summary>
/// Drives unconstrained simultaneous Precision Touchpad pan, zoom, and rotation from raw HID contacts,
/// anchored at the canvas cursor rather than the viewport center or Windows' modal pan/pinch lock.
/// </summary>
internal sealed class TouchpadGesture : IDisposable
{
    private const uint SpiGetTouchpadParameters = 0x00AE;
    private const uint TouchpadParametersVersion1 = 1;
    private const uint ScrollDirectionReversedBit = 1u << 9;

    private readonly nint _window;
    private readonly Func<Point, Point?> _canvasAnchor;
    private readonly Func<nint, bool> _isNativeCanvas;
    private readonly Action<Point, Point, double, double> _apply;
    private readonly TouchpadGestureCore _core;
    private readonly IDisposable? _input;

    internal TouchpadGesture(
        nint window,
        Func<Point, Point?> canvasAnchor,
        Action<Point, Point, double, double> apply,
        Func<nint, bool> isNativeCanvas,
        Action<bool>? onCanvasTrackingChanged = null)
    {
        _window = window;
        _canvasAnchor = canvasAnchor;
        _isNativeCanvas = isNativeCanvas;
        _apply = apply;
        _core = new TouchpadGestureCore(onCanvasTrackingChanged);
        _input = HidTouchpad.TryAttach(window, OnContacts);
    }

    private (double X, double Y)? InitialAnchor()
    {
        if (GetForegroundWindow() != _window || !GetCursorPos(out var point)) return null;
        // A floating inspector or a window covering the canvas owns its own gestures.
        nint target = GetAncestor(WindowFromPoint(point), 2 /* GA_ROOT */);
        if ((target != _window && !_isNativeCanvas(target)) ||
            !ScreenToClient(_window, ref point)) return null;
        return _canvasAnchor(new Point(point.X, point.Y)) is { } anchor ? (anchor.X, anchor.Y) : null;
    }

    private static bool ReadScrollDirectionReversed()
    {
        var parameters = new TouchpadParametersV1 { VersionNumber = TouchpadParametersVersion1 };
        if (!SystemParametersInfoW(
            SpiGetTouchpadParameters,
            (uint)Marshal.SizeOf<TouchpadParametersV1>(),
            ref parameters,
            0))
        {
            return false;
        }
        return (parameters.Flags2 & ScrollDirectionReversedBit) != 0;
    }

    internal void OnContacts(nint device, int count, HidTouchpadContact a, HidTouchpadContact b)
    {
        if (_core.ProcessContacts(
            device,
            count,
            new TouchpadFinger(a.Id, a.X, a.Y),
            new TouchpadFinger(b.Id, b.X, b.Y),
            InitialAnchor,
            ReadScrollDirectionReversed,
            out var delta))
        {
            _apply(
                new Point(delta.AnchorX, delta.AnchorY),
                new Point(delta.AnchorX + delta.PanX, delta.AnchorY + delta.PanY),
                delta.Scale,
                delta.Rotation);
        }
    }

    internal void Reset() => _core.Reset();

    public void Dispose()
    {
        _input?.Dispose();
        _core.Reset();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TouchpadParametersV1
    {
        internal uint VersionNumber;
        internal uint MaxSupportedContacts;
        internal uint LegacyTouchpadFeatures;
        internal uint Flags1;
        internal uint Flags2;
        internal uint SensitivityLevel;
        internal uint CursorSpeed;
        internal uint FeedbackIntensity;
        internal uint ClickForceSensitivity;
        internal uint RightClickZoneWidth;
        internal uint RightClickZoneHeight;
    }

    [DllImport("user32")] private static extern nint WindowFromPoint(PointInt32Native point);
    [DllImport("user32")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern bool ScreenToClient(nint window, ref PointInt32Native point);
    [DllImport("user32", ExactSpelling = true)]
    private static extern bool SystemParametersInfoW(uint action, uint param, ref TouchpadParametersV1 data, uint winIni);
}
