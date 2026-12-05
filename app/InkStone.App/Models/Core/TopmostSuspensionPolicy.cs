using System;
using System.Collections.Generic;
using System.Threading;

namespace InkStone.App.Models;

/// <summary>
/// Pure, ref-counted coordinator that temporarily suspends <c>IsAlwaysOnTop</c> across
/// registered topmost-capable windows while a modal OS file picker or dialog is open (Issue #29).
/// <para>
/// Callers MUST supply <c>isPinned</c> as the window's logical user-pin preference (e.g.
/// <c>PinButton.IsChecked == true</c>), NOT the live OS topmost flag, so windows that remain
/// pinned when the scope exits are restored cleanly while windows unpinned during the scope
/// stay unpinned.
/// </para>
/// </summary>
public sealed class TopmostSuspensionCoordinator<TKey> where TKey : notnull
{
    private sealed record Registration(Func<bool> IsPinned, Action<bool> SetTopmost);

    private readonly object _sync = new();
    private readonly Dictionary<TKey, Registration> _registrations = [];
    private readonly HashSet<TKey> _suspendedKeys = [];
    private int _suspensionDepth;

    public int SuspensionDepth
    {
        get
        {
            lock (_sync) return _suspensionDepth;
        }
    }

    public bool IsSuspended => SuspensionDepth > 0;

    public int RegisteredCount
    {
        get
        {
            lock (_sync) return _registrations.Count;
        }
    }

    /// <summary>
    /// Registers a topmost-capable window. If a suspension scope is already active and the
    /// window reports <paramref name="isPinned"/> as <see langword="true"/>, it is immediately
    /// lowered for the remainder of the active scope.
    /// </summary>
    public void Register(TKey key, Func<bool> isPinned, Action<bool> setTopmost)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(isPinned);
        ArgumentNullException.ThrowIfNull(setTopmost);

        bool suspendImmediately = false;
        lock (_sync)
        {
            _registrations[key] = new Registration(isPinned, setTopmost);
            if (_suspensionDepth > 0)
            {
                bool pinned = SafeInvoke(isPinned, fallback: false);
                if (pinned)
                {
                    _suspendedKeys.Add(key);
                    suspendImmediately = true;
                }
            }
        }

        if (suspendImmediately)
        {
            SafeInvoke(() => setTopmost(false));
        }
    }

    public void ApplyPinPreference(TKey key)
    {
        Registration? registration;
        lock (_sync)
        {
            if (!_registrations.TryGetValue(key, out registration)) return;
            if (_suspensionDepth > 0)
            {
                _suspendedKeys.Add(key);
                return;
            }
        }
        SafeInvoke(() => registration.SetTopmost(registration.IsPinned()));
    }

    /// <summary>
    /// Unregisters a window (typically on window close). Any pending restore for
    /// <paramref name="key"/> is cancelled automatically.
    /// </summary>
    public bool Unregister(TKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_sync)
        {
            _suspendedKeys.Remove(key);
            return _registrations.Remove(key);
        }
    }

    /// <summary>
    /// Enters a ref-counted suspension scope. On depth 0 -&gt; 1, snapshots all currently pinned
    /// registrations and calls <c>setTopmost(false)</c>. Nested calls increment depth without
    /// redundant calls. Disposing the outermost scope (depth 1 -&gt; 0) calls <c>setTopmost(true)</c>
    /// ONLY for keys that are still registered AND still report <c>isPinned() == true</c>.
    /// </summary>
    public IDisposable Suspend()
    {
        List<Action<bool>>? toSuspend = null;

        lock (_sync)
        {
            _suspensionDepth++;
            if (_suspensionDepth == 1)
            {
                _suspendedKeys.Clear();
                foreach (var (key, reg) in _registrations)
                {
                    if (SafeInvoke(reg.IsPinned, fallback: false))
                    {
                        _suspendedKeys.Add(key);
                        toSuspend ??= [];
                        toSuspend.Add(reg.SetTopmost);
                    }
                }
            }
        }

        if (toSuspend != null)
        {
            foreach (var setTopmost in toSuspend)
            {
                SafeInvoke(() => setTopmost(false));
            }
        }

        return new SuspensionScope(this);
    }

    private void ReleaseOne()
    {
        List<Action<bool>>? toRestore = null;

        lock (_sync)
        {
            if (_suspensionDepth <= 0)
                return;

            _suspensionDepth--;
            if (_suspensionDepth == 0)
            {
                foreach (var key in _suspendedKeys)
                {
                    if (_registrations.TryGetValue(key, out var reg) &&
                        SafeInvoke(reg.IsPinned, fallback: false))
                    {
                        toRestore ??= [];
                        toRestore.Add(reg.SetTopmost);
                    }
                }
                _suspendedKeys.Clear();
            }
        }

        if (toRestore != null)
        {
            foreach (var setTopmost in toRestore)
            {
                SafeInvoke(() => setTopmost(true));
            }
        }
    }

    private static bool SafeInvoke(Func<bool> func, bool fallback)
    {
        try
        {
            return func();
        }
        catch
        {
            return fallback;
        }
    }

    private static void SafeInvoke(Action action)
    {
        try
        {
            action();
        }
        catch
        {
            // A window may close or dispose between snapshot and presenter update.
        }
    }

    private sealed class SuspensionScope : IDisposable
    {
        private TopmostSuspensionCoordinator<TKey>? _owner;

        public SuspensionScope(TopmostSuspensionCoordinator<TKey> owner) => _owner = owner;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.ReleaseOne();
        }
    }
}
