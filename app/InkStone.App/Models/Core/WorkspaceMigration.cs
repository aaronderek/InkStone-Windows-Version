using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using InkStone.App.Native;

namespace InkStone.App.Models;

public sealed class SavedBrushGrain
{
    [JsonPropertyName("intensity")]
    public float Intensity { get; set; } = 0.94f;

    [JsonPropertyName("size")]
    public float Size { get; set; } = 1f;
}

public sealed class SavedBrushProfile
{
    [JsonPropertyName("tipShape")]
    public InkBrushTipShape TipShape { get; set; }

    [JsonPropertyName("hardness")]
    public float Hardness { get; set; }

    [JsonPropertyName("roundness")]
    public float Roundness { get; set; } = 1f;

    [JsonPropertyName("angle")]
    public float Angle { get; set; }

    [JsonPropertyName("followDirection")]
    public bool FollowDirection { get; set; }

    [JsonPropertyName("spacing")]
    public float Spacing { get; set; } = 0.10f;

    [JsonPropertyName("flow")]
    public float Flow { get; set; } = 0.94f;

    [JsonPropertyName("pressureSizeEnabled")]
    public bool PressureSizeEnabled { get; set; } = true;

    [JsonPropertyName("sizePressureMin")]
    public float SizePressureMin { get; set; } = 0.16f;

    [JsonPropertyName("sizePressureCurve")]
    public float SizePressureCurve { get; set; } = 0.68f;

    [JsonPropertyName("pressureFlowEnabled")]
    public bool PressureFlowEnabled { get; set; }

    [JsonPropertyName("flowPressureMin")]
    public float FlowPressureMin { get; set; } = 1f;

    [JsonPropertyName("flowPressureCurve")]
    public float FlowPressureCurve { get; set; } = 1f;

    [JsonPropertyName("tiltEnabled")]
    public bool TiltEnabled { get; set; }

    [JsonPropertyName("smoothing")]
    public float Smoothing { get; set; }

    [JsonPropertyName("predictionMs")]
    public byte? PredictionMs { get; set; }

    [JsonPropertyName("predictionHorizonMs")]
    public byte? PredictionHorizonMs { get; set; }

    [JsonPropertyName("pressureOpacityEnabled")]
    public bool? PressureOpacityEnabled { get; set; }

    [JsonPropertyName("opacityUsesPressure")]
    public bool? OpacityUsesPressure { get; set; }

    [JsonPropertyName("charcoalGrain")]
    public SavedBrushGrain? CharcoalGrain { get; set; }

    public InkBrushProfile ToNative() => new()
    {
        TipShape = TipShape,
        Hardness = Math.Clamp(Hardness, 0f, 1f),
        Roundness = Math.Clamp(Roundness, 0.10f, 1f),
        Angle = Angle,
        IsFollowDirection = FollowDirection,
        Spacing = Math.Clamp(Spacing, 0.02f, 1.50f),
        Flow = Math.Clamp(Flow, 0.01f, 1f),
        IsPressureSizeEnabled = PressureSizeEnabled,
        SizePressureMin = Math.Clamp(SizePressureMin, 0f, 1f),
        SizePressureCurve = Math.Clamp(SizePressureCurve, 0.4f, 2.2f),
        IsPressureFlowEnabled = PressureFlowEnabled,
        FlowPressureMin = Math.Clamp(FlowPressureMin, 0f, 1f),
        FlowPressureCurve = Math.Clamp(FlowPressureCurve, 0.4f, 2.2f),
        IsTiltEnabled = TiltEnabled,
        IsPressureOpacityEnabled = PressureOpacityEnabled ?? OpacityUsesPressure ?? false,
        Smoothing = Math.Clamp(Smoothing, 0f, 1f),
        PredictionMs = Math.Min(PredictionMs ?? PredictionHorizonMs ?? (byte)0, (byte)24),
        GrainIntensity = Math.Clamp(CharcoalGrain?.Intensity ?? 0.94f, 0f, 1f),
        GrainSize = Math.Clamp(CharcoalGrain?.Size ?? 1f, 1f, 4f),
    };

    public static SavedBrushProfile FromNative(in InkBrushProfile p) => new()
    {
        TipShape = p.TipShape,
        Hardness = p.Hardness,
        Roundness = p.Roundness,
        Angle = p.Angle,
        FollowDirection = p.IsFollowDirection,
        Spacing = p.Spacing,
        Flow = p.Flow,
        PressureSizeEnabled = p.IsPressureSizeEnabled,
        SizePressureMin = p.SizePressureMin,
        SizePressureCurve = p.SizePressureCurve,
        PressureFlowEnabled = p.IsPressureFlowEnabled,
        FlowPressureMin = p.FlowPressureMin,
        FlowPressureCurve = p.FlowPressureCurve,
        TiltEnabled = p.IsTiltEnabled,
        Smoothing = p.Smoothing,
        PredictionMs = p.PredictionMs > 0 ? p.PredictionMs : null,
        PressureOpacityEnabled = p.IsPressureOpacityEnabled ? true : null,
        CharcoalGrain = new SavedBrushGrain { Intensity = p.GrainIntensity, Size = p.GrainSize },
    };
}

public sealed class SavedBrushRecipe
{
    [JsonPropertyName("brush")]
    public InkBrushFamily? Brush { get; set; }

    [JsonPropertyName("size")]
    public float? Size { get; set; }

    [JsonPropertyName("opacity")]
    public float? Opacity { get; set; }

    [JsonPropertyName("pigment")]
    public bool? Pigment { get; set; }

    [JsonPropertyName("profile")]
    public SavedBrushProfile? Profile { get; set; }

    public BrushRecipeModel ApplyOver(BrushRecipeModel baseline) => new()
    {
        Family = Brush ?? baseline.Family,
        Size = Size.HasValue ? Math.Clamp(Size.Value, 1f, 512f) : baseline.Size,
        Opacity = Opacity.HasValue ? Math.Clamp(Opacity.Value, 0.01f, 1f) : baseline.Opacity,
        Pigment = Pigment ?? baseline.Pigment,
        Profile = Profile != null ? Profile.ToNative() : baseline.Profile,
    };

    public static SavedBrushRecipe FromModel(BrushRecipeModel model) => new()
    {
        Brush = model.Family,
        Size = model.Size,
        Opacity = model.Opacity,
        Pigment = model.Pigment,
        Profile = SavedBrushProfile.FromNative(model.Profile),
    };
}

public sealed class WorkspaceStateModel
{
    public InkLiquifyMode LiquifyMode { get; set; }
    public int LiquifyDiameter { get; set; } = 180;

    [JsonPropertyName("currentBrush")]
    public string CurrentBrush { get; set; } = BrushDefaults.DefaultBrushPresetId;

    [JsonPropertyName("edits")]
    public Dictionary<string, SavedBrushRecipe>? Edits { get; set; }

    // Legacy v1.1.x eraser parameters, retained read-only for one-time lossless migration.
    [JsonPropertyName("eraser")]
    public LegacyEraserSettings? Eraser { get; set; }

    [JsonPropertyName("currentEraserBrush")]
    public string? CurrentEraserBrush { get; set; }

    [JsonPropertyName("eraserEdits")]
    public Dictionary<string, SavedBrushRecipe>? EraserEdits { get; set; }

    [JsonPropertyName("transparentSlot")]
    public string? TransparentSlot { get; set; }

    [JsonPropertyName("swappedFromTransparentBG")]
    public bool? SwappedFromTransparentBG { get; set; }

    [JsonPropertyName("eyedropperSampleSource")]
    public string? EyedropperSampleSource { get; set; }

    [JsonPropertyName("brushSmoothing")]
    public float? BrushSmoothing { get; set; }

    [JsonPropertyName("brushPredictionMs")]
    public byte? BrushPredictionMs { get; set; }

    [JsonPropertyName("foregroundHex")]
    public string ForegroundHex { get; set; } = "#364D56";

    [JsonPropertyName("backgroundHex")]
    public string BackgroundHex { get; set; } = "#FFFFFF";

    [JsonPropertyName("recentHex")]
    public List<string> RecentHex { get; set; } = [];

    [JsonPropertyName("customPaletteHex")]
    public List<string> CustomPaletteHex { get; set; } = [];

    [JsonPropertyName("sidebarVisible")]
    public bool SidebarVisible { get; set; } = true;

    [JsonPropertyName("sidebarWidth")]
    public double SidebarWidth { get; set; } = 304;

    [JsonPropertyName("inspectorSplitRatio")]
    public double InspectorSplitRatio { get; set; } = WorkspaceMigration.DefaultInspectorSplitRatio;

    [JsonPropertyName("showsLibrary")]
    public bool ShowsLibrary { get; set; }

    [JsonPropertyName("paletteExpanded")]
    public bool PaletteExpanded { get; set; } = true;

    [JsonPropertyName("paletteIndex")]
    public int PaletteIndex { get; set; }

    [JsonPropertyName("colorMode")]
    public int ColorMode { get; set; }

    [JsonPropertyName("expandedBrushGroups")]
    public List<int>? ExpandedBrushGroups { get; set; }
}

public sealed record NormalizedWorkspaceUiState(
    HashSet<InkBrushPresetGroup> ExpandedBrushGroups,
    IReadOnlyList<string> RecentHex,
    IReadOnlyList<string> CustomPaletteHex,
    double InspectorSplitRatio);

public sealed record NormalizedWorkspaceResult(
    string SelectedBrushPresetId,
    string SelectedEraserPresetId,
    Dictionary<string, BrushRecipeModel> BrushEdits,
    Dictionary<string, BrushRecipeModel> EraserEdits,
    InkTransparentSlot TransparentSlot,
    bool SwappedFromTransparentBG,
    InkEyedropperSampleSource EyedropperSampleSource);

/// <summary>
/// One-time v1.1.x EraserSettings migration & deserialization invariant normalization.
/// </summary>
public static class WorkspaceMigration
{
    public const double DefaultInspectorSplitRatio = 0.5;
    public const double MinInspectorSplitRatio = 0.25;
    public const double MaxInspectorSplitRatio = 0.75;

    public static readonly InkBrushPresetGroup[] DefaultExpandedBrushGroups =
    [
        InkBrushPresetGroup.Painting,
        InkBrushPresetGroup.Sketching,
        InkBrushPresetGroup.Texture,
        InkBrushPresetGroup.Custom,
    ];

    /// <summary>
    /// Normalizes persisted UI workspace fields (null-safe collections, all-collapsed brush-group
    /// preservation vs missing/corrupt fallback, and bounded inspector split ratio).
    /// </summary>
    public static NormalizedWorkspaceUiState NormalizeWorkspaceState(WorkspaceStateModel state)
    {
        ArgumentNullException.ThrowIfNull(state);

        return new NormalizedWorkspaceUiState(
            ExpandedBrushGroups: NormalizeExpandedBrushGroups(state.ExpandedBrushGroups),
            RecentHex: NormalizeStringList(state.RecentHex),
            CustomPaletteHex: NormalizeStringList(state.CustomPaletteHex),
            InspectorSplitRatio: NormalizeInspectorSplitRatio(state.InspectorSplitRatio));
    }

    /// <summary>
    /// Restores brush-library group expansion state:
    /// - <see langword="null"/> (omitted or JSON null) keeps all four default groups expanded.
    /// - Explicit empty list <c>[]</c> preserves the user's all-collapsed choice.
    /// - Non-empty list keeps valid distinct enum values; if every entry is unknown/corrupt,
    ///   falls back to all four default groups.
    /// </summary>
    public static HashSet<InkBrushPresetGroup> NormalizeExpandedBrushGroups(IReadOnlyCollection<int>? rawGroups)
    {
        if (rawGroups is null)
            return [.. DefaultExpandedBrushGroups];

        if (rawGroups.Count == 0)
            return [];

        var valid = new HashSet<InkBrushPresetGroup>();
        foreach (int raw in rawGroups)
        {
            var group = (InkBrushPresetGroup)raw;
            if (Enum.IsDefined(group))
                valid.Add(group);
        }

        return valid.Count > 0 ? valid : [.. DefaultExpandedBrushGroups];
    }

    /// <summary>
    /// Clamps <c>InspectorSplitRatio</c> to [0.25, 0.75], falling back to 0.5 when non-positive or non-finite.
    /// </summary>
    public static double NormalizeInspectorSplitRatio(double ratio)
    {
        if (!double.IsFinite(ratio) || ratio <= 0.0)
            return DefaultInspectorSplitRatio;
        return Math.Clamp(ratio, MinInspectorSplitRatio, MaxInspectorSplitRatio);
    }

    private static IReadOnlyList<string> NormalizeStringList(List<string>? raw)
    {
        if (raw is null || raw.Count == 0)
            return [];

        var clean = new List<string>(raw.Count);
        foreach (string? item in raw)
        {
            if (!string.IsNullOrWhiteSpace(item))
                clean.Add(item);
        }
        return clean;
    }

    public static NormalizedWorkspaceResult NormalizeAndMigrate(
        WorkspaceStateModel state,
        Func<string, BrushRecipeModel?> presetBaselineLookup)
    {
        string brushId = !string.IsNullOrWhiteSpace(state.CurrentBrush) && presetBaselineLookup(state.CurrentBrush) != null
            ? state.CurrentBrush
            : BrushDefaults.DefaultBrushPresetId;

        var brushEdits = new Dictionary<string, BrushRecipeModel>(StringComparer.Ordinal);
        if (state.Edits != null)
        {
            foreach (var (id, saved) in state.Edits)
            {
                if (presetBaselineLookup(id) is { } baseRecipe)
                {
                    var applied = saved.ApplyOver(baseRecipe);
                    if (applied != baseRecipe) brushEdits[id] = applied;
                }
            }
        }

        // Legacy v1.1.x brush smoothing/prediction fields migrate once on upgrade if not already overridden
        if (state.CurrentEraserBrush == null &&
            (state.BrushSmoothing.HasValue || state.BrushPredictionMs.HasValue) &&
            !brushEdits.ContainsKey(brushId) &&
            presetBaselineLookup(brushId) is { } activeBrushBase)
        {
            var profile = activeBrushBase.Profile;
            if (state.BrushSmoothing is { } s) profile.Smoothing = Math.Clamp(s, 0f, 1f);
            if (state.BrushPredictionMs is { } p) profile.PredictionMs = Math.Min(p, (byte)24);
            var updated = activeBrushBase with { Profile = profile };
            if (updated != activeBrushBase) brushEdits[brushId] = updated;
        }

        var eraserEdits = new Dictionary<string, BrushRecipeModel>(StringComparer.Ordinal);
        string eraserId;

        if (state.CurrentEraserBrush == null)
        {
            // One-time v1.1.x migration
            eraserId = BrushDefaults.DefaultEraserPresetId;
            if (state.Eraser != null)
            {
                var migrated = state.Eraser.ToRecipe();
                var defaultBaseline = BrushDefaults.DefaultHardRoundEraserRecipe;
                if (migrated != defaultBaseline)
                {
                    eraserEdits[eraserId] = migrated;
                }
            }
        }
        else
        {
            // Already v1.2.0+: ignore legacy state.Eraser field completely
            eraserId = presetBaselineLookup(state.CurrentEraserBrush) != null
                ? state.CurrentEraserBrush
                : BrushDefaults.DefaultEraserPresetId;

            if (state.EraserEdits != null)
            {
                foreach (var (id, saved) in state.EraserEdits)
                {
                    if (presetBaselineLookup(id) is { } presetRecipe)
                    {
                        var baseline = BrushDefaults.DefaultEraserRecipeFor(id, presetRecipe);
                        var applied = saved.ApplyOver(baseline);
                        if (applied != baseline)
                        {
                            eraserEdits[id] = applied;
                        }
                    }
                }
            }
        }

        InkTransparentSlot slot = TransparentSlotExtensions.ParseTransparentSlot(state.TransparentSlot);
        bool swapped = slot == InkTransparentSlot.Foreground && state.SwappedFromTransparentBG == true;
        InkEyedropperSampleSource sampleSource = TransparentSlotExtensions.ParseEyedropperSampleSource(state.EyedropperSampleSource);

        return new NormalizedWorkspaceResult(
            brushId,
            eraserId,
            brushEdits,
            eraserEdits,
            slot,
            swapped,
            sampleSource);
    }
}
