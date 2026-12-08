using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.Interactions;
using Windows.Foundation;

namespace InkStone.App.Native;

/// <summary>Receives continuous Precision Touchpad pan and pinch from the canvas's compositor visual.</summary>
internal sealed partial class CompositionTouchpad : IInteractionTrackerOwner, IDisposable
{
    private readonly InteractionTracker _tracker;
    private readonly VisualInteractionSource _source;
    private readonly Action<Point, Point, double, double> _apply;
    private Vector3 _position;
    private float _scale = 1;
    private bool _disposed;
    private bool _interacting;
    private bool _inertia;
    private bool _pendingRecenter;
    private bool _rawOverrideActive;
    private bool _suppressedInteraction;
    private long _rawOverrideEndedTick;
    private const long RawOverrideGraceMs = 250;

    internal CompositionTouchpad(Visual canvas, Action<Point, Point, double, double> apply)
    {
        _apply = apply;
        _tracker = InteractionTracker.CreateWithOwner(canvas.Compositor, this);
        _tracker.MinPosition = new Vector3(-1e8f);
        _tracker.MaxPosition = new Vector3(1e8f);
        _tracker.MinScale = 0.0001f;
        _tracker.MaxScale = 10000f;
        _source = VisualInteractionSource.Create(canvas);
        _source.ManipulationRedirectionMode = VisualInteractionSourceRedirectionMode.CapableTouchpadOnly;
        _source.PositionXSourceMode = _source.PositionYSourceMode = InteractionSourceMode.EnabledWithInertia;
        _source.ScaleSourceMode = InteractionSourceMode.EnabledWithoutInertia;
        _source.IsPositionXRailsEnabled = _source.IsPositionYRailsEnabled = false;
        _tracker.InteractionSources.Add(_source);
    }

    private bool IsRawSuppressed()
    {
        if (_rawOverrideActive || _suppressedInteraction) return true;
        if (_rawOverrideEndedTick == 0) return false;
        if (Environment.TickCount64 - _rawOverrideEndedTick <= RawOverrideGraceMs) return true;
        _rawOverrideEndedTick = 0;
        return false;
    }

    internal void BeginRawOverride()
    {
        _rawOverrideActive = true;
        _suppressedInteraction = true;
        _rawOverrideEndedTick = 0;
        StopInertia();
    }

    internal void EndRawOverride()
    {
        if (!_rawOverrideActive) return;
        _rawOverrideActive = false;
        _rawOverrideEndedTick = Environment.TickCount64;
        if (_inertia) StopInertia();
        else if (!_interacting) _suppressedInteraction = false;
    }

    public void ValuesChanged(InteractionTracker sender, InteractionTrackerValuesChangedArgs args)
    {
        double ratio = args.Scale / _scale;
        if (!_disposed && args.RequestId == 0 && !IsRawSuppressed())
        {
            // Tracker position is the viewport's origin in scaled content coordinates. This
            // difference includes the compositor's cursor-centered pinch and two-axis motion.
            _apply(default, new Point(_position.X * ratio - args.Position.X,
                _position.Y * ratio - args.Position.Y), ratio, 0);
        }
        _position = args.Position;
        _scale = args.Scale;
    }

    public void IdleStateEntered(InteractionTracker sender, InteractionTrackerIdleStateEnteredArgs args)
    {
        _interacting = false;
        _inertia = false;
        _suppressedInteraction = _rawOverrideActive;
        bool recenter = args.RequestId == 0 || _pendingRecenter;
        _pendingRecenter = false;
        if (_disposed || !recenter) return;
        if (_scale != 1) sender.TryUpdateScale(1, Vector3.Zero);
        if (_position != Vector3.Zero) sender.TryUpdatePosition(Vector3.Zero);
    }

    public void InteractingStateEntered(InteractionTracker sender, InteractionTrackerInteractingStateEnteredArgs args)
    {
        _interacting = true;
        _inertia = false;
        if (IsRawSuppressed()) _suppressedInteraction = true;
    }

    public void InertiaStateEntered(InteractionTracker sender, InteractionTrackerInertiaStateEnteredArgs args)
    {
        _interacting = false;
        _inertia = true;
        if (IsRawSuppressed())
        {
            _suppressedInteraction = true;
            StopInertia();
        }
    }

    internal void StopInertia()
    {
        if (_inertia && !_disposed)
        {
            _pendingRecenter = true;
            _tracker.TryUpdatePosition(_tracker.Position);
        }
    }
    public void CustomAnimationStateEntered(InteractionTracker sender, InteractionTrackerCustomAnimationStateEnteredArgs args) { }
    public void RequestIgnored(InteractionTracker sender, InteractionTrackerRequestIgnoredArgs args) { }

    public void Dispose()
    {
        _disposed = true;
        _tracker.InteractionSources.Remove(_source);
        _source.Dispose();
        _tracker.Dispose();
    }
}
