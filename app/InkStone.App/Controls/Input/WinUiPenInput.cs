using System.Diagnostics;
using InkStone.App.Native;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace InkStone.App.Controls.Input;

internal sealed class WinUiPenInput
{
    private readonly Action<WinUiPenInput, int, PenEvent, CanvasPointerEvent> _deliver;
    private readonly Action<WinUiPenInput> _connectionFailed;
    private int _epoch;
    private readonly object _queueLock = new();
    private List<(int Epoch, PenEvent Kind, CanvasPointerEvent Packet)> _pending = new(16);
    private List<(int Epoch, PenEvent Kind, CanvasPointerEvent Packet)> _drainScratch = new(16);
    private bool _drainQueued;
    private bool _draining;
    private readonly DispatcherQueueHandler _drainHandler;

    internal void Invalidate()
    {
        Interlocked.Increment(ref _epoch);
        lock (_queueLock) _pending.Clear();
    }

    internal bool IsCurrent(int epoch) => epoch == Volatile.Read(ref _epoch);
    private readonly SwapChainPanel _panel;
    private readonly DispatcherQueue _uiQueue;
    private readonly DispatcherQueueController _thread;
    // Only the dedicated dispatcher accesses these WinRT objects.
    private InputPointerSource? _source;
    private InputCursor? _defaultCursor;
    private InputCursor? _transparentCursor;

    internal WinUiPenInput(SwapChainPanel panel, DispatcherQueue uiQueue,
        Action<WinUiPenInput, int, PenEvent, CanvasPointerEvent> deliver, Action<WinUiPenInput> connectionFailed)
    {
        _deliver = deliver;
        _connectionFailed = connectionFailed;
        _panel = panel;
        _uiQueue = uiQueue;
        _drainHandler = Drain;
        _thread = DispatcherQueueController.CreateOnDedicatedThread();
        _thread.DispatcherQueue.TryEnqueue(Connect);
    }

    private void Connect()
    {
        try
        {
            _source = _panel.CreateCoreIndependentInputSource(InputPointerSourceDeviceKinds.Pen);
            _defaultCursor = _source.Cursor;
            _source.PointerEntered += Entered;
            _source.PointerPressed += Pressed;
            _source.PointerMoved += Moved;
            _source.PointerReleased += Released;
            _source.PointerExited += Exited;
            _source.PointerCaptureLost += Canceled;
            _source.PointerRoutedAway += Canceled;
            _source.PointerRoutedReleased += Canceled;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[InkStone] Using routed pen input: {ex}");
            _uiQueue.TryEnqueue(() => _connectionFailed(this));
        }
    }

    private void Entered(InputPointerSource _, PointerEventArgs e) => Forward(PenEvent.Entered, e);
    private void Pressed(InputPointerSource _, PointerEventArgs e) => Forward(PenEvent.Pressed, e);
    private void Moved(InputPointerSource _, PointerEventArgs e) => Forward(PenEvent.Moved, e);
    private void Released(InputPointerSource _, PointerEventArgs e) => Forward(PenEvent.Released, e);
    private void Exited(InputPointerSource _, PointerEventArgs e) => Forward(PenEvent.Exited, e);
    private void Canceled(InputPointerSource _, PointerEventArgs e) => Forward(PenEvent.Canceled, e);

    private void Forward(PenEvent kind, PointerEventArgs e)
    {
        int epoch = Volatile.Read(ref _epoch);
        if (e.CurrentPoint is not { } current) return;
        var point = CanvasPoint.Read(current);
        if (point.IsCanceled) kind = PenEvent.Canceled;
        // Snapshot coalesced history while the input message is current.
        bool sample = kind is PenEvent.Pressed or PenEvent.Released ||
            (kind == PenEvent.Moved && point.IsInContact);
        CanvasPoint[] history = [];
        if (sample)
        {
            var raw = e.GetIntermediatePoints();
            int count = raw.Count;
            if (count > 0)
            {
                history = new CanvasPoint[count];
                for (int i = 0; i < count; i++) history[i] = CanvasPoint.Read(raw[i]);
            }
        }
        var packet = new CanvasPointerEvent(point, e.KeyModifiers, history);
        bool schedule = false;
        lock (_queueLock)
        {
            // Coalesce consecutive non-contact hover moves so hover traffic cannot flood the UI queue.
            if (kind == PenEvent.Moved && !point.IsInContact && _pending.Count > 0)
            {
                var last = _pending[^1];
                if (last.Epoch == epoch && last.Kind == PenEvent.Moved &&
                    !last.Packet.Current.IsInContact && last.Packet.Current.PointerId == point.PointerId)
                {
                    _pending[^1] = (epoch, kind, packet);
                }
                else
                {
                    _pending.Add((epoch, kind, packet));
                }
            }
            else
            {
                _pending.Add((epoch, kind, packet));
            }
            if (!_drainQueued)
            {
                _drainQueued = true;
                schedule = true;
            }
        }
        if (schedule && !_uiQueue.TryEnqueue(_drainHandler))
        {
            lock (_queueLock) _drainQueued = false;
        }
        e.Handled = true;
    }

    private void Drain()
    {
        List<(int Epoch, PenEvent Kind, CanvasPointerEvent Packet)> batch;
        bool usingScratch = false;
        lock (_queueLock)
        {
            _drainQueued = false;
            if (_pending.Count == 0) return;
            if (!_draining)
            {
                (_pending, _drainScratch) = (_drainScratch, _pending);
                batch = _drainScratch;
                usingScratch = true;
            }
            else
            {
                batch = [.. _pending];
                _pending.Clear();
            }
        }
        bool prevDraining = _draining;
        _draining = true;
        try
        {
            foreach (var (epoch, kind, packet) in batch)
            {
                if (IsCurrent(epoch))
                {
                    _deliver(this, epoch, kind, packet);
                }
            }
        }
        finally
        {
            if (usingScratch) batch.Clear();
            _draining = prevDraining;
        }
    }

    public void SetCursorSuppressed(bool suppressed) => _thread.DispatcherQueue.TryEnqueue(() =>
    {
        if (_source != null)
            _source.Cursor = suppressed ? (_transparentCursor ??= TransparentCursor.TryCreate()) : _defaultCursor;
    });

    public Task StopAsync()
    {
        _thread.DispatcherQueue.TryEnqueue(() =>
        {
            if (_source == null) return;
            try
            {
                _source.PointerEntered -= Entered;
                _source.PointerPressed -= Pressed;
                _source.PointerMoved -= Moved;
                _source.PointerReleased -= Released;
                _source.PointerExited -= Exited;
                _source.PointerCaptureLost -= Canceled;
                _source.PointerRoutedAway -= Canceled;
                _source.PointerRoutedReleased -= Canceled;
            }
            catch (Exception ex) { Debug.WriteLine($"[InkStone] Pen source already disconnected: {ex}"); }
            finally
            {
                _source = null;
                try { _panel.CreateCoreIndependentInputSource(InputPointerSourceDeviceKinds.None); }
                catch (Exception ex) { Debug.WriteLine($"[InkStone] Detached pen source: {ex}"); }
            }
        });
        return _thread.ShutdownQueueAsync().AsTask();
    }
}
