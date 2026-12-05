using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using InkStone.App.Native;

namespace InkStone.App.Shortcuts;

/// <summary>
/// Sparse shortcut configuration persisted atomically to %LOCALAPPDATA%\InkStone\shortcuts.v1.json
/// and used for JSON import/export.
/// </summary>
public sealed class ShortcutConfiguration : IEquatable<ShortcutConfiguration>
{
    public const int CurrentVersion = 1;
    public const string CurrentPlatform = "windows";

    public int Version { get; set; } = CurrentVersion;
    public string Platform { get; set; } = CurrentPlatform;
    public ShortcutPresetId ActivePreset { get; set; } = ShortcutPresetId.InkstoneDefault;
    public Dictionary<ShortcutAction, BindingOverride> Overrides { get; set; } = [];
    public bool ResizeGestureAdjustsHardness { get; set; } = true;
    public bool DigitKeysSetOpacity { get; set; } = true;

    public ShortcutConfiguration Clone() => new()
    {
        Version = Version,
        Platform = Platform,
        ActivePreset = ActivePreset,
        Overrides = new Dictionary<ShortcutAction, BindingOverride>(Overrides),
        ResizeGestureAdjustsHardness = ResizeGestureAdjustsHardness,
        DigitKeysSetOpacity = DigitKeysSetOpacity,
    };

    public bool Equals(ShortcutConfiguration? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        if (Version != other.Version ||
            !string.Equals(Platform, other.Platform, StringComparison.Ordinal) ||
            ActivePreset != other.ActivePreset ||
            ResizeGestureAdjustsHardness != other.ResizeGestureAdjustsHardness ||
            DigitKeysSetOpacity != other.DigitKeysSetOpacity ||
            Overrides.Count != other.Overrides.Count)
        {
            return false;
        }
        foreach (var (action, ov) in Overrides)
        {
            if (!other.Overrides.TryGetValue(action, out var otherOv) || !Equals(ov, otherOv))
                return false;
        }
        return true;
    }

    public override bool Equals(object? obj) => obj is ShortcutConfiguration other && Equals(other);

    public override int GetHashCode() =>
        HashCode.Combine(Version, Platform, ActivePreset, ResizeGestureAdjustsHardness, DigitKeysSetOpacity, Overrides.Count);
}

/// <summary>
/// Central single source of truth for InkStone Windows v1.2.0 keyboard shortcuts, presets,
/// sparse persistence, JSON import/export, scope-aware conflict detection, and specificity gestures.
/// </summary>
public sealed class ShortcutStore : IShortcutDisplayProvider
{
    private static readonly Lazy<ShortcutStore> SharedInstance = new(() => new ShortcutStore());

    /// <summary>Production singleton backed by %LOCALAPPDATA%\InkStone\shortcuts.v1.json.</summary>
    public static ShortcutStore Shared => SharedInstance.Value;

    public static string DefaultStoragePath
    {
        get
        {
            string? local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrEmpty(local)) local = Environment.GetEnvironmentVariable("APPDATA");
            if (string.IsNullOrEmpty(local)) local = Path.GetTempPath();
            return Path.GetFullPath(Path.Combine(local, "InkStone", "shortcuts.v1.json"));
        }
    }

    private readonly string? _storagePath;
    private ShortcutConfiguration _configuration;
    private Dictionary<ShortcutAction, ShortcutBinding> _resolvedBindings = [];
    private HashSet<WinScanKey> _gestureTriggerKeys = [];

    public event Action? Changed;

    public ShortcutPresetId ActivePreset => _configuration.ActivePreset;
    public bool HasCustomOverrides => _configuration.Overrides.Count > 0;
    public int CustomOverrideCount => _configuration.Overrides.Count;
    public ShortcutConfiguration Configuration => _configuration.Clone();

    public bool ResizeGestureAdjustsHardness
    {
        get => _configuration.ResizeGestureAdjustsHardness;
        set
        {
            if (_configuration.ResizeGestureAdjustsHardness == value) return;
            _configuration.ResizeGestureAdjustsHardness = value;
            SaveAndNotify();
        }
    }

    public bool DigitKeysSetOpacity
    {
        get => _configuration.DigitKeysSetOpacity;
        set
        {
            if (_configuration.DigitKeysSetOpacity == value) return;
            _configuration.DigitKeysSetOpacity = value;
            SaveAndNotify();
        }
    }

    /// <summary>
    /// Creates a ShortcutStore backed by the specified file path, or DefaultStoragePath if null.
    /// Pass inMemoryOnly: true for purely in-memory tests without touching disk.
    /// </summary>
    public ShortcutStore(string? storagePath = null, bool inMemoryOnly = false)
    {
        _storagePath = inMemoryOnly ? null : (storagePath ?? DefaultStoragePath);
        _configuration = LoadFromDisk(_storagePath);
        SanitizeOverrides(_configuration);
        RebuildCache();
    }

    // ── Queries & IShortcutDisplayProvider ───────────────────────────────────

    public ShortcutBinding? GetBinding(ShortcutAction action) =>
        _resolvedBindings.TryGetValue(action, out var binding) ? binding : null;

    public WinKeyStroke? GetKeyStroke(ShortcutAction action) =>
        _resolvedBindings.TryGetValue(action, out var binding) ? binding.Key : null;

    public CanvasGestureTrigger? GetGestureTrigger(ShortcutAction action) =>
        _resolvedBindings.TryGetValue(action, out var binding) ? binding.Gesture : null;

    public ShortcutBinding? GetPresetBinding(ShortcutAction action)
    {
        var presetMap = ShortcutPresets.BuildBindings(_configuration.ActivePreset);
        return presetMap.TryGetValue(action, out var binding) ? binding : null;
    }

    public bool IsCustomized(ShortcutAction action) =>
        _configuration.Overrides.ContainsKey(action);

    public string? GetDisplayString(ShortcutAction action) =>
        _resolvedBindings.TryGetValue(action, out var binding) ? binding.GetDisplayString(action) : null;

    public string[] GetDisplayTokens(ShortcutAction action) =>
        _resolvedBindings.TryGetValue(action, out var binding) ? binding.GetDisplayTokens(action) : [];

    public string FormatShortcut(ShortcutAction action) => GetDisplayString(action) ?? string.Empty;

    public string FormatTooltip(string baseText, ShortcutAction action, string? extra = null)
    {
        var parts = new List<string>(3) { baseText };
        string? key = GetDisplayString(action);
        if (!string.IsNullOrEmpty(key)) parts.Add(key);
        if (!string.IsNullOrEmpty(extra)) parts.Add(extra);
        return string.Join(" ", parts);
    }

    public string FormatTooltipWithParens(string baseText, ShortcutAction action)
    {
        string? key = GetDisplayString(action);
        return string.IsNullOrEmpty(key) ? baseText : $"{baseText} ({key})";
    }

    public string FormatToastWithKey(string prefix, ShortcutAction action, string keyClausePrefix, string keyClauseSuffix)
    {
        string? key = GetDisplayString(action);
        return string.IsNullOrEmpty(key) ? prefix : $"{prefix}{keyClausePrefix}{key}{keyClauseSuffix}";
    }

    public string FormatToastWithKey(string prefix, ShortcutAction action, string suffix) =>
        FormatToastWithKey(prefix, action, "（按 ", $" {suffix}）");

    /// <summary>
    /// FIX-5(a): When ToolGradient is unbound, ToolBucket recalls lastFillTool (Bucket/Gradient).
    /// When ToolGradient is explicitly bound, ToolBucket always pins to InkTool.Bucket.
    /// </summary>
    public InkTool ResolveToolBucketTarget(InkTool lastFillTool)
    {
        if (GetBinding(ShortcutAction.ToolGradient) != null)
            return InkTool.Bucket;
        return lastFillTool is InkTool.Bucket or InkTool.Gradient ? lastFillTool : InkTool.Bucket;
    }

    // ── Windows Reserved Hotkeys & Validation ────────────────────────────────

    private static readonly (WinScanKey Key, WinModifiers Mods, string Reason)[] ReservedKeyChords =
    [
        (WinScanCodeMap.F4, WinModifiers.Alt, "Alt+F4 为 Windows 关闭窗口保留快捷键，无法重新分配"),
        (WinScanCodeMap.Tab, WinModifiers.Alt, "Alt+Tab 为 Windows 切换应用保留快捷键，无法重新分配"),
        (WinScanCodeMap.Tab, WinModifiers.Alt | WinModifiers.Shift, "Alt+Shift+Tab 为 Windows 切换应用保留快捷键，无法重新分配"),
        (WinScanCodeMap.Escape, WinModifiers.Alt, "Alt+Esc 为 Windows 切换窗口保留快捷键，无法重新分配"),
        (WinScanCodeMap.Escape, WinModifiers.Alt | WinModifiers.Shift, "Alt+Shift+Esc 为 Windows 切换窗口保留快捷键，无法重新分配"),
        (WinScanCodeMap.Delete, WinModifiers.Control | WinModifiers.Alt, "Ctrl+Alt+Delete 为 Windows 系统安全保留快捷键"),
        (WinScanCodeMap.Escape, WinModifiers.Control | WinModifiers.Shift, "Ctrl+Shift+Esc 为 Windows 任务管理器保留快捷键"),
        (WinScanCodeMap.PrintScreen, WinModifiers.None, "PrintScreen 为 Windows 截屏保留快捷键"),
        (WinScanCodeMap.PrintScreen, WinModifiers.Alt, "Alt+PrintScreen 为 Windows 窗口截屏保留快捷键"),
        (WinScanCodeMap.F10, WinModifiers.None, "F10 为 Windows 菜单栏激活保留键，可搭配 Ctrl、Alt 或 Shift 使用"),
        (WinScanCodeMap.Comma, WinModifiers.Control, "Ctrl+, 保留用于打开快捷键管理"),
        (WinScanCodeMap.X, WinModifiers.Control, "Ctrl+X 保留用于标准剪切操作"),
        (WinScanCodeMap.C, WinModifiers.Control, "Ctrl+C 保留用于标准复制操作"),
        (WinScanCodeMap.V, WinModifiers.Control, "Ctrl+V 保留用于标准粘贴操作"),
        (WinScanCodeMap.A, WinModifiers.Control, "Ctrl+A 保留用于标准全选操作"),
    ];

    public string? Validate(ShortcutBinding binding, ShortcutAction action)
    {
        var kind = action.Kind();

        if (kind == ShortcutKind.CanvasGesture && !binding.IsGesture)
            return "画布手势只能绑定修饰键、按键或鼠标按键拖动组合";

        if (kind != ShortcutKind.CanvasGesture && !binding.IsKey)
            return "此命令只能绑定键盘快捷键";

        if (binding.IsKey)
        {
            var ks = binding.Key!.Value;
            if (ks.Modifiers.HasWin() || WinScanCodeMap.IsWinKey(ks.Key))
                return "Win 键组合由 Windows 系统保留，无法绑定";

            if (!WinScanCodeMap.IsSupported(ks.Key))
                return "不支持此按键";

            var stdMods = ks.Modifiers.StandardOnly();
            if (ks.Key == WinScanCodeMap.Escape && stdMods == WinModifiers.None)
                return "Esc 保留用于取消当前操作";

            if ((ks.Key == WinScanCodeMap.Enter || ks.Key == WinScanCodeMap.NumEnter) && stdMods == WinModifiers.None)
                return "Enter 保留用于确认输入与自由变换";

            if (ks.Key == WinScanCodeMap.Tab && (stdMods & ~WinModifiers.Shift) == WinModifiers.None)
                return "Tab 保留用于界面焦点导航";

            if (WinScanCodeMap.IsArrowKey(ks.Key) && (stdMods & ~WinModifiers.Shift) == WinModifiers.None)
                return "方向键保留用于画布微调与列表导航，可搭配 Ctrl 或 Alt 使用";

            foreach (var reserved in ReservedKeyChords)
            {
                if (reserved.Key == ks.Key && reserved.Mods == stdMods)
                    return reserved.Reason;
            }
            return null;
        }

        if (binding.IsGesture)
        {
            var gt = binding.Gesture!.Value;
            if (gt.Modifiers.HasWin())
                return "Win 键组合由 Windows 系统保留，无法绑定";

            if (!gt.IsValid)
                return "画布手势至少需要一个修饰键或按键";

            if (gt.Key is { } key)
            {
                if (WinScanCodeMap.IsWinKey(key))
                    return "Win 键组合由 Windows 系统保留，无法绑定";
                if (!WinScanCodeMap.IsSupported(key))
                    return "不支持此按键";
                if (key == WinScanCodeMap.Escape)
                    return "Esc 保留用于取消当前手势";
                if (key == WinScanCodeMap.Enter || key == WinScanCodeMap.NumEnter)
                    return "Enter 保留用于确认操作，不能作为画布手势按键";

                var stdMods = gt.Modifiers.StandardOnly();
                foreach (var reserved in ReservedKeyChords)
                {
                    if (reserved.Key == key && reserved.Mods == stdMods)
                        return reserved.Reason;
                }
            }
            return null;
        }

        return "无效的快捷键绑定类型";
    }

    // ── Scope-Aware Conflict Detection ───────────────────────────────────────

    public static bool BindingsConflict(ShortcutBinding a, ShortcutBinding b)
    {
        if (a.IsKey && b.IsKey)
        {
            var ka = a.Key!.Value;
            var kb = b.Key!.Value;
            return ka.Key == kb.Key && ka.Modifiers.StandardOnly() == kb.Modifiers.StandardOnly();
        }

        if (a.IsGesture && b.IsGesture)
        {
            var ga = a.Gesture!.Value;
            var gb = b.Gesture!.Value;
            return ga.Key == gb.Key &&
                   ga.Modifiers.StandardOnly() == gb.Modifiers.StandardOnly() &&
                   ga.MouseButton == gb.MouseButton;
        }

        // Cross-type conflict: key shortcut vs hold-key canvas gesture (ONLY when gesture has a key).
        var ks = a.IsKey ? a.Key!.Value : b.Key!.Value;
        var gt = a.IsGesture ? a.Gesture!.Value : b.Gesture!.Value;
        if (!gt.Key.HasValue) return false;
        return ks.Key == gt.Key.Value && ks.Modifiers.StandardOnly() == gt.Modifiers.StandardOnly();
    }

    public IReadOnlyList<ShortcutAction> GetConflicts(ShortcutBinding binding, ShortcutAction excluding)
    {
        var result = new List<ShortcutAction>();
        foreach (var other in ShortcutActionMetadata.AllActions)
        {
            if (other == excluding) continue;
            if (_resolvedBindings.TryGetValue(other, out var otherBinding) && BindingsConflict(binding, otherBinding))
                result.Add(other);
        }
        return result;
    }

    /// <summary>
    /// Pure resolution helper: computes effective bindings for <paramref name="config"/>
    /// without mutating any store instance state.
    /// </summary>
    public static Dictionary<ShortcutAction, ShortcutBinding> BuildResolvedBindings(ShortcutConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var map = ShortcutPresets.BuildBindings(config.ActivePreset);
        foreach (var (action, ov) in config.Overrides)
        {
            if (ov.IsBound) map[action] = ov.Binding!;
            else if (ov.IsUnbound) map.Remove(action);
        }
        return map;
    }

    /// <summary>
    /// Pure conflict detector over a resolved binding map (never touches store instance state).
    /// </summary>
    public static IReadOnlyList<ShortcutConflict> FindConflicts(
        IReadOnlyDictionary<ShortcutAction, ShortcutBinding> resolved)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        var list = new List<ShortcutConflict>();
        var all = ShortcutActionMetadata.AllActions;
        for (int i = 0; i < all.Length; i++)
        {
            var a = all[i];
            if (!resolved.TryGetValue(a, out var ba)) continue;
            for (int j = i + 1; j < all.Length; j++)
            {
                var b = all[j];
                if (!resolved.TryGetValue(b, out var bb)) continue;
                if (BindingsConflict(ba, bb))
                    list.Add(new ShortcutConflict(a, b, ba));
            }
        }
        return list;
    }

    public IReadOnlyList<ShortcutConflict> GetAllConflicts() => FindConflicts(_resolvedBindings);

    public HashSet<ShortcutAction> GetConflictingActions()
    {
        var set = new HashSet<ShortcutAction>();
        foreach (var conflict in GetAllConflicts())
        {
            set.Add(conflict.Action);
            set.Add(conflict.ConflictingAction);
        }
        return set;
    }

    public IReadOnlyList<ShortcutAction> GetConflictingPartners(ShortcutAction action) =>
        _resolvedBindings.TryGetValue(action, out var current) ? GetConflicts(current, action) : [];

    // ── Mutation & Atomic Conflict Resolution ────────────────────────────────

    public ShortcutAssignResult Assign(ShortcutBinding? binding, ShortcutAction action, bool force = false)
    {
        if (binding is not null)
        {
            string? reason = Validate(binding, action);
            if (reason is not null)
                return ShortcutAssignResult.RejectedResult(reason);

            if (!force)
            {
                var partners = GetConflicts(binding, action);
                if (partners.Count > 0)
                    return ShortcutAssignResult.ConflictResult(partners);
            }
        }

        SetOverride(binding, action);
        SaveAndNotify();
        return ShortcutAssignResult.AssignedResult;
    }

    public void ReplaceConflicts(ShortcutBinding binding, ShortcutAction action)
    {
        if (Validate(binding, action) is not null) return;
        foreach (var other in GetConflicts(binding, action))
            SetOverride(null, other);
        SetOverride(binding, action);
        SaveAndNotify();
    }

    public bool CanSwap(ShortcutBinding binding, ShortcutAction action, ShortcutAction other)
    {
        if (Validate(binding, action) is not null) return false;
        if (!_resolvedBindings.TryGetValue(action, out var existing)) return false;
        return Validate(existing, other) is null;
    }

    public bool SwapBinding(ShortcutBinding binding, ShortcutAction action, ShortcutAction other)
    {
        if (!CanSwap(binding, action, other)) return false;
        var previousForAction = _resolvedBindings[action];
        foreach (var extra in GetConflicts(binding, action))
        {
            if (extra != other)
                SetOverride(null, extra);
        }
        SetOverride(binding, action);
        SetOverride(previousForAction, other);
        SaveAndNotify();
        return true;
    }

    public void Reset(ShortcutAction action)
    {
        if (!_configuration.Overrides.Remove(action)) return;
        SaveAndNotify();
    }

    /// <summary>
    /// Conflict-aware reset to the active preset's default binding for <paramref name="action"/>.
    /// When <paramref name="force"/> is <see langword="false"/> and another action currently holds
    /// the preset default binding, returns <see cref="ShortcutAssignOutcome.Conflict"/> without mutating state.
    /// When <paramref name="force"/> is <see langword="true"/>, clears colliding bindings atomically before resetting.
    /// </summary>
    public ShortcutAssignResult TryReset(ShortcutAction action, bool force = false)
    {
        if (!_configuration.Overrides.ContainsKey(action))
            return ShortcutAssignResult.AssignedResult;

        var presetBinding = GetPresetBinding(action);
        if (presetBinding is not null)
        {
            var partners = GetConflicts(presetBinding, action);
            if (partners.Count > 0)
            {
                if (!force)
                    return ShortcutAssignResult.ConflictResult(partners);

                foreach (var other in partners)
                    SetOverride(null, other);
            }
        }

        _configuration.Overrides.Remove(action);
        SaveAndNotify();
        return ShortcutAssignResult.AssignedResult;
    }

    public void ApplyPreset(ShortcutPresetId preset, bool clearOverrides = true)
    {
        _configuration.ActivePreset = preset;
        if (clearOverrides)
            _configuration.Overrides.Clear();
        else
            SanitizeOverrides(_configuration);
        SaveAndNotify();
    }

    public void ResetAllToActivePreset()
    {
        _configuration.Overrides.Clear();
        _configuration.ResizeGestureAdjustsHardness = true;
        _configuration.DigitKeysSetOpacity = true;
        SaveAndNotify();
    }

    // ── JSON Export / Import ─────────────────────────────────────────────────

    public string ExportJson() => SerializeConfiguration(_configuration);

    public void ImportJson(string json)
    {
        ShortcutConfiguration? decoded;
        try
        {
            decoded = DeserializeConfiguration(json, strictImport: true, out bool futureVersion, out string? foreignPlatform);
            if (futureVersion)
                throw new InvalidDataException("该快捷键配置由更新版本的砚绘导出，当前版本无法读取。");
            if (!string.IsNullOrEmpty(foreignPlatform))
                throw new InvalidDataException($"该配置文件来自其他平台（{foreignPlatform}），无法直接导入 Windows 硬件键码配置。");
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            throw new InvalidDataException("快捷键配置文件格式无效，无法导入。", ex);
        }

        if (decoded is null)
            throw new InvalidDataException("快捷键配置文件格式无效，无法导入。");

        decoded.Platform = ShortcutConfiguration.CurrentPlatform;
        SanitizeOverrides(decoded);

        // Compute resolved bindings & conflicts purely on the candidate config so live state
        // is never mutated before validation passes.
        var candidateResolved = BuildResolvedBindings(decoded);
        var conflicts = FindConflicts(candidateResolved);
        if (conflicts.Count > 0)
        {
            string detail = string.Join("、", conflicts.Select(c =>
                $"{c.Action.Title()} ↔ {c.ConflictingAction.Title()}（{c.Binding.GetDisplayString(c.Action)}）"));
            throw new InvalidDataException($"该快捷键方案包含互相冲突的绑定：{detail}");
        }

        _configuration = decoded;
        SaveAndNotify();
    }

    // ── Fast Runtime Dispatch & Gesture Resolution ───────────────────────────

    public bool IsGestureTriggerKey(WinScanKey key) => _gestureTriggerKeys.Contains(key);

    /// <summary>
    /// True only if the user explicitly bound Alt+Space to any canvas gesture or key shortcut.
    /// Zero built-in presets bind Alt+Space, so SC_KEYMENU stays untouched by default.
    /// </summary>
    public bool UsesAltSpaceBinding()
    {
        foreach (var binding in _resolvedBindings.Values)
        {
            if (binding.IsGesture && binding.Gesture is { Key: { } gk } g &&
                gk == WinScanCodeMap.Space && g.Modifiers.StandardOnly().HasFlag(WinModifiers.Alt))
            {
                return true;
            }
            if (binding.IsKey && binding.Key is { } k &&
                k.Key == WinScanCodeMap.Space && k.Modifiers.StandardOnly().HasFlag(WinModifiers.Alt))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Returns the scan key for spring-loaded Zoom tool ONLY when bound as an unmodified single key.
    /// </summary>
    public WinScanKey? GetSpringZoomKey()
    {
        var ks = GetKeyStroke(ShortcutAction.ToolZoom);
        if (!ks.HasValue || ks.Value.IsMenuAccelerator || ks.Value.Modifiers.StandardOnly() != WinModifiers.None)
            return null;
        return ks.Value.Key;
    }

    /// <summary>
    /// Resolves a key press to a bound ShortcutAction using hardware scan code + filtered modifiers.
    /// Exact explicit bindings ALWAYS win over secondary Windows compatibility aliases (FIX-5b).
    /// </summary>
    public ShortcutAction? FindActionForKeyDown(
        WinScanKey key,
        WinModifiers modifiers,
        bool canvasOnly = true,
        bool includeSecondaryAliases = true)
    {
        var stdMods = modifiers.StandardOnly();
        ShortcutAction? secondaryAlias = null;

        foreach (var action in ShortcutActionMetadata.AllActions)
        {
            if (!_resolvedBindings.TryGetValue(action, out var binding) || !binding.IsKey) continue;
            var ks = binding.Key!.Value;
            if (canvasOnly && ks.IsMenuAccelerator) continue;

            var boundMods = ks.Modifiers.StandardOnly();
            if (boundMods == stdMods && ks.Key == key)
                return action;

            // Secondary Windows compatibility aliases (ONLY used if no explicit binding matched).
            if (includeSecondaryAliases && secondaryAlias is null)
            {
                if (action == ShortcutAction.EditClearPixels && boundMods == stdMods && stdMods == WinModifiers.None &&
                    ((ks.Key == WinScanCodeMap.Delete && key == WinScanCodeMap.Backspace) ||
                     (ks.Key == WinScanCodeMap.Backspace && key == WinScanCodeMap.Delete)))
                {
                    secondaryAlias = action;
                }
                else if (action == ShortcutAction.EditFillForeground && boundMods == stdMods && stdMods == WinModifiers.Alt &&
                         ((ks.Key == WinScanCodeMap.Backspace && key == WinScanCodeMap.Delete) ||
                          (ks.Key == WinScanCodeMap.Delete && key == WinScanCodeMap.Backspace)))
                {
                    secondaryAlias = action;
                }
                else if (action == ShortcutAction.EditRedo &&
                         boundMods == (WinModifiers.Control | WinModifiers.Shift) && ks.Key == WinScanCodeMap.Z &&
                         stdMods == WinModifiers.Control && key == WinScanCodeMap.Y)
                {
                    secondaryAlias = action;
                }
                else if (boundMods == WinModifiers.Control && stdMods == WinModifiers.Control &&
                         ((ks.Key == WinScanCodeMap.Digit0 && key == WinScanCodeMap.Num0) ||
                          (ks.Key == WinScanCodeMap.Digit1 && key == WinScanCodeMap.Num1) ||
                          (ks.Key == WinScanCodeMap.Equal && key == WinScanCodeMap.NumPlus) ||
                          (ks.Key == WinScanCodeMap.Minus && key == WinScanCodeMap.NumMinus)))
                {
                    secondaryAlias = action;
                }
            }
        }

        return secondaryAlias;
    }

    /// <summary>
    /// Exact 3-rule key capture guard (Audit #33-3 &amp; Verifier #25):
    ///   1. Explicit exact key bindings (including Function keys / Ctrl / Alt, excluding secondary aliases)
    ///      ALWAYS win (never hijack Shift+R, Alt+R, bare F2, or break Backspace+Drag gesture).
    ///   2. Key must belong to a bound canvas gesture trigger.
    ///   3. Capture if modifiers match exactly OR bare key pre-capture for a modified gesture (order-independent chords).
    /// </summary>
    public bool ShouldCaptureGestureKey(WinScanKey key, WinModifiers modifiers)
    {
        var stdMods = modifiers.StandardOnly();
        if (FindActionForKeyDown(key, stdMods, canvasOnly: false, includeSecondaryAliases: false) is not null)
            return false;

        if (!_gestureTriggerKeys.Contains(key))
            return false;

        foreach (var action in CanvasGestureActions)
        {
            var trigger = GetGestureTrigger(action);
            if (!trigger.HasValue || trigger.Value.Key != key) continue;

            var reqMods = trigger.Value.Modifiers.StandardOnly();
            if (reqMods == stdMods)
                return true;

            if (stdMods == WinModifiers.None && reqMods != WinModifiers.None)
                return true;
        }

        return false;
    }

    private static readonly ShortcutAction[] CanvasGestureActions =
    [
        ShortcutAction.GestureResizeBrush,
        ShortcutAction.GestureRotate,
        ShortcutAction.GestureRotateAlt,
        ShortcutAction.GesturePan,
        ShortcutAction.GestureEyedropper,
    ];

    /// <summary>
    /// Resolves the highest-specificity active canvas gesture for the given held keys,
    /// AltGr-filtered modifiers, mouse/pen button, and active tool capabilities.
    /// </summary>
    public ShortcutAction? ResolveCanvasGesture(
        IReadOnlySet<WinScanKey> heldKeys,
        WinModifiers modifiers,
        GestureMouseButton mouseButton = GestureMouseButton.Left,
        bool toolSupportsBrushResize = true,
        bool toolSupportsTempEyedropper = true)
    {
        ShortcutAction? bestAction = null;
        int bestScore = -1;

        void Consider(ShortcutAction action, CanvasGestureTrigger trigger)
        {
            if (!trigger.Matches(heldKeys, modifiers, mouseButton)) return;
            int score = trigger.Specificity;
            if (score > bestScore)
            {
                bestScore = score;
                bestAction = action;
            }
        }

        foreach (var action in CanvasGestureActions)
        {
            if (action == ShortcutAction.GestureResizeBrush && !toolSupportsBrushResize) continue;
            if (action == ShortcutAction.GestureEyedropper && !toolSupportsTempEyedropper) continue;
            if (GetGestureTrigger(action) is { } trigger)
                Consider(action, trigger);
        }

        // Spring-loaded Zoom tool (left click/drag while holding bare zoom key, e.g. Z + Alt + Click).
        if (mouseButton == GestureMouseButton.Left && GetSpringZoomKey() is { } zoomKey)
        {
            Consider(ShortcutAction.ToolZoom, new CanvasGestureTrigger(zoomKey, WinModifiers.None, GestureMouseButton.Left));
        }

        return bestAction;
    }

    // ── Search ───────────────────────────────────────────────────────────────

    public IReadOnlyList<ShortcutAction> SearchActions(
        string? query,
        ShortcutCategory? category = null,
        bool customizedOnly = false,
        bool conflictsOnly = false)
    {
        string trimmed = (query ?? string.Empty).Trim();
        HashSet<ShortcutAction>? conflictSet = conflictsOnly ? GetConflictingActions() : null;
        var results = new List<ShortcutAction>(ShortcutActionMetadata.AllActions.Length);

        foreach (var action in ShortcutActionMetadata.AllActions)
        {
            if (category.HasValue && action.Category() != category.Value) continue;
            if (customizedOnly && !IsCustomized(action)) continue;
            if (conflictSet is not null && !conflictSet.Contains(action)) continue;

            if (trimmed.Length == 0)
            {
                results.Add(action);
                continue;
            }

            if (action.Title().Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                (action.Subtitle()?.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ?? false) ||
                action.Category().Title().Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                action.SearchAliases().Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                (GetDisplayString(action)?.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (GetBinding(action)?.GetAccessibilityDescription(action).Contains(trimmed, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                results.Add(action);
            }
        }

        return results;
    }

    // ── Internals & Atomic Serialization ─────────────────────────────────────

    private void SetOverride(ShortcutBinding? binding, ShortcutAction action)
    {
        var baseBinding = GetPresetBinding(action);
        if (Equals(binding, baseBinding))
        {
            _configuration.Overrides.Remove(action);
        }
        else if (binding is not null)
        {
            _configuration.Overrides[action] = BindingOverride.Bound(binding);
        }
        else
        {
            _configuration.Overrides[action] = BindingOverride.Unbound();
        }
    }

    private void SanitizeOverrides(ShortcutConfiguration config)
    {
        var presetMap = ShortcutPresets.BuildBindings(config.ActivePreset);
        var toRemove = new List<ShortcutAction>();
        foreach (var (action, ov) in config.Overrides)
        {
            presetMap.TryGetValue(action, out var baseBinding);
            if (ov.IsBound)
            {
                if (Validate(ov.Binding!, action) is not null || Equals(ov.Binding, baseBinding))
                    toRemove.Add(action);
            }
            else if (ov.IsUnbound)
            {
                if (baseBinding is null)
                    toRemove.Add(action);
            }
            else
            {
                toRemove.Add(action);
            }
        }
        foreach (var action in toRemove)
            config.Overrides.Remove(action);
    }

    private void RebuildCache()
    {
        var map = BuildResolvedBindings(_configuration);
        _resolvedBindings = map;

        var keys = new HashSet<WinScanKey>();
        foreach (var action in ShortcutActionMetadata.AllActions)
        {
            if (map.TryGetValue(action, out var b) && b.IsGesture && b.Gesture!.Value.Key is { } gk)
                keys.Add(gk);
        }
        if (GetSpringZoomKey() is { } zk)
            keys.Add(zk);
        _gestureTriggerKeys = keys;
    }

    private void SaveAndNotify()
    {
        RebuildCache();
        SaveToDisk(_storagePath, _configuration);
        Changed?.Invoke();
    }

    private static ShortcutConfiguration LoadFromDisk(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return new ShortcutConfiguration();
        try
        {
            string json = File.ReadAllText(path);
            var decoded = DeserializeConfiguration(json, strictImport: false, out bool futureVersion, out string? foreignPlatform);
            if (futureVersion || !string.IsNullOrEmpty(foreignPlatform) || decoded is null)
                return new ShortcutConfiguration();
            return decoded;
        }
        catch
        {
            return new ShortcutConfiguration();
        }
    }

    private static void SaveToDisk(string? path, ShortcutConfiguration config)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            string json = SerializeConfiguration(config);
            string temp = $"{path}.{Guid.NewGuid():N}.tmp";
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, new System.Text.UTF8Encoding(false)))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            // Never crash UI on transient I/O errors; keep in-memory state intact.
        }
    }

    // ── Wire JSON DTOs (camelCase action/preset IDs matching cross-platform schema) ──

    private static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed class WireKeyDto
    {
        public ushort ScanCode { get; set; }
        public bool Extended { get; set; }
        public byte Modifiers { get; set; }
        public string? KeyLabel { get; set; }
    }

    private sealed class WireGestureDto
    {
        public ushort? ScanCode { get; set; }
        public bool Extended { get; set; }
        public byte Modifiers { get; set; }
        public string? MouseButton { get; set; }
    }

    private sealed class WireBindingDto
    {
        public string Type { get; set; } = string.Empty;
        public WireKeyDto? Key { get; set; }
        public WireGestureDto? Gesture { get; set; }
    }

    private sealed class WireOverrideDto
    {
        public string State { get; set; } = string.Empty;
        public WireBindingDto? Binding { get; set; }
    }

    private sealed class WireConfigDto
    {
        public int? Version { get; set; }
        public string? Platform { get; set; }
        public string? ActivePreset { get; set; }
        public Dictionary<string, WireOverrideDto>? Overrides { get; set; }
        public bool? ResizeGestureAdjustsHardness { get; set; }
        public bool? DigitKeysSetOpacity { get; set; }
    }

    private static string SerializeConfiguration(ShortcutConfiguration config)
    {
        var dto = new WireConfigDto
        {
            Version = config.Version,
            Platform = config.Platform,
            ActivePreset = config.ActivePreset.WireId(),
            Overrides = new Dictionary<string, WireOverrideDto>(config.Overrides.Count, StringComparer.Ordinal),
            ResizeGestureAdjustsHardness = config.ResizeGestureAdjustsHardness,
            DigitKeysSetOpacity = config.DigitKeysSetOpacity,
        };

        foreach (var (action, ov) in config.Overrides.OrderBy(kv => kv.Key.WireId(), StringComparer.Ordinal))
        {
            dto.Overrides[action.WireId()] = new WireOverrideDto
            {
                State = ov.State,
                Binding = ov.IsBound ? ToWireBinding(ov.Binding!) : null,
            };
        }

        return JsonSerializer.Serialize(dto, WireJsonOptions);
    }

    private static WireBindingDto ToWireBinding(ShortcutBinding b) => b.IsKey
        ? new WireBindingDto
        {
            Type = "key",
            Key = new WireKeyDto
            {
                ScanCode = b.Key!.Value.ScanCode,
                Extended = b.Key.Value.Extended,
                Modifiers = (byte)b.Key.Value.Modifiers.StandardOnly(),
                KeyLabel = b.Key.Value.KeyLabel,
            },
        }
        : new WireBindingDto
        {
            Type = "gesture",
            Gesture = new WireGestureDto
            {
                ScanCode = b.Gesture!.Value.ScanCode,
                Extended = b.Gesture.Value.Extended,
                Modifiers = (byte)b.Gesture.Value.Modifiers.StandardOnly(),
                MouseButton = b.Gesture.Value.MouseButton.ToString().ToLowerInvariant(),
            },
        };

    private static ShortcutConfiguration? DeserializeConfiguration(
        string json,
        bool strictImport,
        out bool futureVersion,
        out string? foreignPlatform)
    {
        futureVersion = false;
        foreignPlatform = null;

        using var rawDoc = JsonDocument.Parse(json);
        if (rawDoc.RootElement.ValueKind != JsonValueKind.Object)
            throw new FormatException("Shortcut configuration root must be a JSON object.");

        var dto = JsonSerializer.Deserialize<WireConfigDto>(json, WireJsonOptions);
        if (dto is null || !dto.Version.HasValue)
            throw new FormatException("Missing required version field.");

        // Check future version BEFORE validating preset/overrides so v99 exports with future
        // preset names report the exact future-version error rather than "format invalid".
        if (dto.Version.Value > ShortcutConfiguration.CurrentVersion)
        {
            futureVersion = true;
            return null;
        }

        if (dto.Version.Value < 1)
            throw new FormatException($"Unsupported shortcut config version: {dto.Version.Value}");

        if (!string.IsNullOrEmpty(dto.Platform) &&
            !string.Equals(dto.Platform, ShortcutConfiguration.CurrentPlatform, StringComparison.OrdinalIgnoreCase))
        {
            foreignPlatform = dto.Platform;
            return null;
        }

        if (string.IsNullOrWhiteSpace(dto.ActivePreset) || dto.Overrides is null)
            throw new FormatException("Missing required shortcut configuration fields.");

        if (!ShortcutActionMetadata.TryParsePresetWireId(dto.ActivePreset, out var preset))
            throw new FormatException($"Unknown shortcut preset: {dto.ActivePreset}");

        // Reject duplicate action keys inside overrides atomically on JSON import (JsonSerializer
        // would otherwise let the last duplicate key win silently).
        if (strictImport &&
            rawDoc.RootElement.TryGetProperty("overrides", out var rawOverrides) &&
            rawOverrides.ValueKind == JsonValueKind.Object)
        {
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var prop in rawOverrides.EnumerateObject())
            {
                if (!seenKeys.Add(prop.Name))
                    throw new InvalidDataException($"快捷键配置文件的 overrides 中包含重复的动作键「{prop.Name}」，无法导入。");
            }
        }

        var config = new ShortcutConfiguration
        {
            Version = dto.Version.Value,
            Platform = ShortcutConfiguration.CurrentPlatform,
            ActivePreset = preset,
            ResizeGestureAdjustsHardness = dto.ResizeGestureAdjustsHardness ?? true,
            DigitKeysSetOpacity = dto.DigitKeysSetOpacity ?? true,
            Overrides = [],
        };

        foreach (var (wireAction, wireOv) in dto.Overrides)
        {
            if (wireOv is null) continue;

            // Forward-compatibility & B4.2 sanitization: strip unknown actions or malformed individual override entries.
            if (!ShortcutActionMetadata.TryParseActionWireId(wireAction, out var action))
                continue;

            if (string.Equals(wireOv.State, "unbound", StringComparison.Ordinal))
            {
                config.Overrides[action] = BindingOverride.Unbound();
            }
            else if (string.Equals(wireOv.State, "bound", StringComparison.Ordinal) &&
                     wireOv.Binding is not null &&
                     TryFromWireBinding(wireAction, wireOv.Binding, strictImport, out var binding))
            {
                config.Overrides[action] = BindingOverride.Bound(binding);
            }
        }

        return config;
    }

    private static bool TryFromWireBinding(
        string wireAction,
        WireBindingDto dto,
        bool strictImport,
        out ShortcutBinding binding)
    {
        if (string.Equals(dto.Type, "key", StringComparison.Ordinal) && dto.Key is { } k)
        {
            if ((k.Modifiers & ~0x0F) != 0)
            {
                if (strictImport)
                    throw new InvalidDataException($"快捷键「{wireAction}」包含无效的修饰键位掩码（{k.Modifiers}），无法导入。");
                binding = null!;
                return false;
            }

            binding = ShortcutBinding.FromKey(new WinKeyStroke(
                k.ScanCode,
                k.Extended,
                (WinModifiers)k.Modifiers,
                k.KeyLabel));
            return true;
        }

        if (string.Equals(dto.Type, "gesture", StringComparison.Ordinal) && dto.Gesture is { } g)
        {
            if ((g.Modifiers & ~0x0F) != 0)
            {
                if (strictImport)
                    throw new InvalidDataException($"画布手势「{wireAction}」包含无效的修饰键位掩码（{g.Modifiers}），无法导入。");
                binding = null!;
                return false;
            }

            if (!TryParseMouseButton(g.MouseButton, out var button))
            {
                if (strictImport)
                    throw new InvalidDataException($"画布手势「{wireAction}」包含无效的鼠标按键「{g.MouseButton ?? string.Empty}」，无法导入。");
                binding = null!;
                return false;
            }

            binding = ShortcutBinding.FromGesture(new CanvasGestureTrigger(
                g.ScanCode,
                g.Extended,
                (WinModifiers)g.Modifiers,
                button));
            return true;
        }

        binding = null!;
        return false;
    }

    private static bool TryParseMouseButton(string? raw, out GestureMouseButton button)
    {
        if (string.Equals(raw, "left", StringComparison.OrdinalIgnoreCase))
        {
            button = GestureMouseButton.Left;
            return true;
        }
        if (string.Equals(raw, "right", StringComparison.OrdinalIgnoreCase))
        {
            button = GestureMouseButton.Right;
            return true;
        }
        if (string.Equals(raw, "middle", StringComparison.OrdinalIgnoreCase))
        {
            button = GestureMouseButton.Middle;
            return true;
        }
        button = default;
        return false;
    }
}
