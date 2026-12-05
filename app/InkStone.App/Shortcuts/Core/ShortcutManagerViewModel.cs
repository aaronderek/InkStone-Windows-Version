using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace InkStone.App.Shortcuts;

public enum ShortcutFilterKind
{
    All = 0,
    Customized = 1,
    Conflicts = 2,
    Category = 3,
}

public readonly record struct ShortcutFilter(ShortcutFilterKind Kind, ShortcutCategory? Category = null)
{
    public static readonly ShortcutFilter All = new(ShortcutFilterKind.All);
    public static readonly ShortcutFilter Customized = new(ShortcutFilterKind.Customized);
    public static readonly ShortcutFilter Conflicts = new(ShortcutFilterKind.Conflicts);
    public static ShortcutFilter ForCategory(ShortcutCategory category) => new(ShortcutFilterKind.Category, category);

    public string WireKey => Kind switch
    {
        ShortcutFilterKind.All => "all",
        ShortcutFilterKind.Customized => "customized",
        ShortcutFilterKind.Conflicts => "conflicts",
        ShortcutFilterKind.Category => $"category:{(Category ?? ShortcutCategory.Tools).WireId()}",
        _ => "all",
    };

    public static ShortcutFilter Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return All;
        if (string.Equals(raw, "all", StringComparison.Ordinal)) return All;
        if (string.Equals(raw, "customized", StringComparison.Ordinal)) return Customized;
        if (string.Equals(raw, "conflicts", StringComparison.Ordinal)) return Conflicts;
        const string prefix = "category:";
        if (raw.StartsWith(prefix, StringComparison.Ordinal) &&
            ShortcutActionMetadata.TryParseCategoryWireId(raw[prefix.Length..], out var cat))
        {
            return ForCategory(cat);
        }
        return All;
    }
}

public enum InlineFeedbackKind
{
    None = 0,
    Conflict = 1,
    Rejected = 2,
}

public sealed record RecordingCommitEvent(
    ShortcutAction Action,
    bool Cancelled,
    bool Cleared,
    ShortcutBinding? Binding);

/// <summary>
/// Persists Shortcut Manager UI state (such as LastFilter) cleanly outside exported shortcut configs.
/// </summary>
public sealed class ShortcutUiPreferencesStore
{
    private sealed class UiPrefsDto
    {
        public string? LastFilter { get; set; }
    }

    public static string DefaultPath
    {
        get
        {
            string? local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrEmpty(local)) local = Environment.GetEnvironmentVariable("APPDATA");
            if (string.IsNullOrEmpty(local)) local = Path.GetTempPath();
            return Path.GetFullPath(Path.Combine(local, "InkStone", "shortcuts-ui.v1.json"));
        }
    }

    private readonly string? _path;
    private string _lastFilter = "all";

    public ShortcutUiPreferencesStore(string? path = null, bool inMemoryOnly = false)
    {
        _path = inMemoryOnly ? null : (path ?? DefaultPath);
        if (!string.IsNullOrEmpty(_path) && File.Exists(_path))
        {
            try
            {
                var dto = JsonSerializer.Deserialize<UiPrefsDto>(File.ReadAllText(_path));
                if (!string.IsNullOrWhiteSpace(dto?.LastFilter))
                    _lastFilter = dto.LastFilter;
            }
            catch
            {
                _lastFilter = "all";
            }
        }
    }

    public string LastFilter
    {
        get => _lastFilter;
        set
        {
            string normalized = string.IsNullOrWhiteSpace(value) ? "all" : value;
            if (string.Equals(_lastFilter, normalized, StringComparison.Ordinal)) return;
            _lastFilter = normalized;
            Save();
        }
    }

    private void Save()
    {
        if (string.IsNullOrEmpty(_path)) return;
        try
        {
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(new UiPrefsDto { LastFilter = _lastFilter });
            string temp = $"{_path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, _path, overwrite: true);
        }
        catch
        {
            // Non-fatal preference write failure.
        }
    }
}

/// <summary>
/// Window-wide singleton recording coordinator ensuring at most ONE action records at a time,
/// handling Peak-Modifier gesture commit, right/middle mouse button capture inside capsule,
/// and 100% idempotent StopRecording() teardown (Audit #33-1 / C12).
/// </summary>
public sealed class ShortcutRecordingCoordinator
{
    private readonly AltGrFilter _altGrFilter = new();
    private ShortcutAction? _recordingAction;
    private WinModifiers _peakModifiers;
    private WinModifiers _currentModifiers;
    private WinScanKey? _heldGestureKey;

    public bool IsRecording => _recordingAction.HasValue;
    public ShortcutAction? RecordingAction => _recordingAction;
    public WinModifiers PeakModifiers => _peakModifiers;
    public WinModifiers CurrentModifiers => _currentModifiers;

    /// <summary>1 while a recording hook is active, 0 when completely idle/released.</summary>
    public int ActiveSessionCount => _recordingAction.HasValue ? 1 : 0;

    public string LivePrompt
    {
        get
        {
            if (!_recordingAction.HasValue) return string.Empty;
            var action = _recordingAction.Value;
            if (action.Kind() == ShortcutKind.CanvasGesture)
            {
                string mods = _currentModifiers.StandardOnly().ToDisplayString();
                if (!string.IsNullOrEmpty(mods))
                    return $"{mods} + 松开录入或按键/右键…";
                return "按下修饰键或按键…";
            }
            string keyMods = _currentModifiers.StandardOnly().ToDisplayString();
            return string.IsNullOrEmpty(keyMods) ? "请按下快捷键…" : $"{keyMods} + …";
        }
    }

    public event Action? StateChanged;
    public event Action<RecordingCommitEvent>? Completed;

    public void BeginRecording(ShortcutAction action)
    {
        if (_recordingAction == action) return;
        if (_recordingAction.HasValue)
            StopRecording();

        _recordingAction = action;
        _peakModifiers = WinModifiers.None;
        _currentModifiers = WinModifiers.None;
        _heldGestureKey = null;
        _altGrFilter.Reset();
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Idempotent teardown safe to invoke from Unloaded, container recycle, outside click,
    /// context menu open, Window.Deactivated, and Window.Closed.
    /// </summary>
    public bool StopRecording()
    {
        if (!_recordingAction.HasValue) return false;
        var stopped = _recordingAction.Value;
        _recordingAction = null;
        _peakModifiers = WinModifiers.None;
        _currentModifiers = WinModifiers.None;
        _heldGestureKey = null;
        _altGrFilter.Reset();
        StateChanged?.Invoke();
        Completed?.Invoke(new RecordingCommitEvent(stopped, Cancelled: true, Cleared: false, Binding: null));
        return true;
    }

    public bool HandleKeyDown(
        WinScanKey key,
        uint timestampMs,
        bool layoutHasAltGr,
        bool peekedRightAlt = false,
        WinModifiers? explicitModifiersOverride = null)
    {
        if (!_recordingAction.HasValue) return false;
        var action = _recordingAction.Value;

        if (WinScanCodeMap.IsModifierKey(key))
        {
            _currentModifiers = explicitModifiersOverride ??
                _altGrFilter.ProcessKey(key, isDown: true, timestampMs, layoutHasAltGr, peekedRightAlt);
            if (action.Kind() == ShortcutKind.CanvasGesture)
                _peakModifiers |= _currentModifiers;
            StateChanged?.Invoke();
            return true;
        }

        WinModifiers mods = explicitModifiersOverride ??
            _altGrFilter.ProcessKey(key, isDown: true, timestampMs, layoutHasAltGr, peekedRightAlt);
        _currentModifiers = mods;
        var stdMods = mods.StandardOnly();

        // Bare Esc always cancels recording.
        if (key == WinScanCodeMap.Escape && stdMods == WinModifiers.None && !mods.HasWin())
        {
            StopRecording();
            return true;
        }

        // Bare Backspace or Delete clears the binding.
        if ((key == WinScanCodeMap.Backspace || key == WinScanCodeMap.Delete) &&
            stdMods == WinModifiers.None && !mods.HasWin())
        {
            FinishWith(new RecordingCommitEvent(action, Cancelled: false, Cleared: true, Binding: null));
            return true;
        }

        // Reject Win+* immediately by passing the Win flag through to Store.Validate().
        if (action.Kind() == ShortcutKind.CanvasGesture)
        {
            _heldGestureKey = key;
            var trigger = new CanvasGestureTrigger(key, mods, GestureMouseButton.Left);
            FinishWith(new RecordingCommitEvent(action, Cancelled: false, Cleared: false, Binding: ShortcutBinding.FromGesture(trigger)));
            return true;
        }

        var keyStroke = new WinKeyStroke(key, mods);
        FinishWith(new RecordingCommitEvent(action, Cancelled: false, Cleared: false, Binding: ShortcutBinding.FromKey(keyStroke)));
        return true;
    }

    public bool HandleKeyUp(
        WinScanKey key,
        uint timestampMs,
        bool layoutHasAltGr,
        WinModifiers? explicitModifiersOverride = null)
    {
        if (!_recordingAction.HasValue) return false;
        var action = _recordingAction.Value;

        if (WinScanCodeMap.IsModifierKey(key))
        {
            _currentModifiers = explicitModifiersOverride ??
                _altGrFilter.ProcessKey(key, isDown: false, timestampMs, layoutHasAltGr);

            // Peak-Modifier Commit for CanvasGesture actions: releasing all modifiers without
            // pressing a primary key commits the accumulated modifier-only gesture!
            if (action.Kind() == ShortcutKind.CanvasGesture &&
                _currentModifiers.StandardOnly() == WinModifiers.None &&
                !_currentModifiers.HasWin() &&
                _peakModifiers != WinModifiers.None)
            {
                var trigger = new CanvasGestureTrigger(null, _peakModifiers, GestureMouseButton.Left);
                FinishWith(new RecordingCommitEvent(action, Cancelled: false, Cleared: false, Binding: ShortcutBinding.FromGesture(trigger)));
                return true;
            }

            StateChanged?.Invoke();
            return true;
        }

        if (_heldGestureKey == key) _heldGestureKey = null;
        return true;
    }

    /// <summary>
    /// Captures right-click or middle-click (including stylus barrel button!) inside the
    /// recorder capsule while modifiers or keys are held for a CanvasGesture action.
    /// </summary>
    public bool HandlePointerButtonInCapsule(GestureMouseButton button, WinModifiers? snapshotModifiers = null)
    {
        if (!_recordingAction.HasValue) return false;
        var action = _recordingAction.Value;
        if (action.Kind() != ShortcutKind.CanvasGesture) return false;
        if (button == GestureMouseButton.Left) return false;

        var mods = snapshotModifiers ?? _currentModifiers;
        if (mods.StandardOnly() == WinModifiers.None && !_heldGestureKey.HasValue)
            return false;

        var trigger = new CanvasGestureTrigger(_heldGestureKey, mods, button);
        FinishWith(new RecordingCommitEvent(action, Cancelled: false, Cleared: false, Binding: ShortcutBinding.FromGesture(trigger)));
        return true;
    }

    private void FinishWith(RecordingCommitEvent evt)
    {
        _recordingAction = null;
        _peakModifiers = WinModifiers.None;
        _currentModifiers = WinModifiers.None;
        _heldGestureKey = null;
        _altGrFilter.Reset();
        StateChanged?.Invoke();
        Completed?.Invoke(evt);
    }
}

public abstract class ShortcutListItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class ShortcutBehaviorTogglesItem : ShortcutListItem
{
    private readonly ShortcutStore _store;

    public ShortcutBehaviorTogglesItem(ShortcutStore store) => _store = store;

    public bool ResizeGestureAdjustsHardness
    {
        get => _store.ResizeGestureAdjustsHardness;
        set
        {
            if (_store.ResizeGestureAdjustsHardness == value) return;
            _store.ResizeGestureAdjustsHardness = value;
            OnPropertyChanged();
        }
    }

    public bool DigitKeysSetOpacity
    {
        get => _store.DigitKeysSetOpacity;
        set
        {
            if (_store.DigitKeysSetOpacity == value) return;
            _store.DigitKeysSetOpacity = value;
            OnPropertyChanged();
        }
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(ResizeGestureAdjustsHardness));
        OnPropertyChanged(nameof(DigitKeysSetOpacity));
    }
}

public sealed class ShortcutCategoryHeaderItem : ShortcutListItem
{
    public ShortcutCategory Category { get; }
    public string Title { get; }
    public string Subtitle { get; }

    public ShortcutCategoryHeaderItem(ShortcutCategory category)
    {
        Category = category;
        Title = category.Title();
        Subtitle = category.Subtitle();
    }
}

public sealed class ShortcutSpringZoomNoteItem : ShortcutListItem
{
    private string _zoomShortcutDisplay;

    public ShortcutSpringZoomNoteItem(string zoomShortcutDisplay) =>
        _zoomShortcutDisplay = zoomShortcutDisplay;

    public string ZoomShortcutDisplay
    {
        get => _zoomShortcutDisplay;
        set
        {
            if (_zoomShortcutDisplay == value) return;
            _zoomShortcutDisplay = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SummaryText));
        }
    }

    public string SummaryText => string.IsNullOrEmpty(_zoomShortcutDisplay)
        ? "临时缩放画布（跟随「缩放」工具快捷键，当前未设置）"
        : $"临时缩放画布（跟随「缩放」工具快捷键：{_zoomShortcutDisplay}）";
}

/// <summary>
/// Lightweight, UI-free action row ViewModel. Holds ZERO references to WinUI elements so
/// filtered/rebuilt rows are immediately collectible by GC (Audit #33-1 / C12).
/// </summary>
public sealed class ShortcutActionRowModel : ShortcutListItem
{
    public ShortcutAction Action { get; }
    public string Title { get; }
    public string? Subtitle { get; }
    public bool HasSubtitle => !string.IsNullOrEmpty(Subtitle);
    public string Glyph { get; }
    public bool IsGesture => Action.Kind() == ShortcutKind.CanvasGesture;

    private string _displayBinding = "未设置";
    private bool _hasBinding;
    private bool _isCustomized;
    private bool _hasConflict;
    private bool _isRecording;
    private string _recordingPrompt = string.Empty;
    private InlineFeedbackKind _feedbackKind;
    private string _feedbackMessage = string.Empty;
    private bool _canSwap;

    public ShortcutBinding? PendingConflictBinding { get; private set; }
    public IReadOnlyList<ShortcutAction>? PendingConflictPartners { get; private set; }

    public ShortcutActionRowModel(ShortcutAction action)
    {
        Action = action;
        Title = action.Title();
        Subtitle = action.Subtitle();
        Glyph = action.Glyph();
    }

    public string DisplayBinding
    {
        get => _displayBinding;
        private set { if (_displayBinding != value) { _displayBinding = value; OnPropertyChanged(); OnPropertyChanged(nameof(CapsuleText)); } }
    }

    public bool HasBinding
    {
        get => _hasBinding;
        private set { if (_hasBinding != value) { _hasBinding = value; OnPropertyChanged(); } }
    }

    public bool IsCustomized
    {
        get => _isCustomized;
        private set { if (_isCustomized != value) { _isCustomized = value; OnPropertyChanged(); } }
    }

    public bool HasConflict
    {
        get => _hasConflict;
        private set { if (_hasConflict != value) { _hasConflict = value; OnPropertyChanged(); } }
    }

    public bool IsRecording
    {
        get => _isRecording;
        private set { if (_isRecording != value) { _isRecording = value; OnPropertyChanged(); OnPropertyChanged(nameof(CapsuleText)); } }
    }

    public string RecordingPrompt
    {
        get => _recordingPrompt;
        private set { if (_recordingPrompt != value) { _recordingPrompt = value; OnPropertyChanged(); OnPropertyChanged(nameof(CapsuleText)); } }
    }

    public string CapsuleText => _isRecording
        ? (string.IsNullOrEmpty(_recordingPrompt) ? "请按下快捷键…" : _recordingPrompt)
        : _displayBinding;

    public InlineFeedbackKind FeedbackKind
    {
        get => _feedbackKind;
        private set
        {
            if (_feedbackKind != value)
            {
                _feedbackKind = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasFeedback));
                OnPropertyChanged(nameof(IsConflictFeedback));
                OnPropertyChanged(nameof(IsRejectedFeedback));
            }
        }
    }

    public bool HasFeedback => _feedbackKind != InlineFeedbackKind.None;
    public bool IsConflictFeedback => _feedbackKind == InlineFeedbackKind.Conflict;
    public bool IsRejectedFeedback => _feedbackKind == InlineFeedbackKind.Rejected;

    public string FeedbackMessage
    {
        get => _feedbackMessage;
        private set { if (_feedbackMessage != value) { _feedbackMessage = value; OnPropertyChanged(); } }
    }

    public bool CanSwap
    {
        get => _canSwap;
        private set { if (_canSwap != value) { _canSwap = value; OnPropertyChanged(); } }
    }

    public void SyncFromStore(ShortcutStore store, HashSet<ShortcutAction> conflictSet)
    {
        string? disp = store.GetDisplayString(Action);
        HasBinding = !string.IsNullOrEmpty(disp);
        DisplayBinding = HasBinding ? disp! : "未设置";
        IsCustomized = store.IsCustomized(Action);
        HasConflict = conflictSet.Contains(Action);
    }

    public void SyncRecording(ShortcutRecordingCoordinator recorder)
    {
        bool rec = recorder.IsRecording && recorder.RecordingAction == Action;
        IsRecording = rec;
        RecordingPrompt = rec ? recorder.LivePrompt : string.Empty;
    }

    public void ShowConflict(ShortcutBinding pending, IReadOnlyList<ShortcutAction> partners, bool canSwap)
    {
        PendingConflictBinding = pending;
        PendingConflictPartners = partners;
        string partnerNames = string.Join("、", partners.Select(p => $"「{p.Title()}」"));
        FeedbackMessage = $"「{pending.GetDisplayString(Action)}」已被 {partnerNames} 占用";
        CanSwap = canSwap;
        FeedbackKind = InlineFeedbackKind.Conflict;
    }

    public void ShowRejected(string reason)
    {
        PendingConflictBinding = null;
        PendingConflictPartners = null;
        FeedbackMessage = reason;
        CanSwap = false;
        FeedbackKind = InlineFeedbackKind.Rejected;
    }

    public void ClearFeedback()
    {
        PendingConflictBinding = null;
        PendingConflictPartners = null;
        FeedbackMessage = string.Empty;
        CanSwap = false;
        FeedbackKind = InlineFeedbackKind.None;
    }
}

/// <summary>
/// Pure WinUI-free ViewModel backing ShortcutManagerWindow.
/// Maintains static window title "键盘快捷键" (#40), persisted LastFilter with conflict-clear
/// fallback (#33-7), live search, zero-modal inline conflict resolution, and WeakReference-safe
/// list rebuilding (#33-1 / C12).
/// </summary>
public sealed class ShortcutManagerViewModel : INotifyPropertyChanged, IDisposable
{
    public const string StaticWindowTitle = "键盘快捷键";

    private readonly ShortcutStore _store;
    private readonly ShortcutUiPreferencesStore _uiPrefs;
    private readonly ShortcutRecordingCoordinator _recorder = new();
    private ShortcutFilter _selectedFilter;
    private string _searchQuery = string.Empty;
    private bool _disposed;

    public ShortcutStore Store => _store;
    public ShortcutRecordingCoordinator Recorder => _recorder;
    public ObservableCollection<ShortcutListItem> VisibleItems { get; } = [];
    public IReadOnlyList<ShortcutAction> VisibleActions { get; private set; } = [];

    /// <summary>Static window title (NEVER appends category suffix — Audit #40).</summary>
    public string WindowTitle => StaticWindowTitle;

    public ShortcutFilter SelectedFilter => _selectedFilter;
    public string SearchQuery => _searchQuery;
    public bool IsSearching => !string.IsNullOrWhiteSpace(_searchQuery);
    public bool IsRecording => _recorder.IsRecording;

    public ShortcutPresetId ActivePreset => _store.ActivePreset;
    public bool HasCustomOverrides => _store.HasCustomOverrides;
    public int CustomOverrideCount => _store.CustomOverrideCount;
    public int ConflictActionCount => _store.GetConflictingActions().Count;
    public bool ShowConflictsFilter => ConflictActionCount > 0;
    public string ActivePresetLabel => HasCustomOverrides
        ? $"{ActivePreset.Title()} · 已自定义"
        : ActivePreset.Title();
    public string ActivePresetSummary => ActivePreset.Summary();

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<string>? AccessibilityAnnouncementRequested;

    public ShortcutManagerViewModel(ShortcutStore store, ShortcutUiPreferencesStore? uiPrefs = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _uiPrefs = uiPrefs ?? new ShortcutUiPreferencesStore();

        var initial = ShortcutFilter.Parse(_uiPrefs.LastFilter);
        if (initial.Kind == ShortcutFilterKind.Conflicts && ConflictActionCount == 0)
        {
            initial = ShortcutFilter.All;
            _uiPrefs.LastFilter = initial.WireKey;
        }
        _selectedFilter = initial;

        _store.Changed += OnStoreChanged;
        _recorder.StateChanged += OnRecorderStateChanged;
        _recorder.Completed += OnRecordingCompleted;

        RebuildVisibleItems();
    }

    public void SelectFilter(ShortcutFilter filter)
    {
        _recorder.StopRecording();
        if (filter.Kind == ShortcutFilterKind.Conflicts && ConflictActionCount == 0)
            filter = ShortcutFilter.All;

        _selectedFilter = filter;
        _uiPrefs.LastFilter = filter.WireKey;
        OnPropertyChanged(nameof(SelectedFilter));
        RebuildVisibleItems();
    }

    public void ApplySearch(string? query)
    {
        string next = query ?? string.Empty;
        if (string.Equals(_searchQuery, next, StringComparison.Ordinal)) return;

        _recorder.StopRecording();
        _searchQuery = next;
        OnPropertyChanged(nameof(SearchQuery));
        OnPropertyChanged(nameof(IsSearching));
        RebuildVisibleItems();
    }

    public void BeginRecording(ShortcutAction action)
    {
        FindRow(action)?.ClearFeedback();
        _recorder.BeginRecording(action);
        AccessibilityAnnouncementRequested?.Invoke($"正在为「{action.Title()}」录制快捷键，请按下按键或按 Esc 取消。");
    }

    public void StopRecording() => _recorder.StopRecording();

    public void ClearAction(ShortcutAction action)
    {
        _recorder.StopRecording();
        FindRow(action)?.ClearFeedback();
        _store.Assign(null, action);
        AccessibilityAnnouncementRequested?.Invoke($"已清除「{action.Title()}」的快捷键。");
    }

    public ShortcutAssignResult ResetAction(ShortcutAction action)
    {
        _recorder.StopRecording();
        var row = FindRow(action);
        var result = _store.TryReset(action, force: false);
        switch (result.Outcome)
        {
            case ShortcutAssignOutcome.Assigned:
                row?.ClearFeedback();
                AccessibilityAnnouncementRequested?.Invoke($"已恢复「{action.Title()}」的默认快捷键。");
                break;

            case ShortcutAssignOutcome.Conflict:
                var presetBinding = _store.GetPresetBinding(action);
                var partners = result.ConflictingActions ?? [];
                bool canSwap = presetBinding is not null && partners.Count == 1 && _store.CanSwap(presetBinding, action, partners[0]);
                if (presetBinding is not null)
                    row?.ShowConflict(presetBinding, partners, canSwap);
                string partnerNames = string.Join("、", partners.Select(p => p.Title()));
                AccessibilityAnnouncementRequested?.Invoke($"无法恢复「{action.Title()}」默认快捷键：已被 {partnerNames} 占用。");
                break;
        }
        return result;
    }

    /// <summary>
    /// Simulates or applies a recorded binding through the exact same inline validation &amp;
    /// zero-modal conflict feedback pipeline as interactive recording.
    /// </summary>
    public ShortcutAssignResult ApplyRecordedBinding(ShortcutAction action, ShortcutBinding? binding)
    {
        var row = FindRow(action);
        var result = _store.Assign(binding, action);
        switch (result.Outcome)
        {
            case ShortcutAssignOutcome.Assigned:
                row?.ClearFeedback();
                string label = binding is null ? "未设置" : binding.GetDisplayString(action);
                AccessibilityAnnouncementRequested?.Invoke($"已将「{action.Title()}」设为 {label}。");
                break;

            case ShortcutAssignOutcome.Rejected:
                row?.ShowRejected(result.RejectionReason ?? "无效快捷键");
                AccessibilityAnnouncementRequested?.Invoke($"无法绑定：{result.RejectionReason}");
                break;

            case ShortcutAssignOutcome.Conflict:
                var partners = result.ConflictingActions ?? [];
                bool canSwap = binding is not null && partners.Count == 1 && _store.CanSwap(binding, action, partners[0]);
                if (binding is not null)
                    row?.ShowConflict(binding, partners, canSwap);
                string partnerNames = string.Join("、", partners.Select(p => p.Title()));
                AccessibilityAnnouncementRequested?.Invoke($"快捷键冲突：已被 {partnerNames} 占用。");
                break;
        }
        return result;
    }

    public void ResolveConflictReplace(ShortcutAction action)
    {
        var row = FindRow(action);
        if (row?.PendingConflictBinding is not { } pending) return;
        row.ClearFeedback();
        _store.ReplaceConflicts(pending, action);
        AccessibilityAnnouncementRequested?.Invoke($"已替换冲突并将「{action.Title()}」设为 {pending.GetDisplayString(action)}。");
    }

    public void ResolveConflictSwap(ShortcutAction action)
    {
        var row = FindRow(action);
        if (row?.PendingConflictBinding is not { } pending ||
            row.PendingConflictPartners is not { Count: 1 } partners) return;
        row.ClearFeedback();
        if (_store.SwapBinding(pending, action, partners[0]))
        {
            AccessibilityAnnouncementRequested?.Invoke($"已与「{partners[0].Title()}」互换快捷键。");
        }
    }

    public void DismissFeedback(ShortcutAction action) => FindRow(action)?.ClearFeedback();

    public void NavigateToToolZoom()
    {
        ApplySearch(string.Empty);
        SelectFilter(ShortcutFilter.ForCategory(ShortcutCategory.Tools));
    }

    public ShortcutActionRowModel? FindRow(ShortcutAction action)
    {
        foreach (var item in VisibleItems)
        {
            if (item is ShortcutActionRowModel row && row.Action == action)
                return row;
        }
        return null;
    }

    public int GetCategoryCount(ShortcutCategory category) =>
        ShortcutActionMetadata.AllActions.Count(a => a.Category() == category);

    private void OnRecordingCompleted(RecordingCommitEvent evt)
    {
        if (evt.Cancelled) return;
        if (evt.Cleared)
        {
            ApplyRecordedBinding(evt.Action, null);
        }
        else if (evt.Binding is not null)
        {
            ApplyRecordedBinding(evt.Action, evt.Binding);
        }
    }

    private void OnRecorderStateChanged()
    {
        OnPropertyChanged(nameof(IsRecording));
        foreach (var item in VisibleItems)
        {
            if (item is ShortcutActionRowModel row)
                row.SyncRecording(_recorder);
        }
    }

    private void OnStoreChanged()
    {
        // Regression #33-7: When conflict count drops to 0 while viewing Conflicts filter,
        // fall back cleanly to All AND synchronize persisted LastFilter = "all".
        if (_selectedFilter.Kind == ShortcutFilterKind.Conflicts && ConflictActionCount == 0)
        {
            _selectedFilter = ShortcutFilter.All;
            _uiPrefs.LastFilter = _selectedFilter.WireKey;
            OnPropertyChanged(nameof(SelectedFilter));
            RebuildVisibleItems();
        }
        else if (_selectedFilter.Kind is ShortcutFilterKind.Customized or ShortcutFilterKind.Conflicts || IsSearching)
        {
            RebuildVisibleItems();
        }
        else
        {
            SyncVisibleItemsInPlace();
        }

        NotifyHeaderProperties();
    }

    private void SyncVisibleItemsInPlace()
    {
        var conflicts = _store.GetConflictingActions();
        string zoomDisp = _store.GetDisplayString(ShortcutAction.ToolZoom) ?? string.Empty;
        foreach (var item in VisibleItems)
        {
            switch (item)
            {
                case ShortcutActionRowModel row:
                    row.SyncFromStore(_store, conflicts);
                    row.SyncRecording(_recorder);
                    break;
                case ShortcutBehaviorTogglesItem toggles:
                    toggles.Refresh();
                    break;
                case ShortcutSpringZoomNoteItem note:
                    note.ZoomShortcutDisplay = zoomDisp;
                    break;
            }
        }
    }

    private void RebuildVisibleItems()
    {
        VisibleItems.Clear();

        ShortcutCategory? categoryFilter = !IsSearching && _selectedFilter.Kind == ShortcutFilterKind.Category
            ? _selectedFilter.Category
            : null;
        bool customizedOnly = !IsSearching && _selectedFilter.Kind == ShortcutFilterKind.Customized;
        bool conflictsOnly = !IsSearching && _selectedFilter.Kind == ShortcutFilterKind.Conflicts;

        var matching = _store.SearchActions(_searchQuery, categoryFilter, customizedOnly, conflictsOnly);
        VisibleActions = matching;

        bool showToggles = !IsSearching &&
            (_selectedFilter.Kind == ShortcutFilterKind.All ||
             (_selectedFilter.Kind == ShortcutFilterKind.Category && _selectedFilter.Category == ShortcutCategory.CanvasGestures));
        if (showToggles)
            VisibleItems.Add(new ShortcutBehaviorTogglesItem(_store));

        var conflictSet = _store.GetConflictingActions();
        bool showGroupHeaders = IsSearching || _selectedFilter.Kind != ShortcutFilterKind.Category;
        ShortcutCategory? lastCat = null;

        foreach (var action in matching)
        {
            var cat = action.Category();
            if (showGroupHeaders && lastCat != cat)
            {
                VisibleItems.Add(new ShortcutCategoryHeaderItem(cat));
                lastCat = cat;
            }
            var row = new ShortcutActionRowModel(action);
            row.SyncFromStore(_store, conflictSet);
            row.SyncRecording(_recorder);
            VisibleItems.Add(row);
        }

        if (!IsSearching && _selectedFilter.Kind == ShortcutFilterKind.Category && _selectedFilter.Category == ShortcutCategory.CanvasGestures)
        {
            VisibleItems.Add(new ShortcutSpringZoomNoteItem(_store.GetDisplayString(ShortcutAction.ToolZoom) ?? string.Empty));
        }

        OnPropertyChanged(nameof(VisibleActions));
        NotifyHeaderProperties();
    }

    private void NotifyHeaderProperties()
    {
        OnPropertyChanged(nameof(ActivePreset));
        OnPropertyChanged(nameof(HasCustomOverrides));
        OnPropertyChanged(nameof(CustomOverrideCount));
        OnPropertyChanged(nameof(ConflictActionCount));
        OnPropertyChanged(nameof(ShowConflictsFilter));
        OnPropertyChanged(nameof(ActivePresetLabel));
        OnPropertyChanged(nameof(ActivePresetSummary));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _recorder.StopRecording();
        _store.Changed -= OnStoreChanged;
        _recorder.StateChanged -= OnRecorderStateChanged;
        _recorder.Completed -= OnRecordingCompleted;
        VisibleItems.Clear();
    }
}
