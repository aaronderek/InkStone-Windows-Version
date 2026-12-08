using System;

namespace InkStone.App.Models.Core;

/// <summary>Physical Precision Touchpad contact in himetric units (100 himetric = 1 mm).</summary>
internal readonly record struct TouchpadFinger(uint Id, double X, double Y);

/// <summary>Simultaneous cursor-anchored pan, zoom, and rotation delta from two touchpad contacts.</summary>
internal readonly record struct TouchpadGestureDelta(
    double AnchorX,
    double AnchorY,
    double PanX,
    double PanY,
    double Scale,
    double Rotation);

/// <summary>
/// Pure WinUI-free 2-finger Precision Touchpad kinematics engine.
/// Produces unconstrained, simultaneous pan, zoom, and rotation directly from raw physical contacts
/// with no mode locking, axis rails, or rotation-vs-pan/zoom exclusion.
/// </summary>
internal sealed class TouchpadGestureCore
{
    /// <summary>2 mm minimum finger span for computing scale and angle without degenerate axis noise.</summary>
    internal const double MinPairDistanceHimetric = 200.0;

    /// <summary>Canvas pan gain in DIPs per himetric (0.125 DIP / 0.01 mm = 12.5 DIPs / mm).</summary>
    internal const double PanDipsPerHimetric = 0.125;

    private readonly Action<bool>? _onCanvasTrackingChanged;
    private nint _device;
    private uint _first;
    private uint _second;
    private (double X, double Y)? _anchor;
    private bool _scrollDirectionReversed;
    private double _lastMidX;
    private double _lastMidY;
    private double _lastDx;
    private double _lastDy;
    private double _lastDist;
    private bool _hasPairAxis;
    private bool _tracking;
    private bool _ignorePair;

    internal TouchpadGestureCore(Action<bool>? onCanvasTrackingChanged = null)
    {
        _onCanvasTrackingChanged = onCanvasTrackingChanged;
    }

    internal bool IsTrackingCanvasGesture => _tracking && _anchor.HasValue;

    internal bool ProcessContacts(
        nint device,
        int count,
        TouchpadFinger a,
        TouchpadFinger b,
        Func<(double X, double Y)?> resolveAnchor,
        Func<bool> isScrollDirectionReversed,
        out TouchpadGestureDelta delta)
    {
        delta = default;
        if (count != 2)
        {
            if (!_tracking || device == _device)
            {
                Reset();
                _device = device;
                _ignorePair = count > 2;
            }
            return false;
        }

        if (_ignorePair && device == _device) return false;
        if (a.Id > b.Id) (a, b) = (b, a);

        double midX = (a.X + b.X) * 0.5;
        double midY = (a.Y + b.Y) * 0.5;
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double dist = double.Hypot(dx, dy);

        if (!_tracking || device != _device || a.Id != _first || b.Id != _second)
        {
            bool wasActive = IsTrackingCanvasGesture;
            _tracking = true;
            _device = device;
            _first = a.Id;
            _second = b.Id;
            _anchor = resolveAnchor();
            _scrollDirectionReversed = _anchor.HasValue && isScrollDirectionReversed();
            _lastMidX = midX;
            _lastMidY = midY;
            _hasPairAxis = dist >= MinPairDistanceHimetric;
            if (_hasPairAxis)
            {
                _lastDx = dx;
                _lastDy = dy;
                _lastDist = dist;
            }
            bool isActive = IsTrackingCanvasGesture;
            if (isActive != wasActive) _onCanvasTrackingChanged?.Invoke(isActive);
            return false;
        }

        if (_anchor is not { } anchor) return false;

        double direction = _scrollDirectionReversed ? -1.0 : 1.0;
        double panX = (midX - _lastMidX) * PanDipsPerHimetric * direction;
        double panY = (midY - _lastMidY) * PanDipsPerHimetric * direction;
        _lastMidX = midX;
        _lastMidY = midY;

        double scale = 1.0;
        double rotation = 0.0;
        if (dist >= MinPairDistanceHimetric)
        {
            if (_hasPairAxis && _lastDist >= MinPairDistanceHimetric)
            {
                scale = dist / _lastDist;
                rotation = Math.Atan2(_lastDx * dy - _lastDy * dx, _lastDx * dx + _lastDy * dy);
            }
            _hasPairAxis = true;
            _lastDx = dx;
            _lastDy = dy;
            _lastDist = dist;
        }
        else
        {
            _hasPairAxis = false;
        }

        if (panX == 0.0 && panY == 0.0 && scale == 1.0 && rotation == 0.0)
            return false;

        delta = new TouchpadGestureDelta(anchor.X, anchor.Y, panX, panY, scale, rotation);
        return true;
    }

    internal void Reset()
    {
        bool wasActive = IsTrackingCanvasGesture;
        _tracking = false;
        _hasPairAxis = false;
        _ignorePair = false;
        _anchor = null;
        _scrollDirectionReversed = false;
        if (wasActive) _onCanvasTrackingChanged?.Invoke(false);
    }
}
