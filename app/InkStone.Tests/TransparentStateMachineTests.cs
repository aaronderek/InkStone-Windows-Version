using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using InkStone.App.Models;
using InkStone.App.Native;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InkStone.Tests;

[TestClass]
public sealed unsafe class TransparentStateMachineTests
{
    private static string ResolveFixturePath()
    {
        string baseDir = AppContext.BaseDirectory;
        string localCopy = Path.Combine(baseDir, "Fixtures", "transparent-state-machine.json");
        if (File.Exists(localCopy)) return localCopy;

        string? dir = baseDir;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string direct = Path.Combine(dir, "app", "InkStone.Tests", "Fixtures", "transparent-state-machine.json");
            if (File.Exists(direct)) return direct;

            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new FileNotFoundException("Could not locate fixtures/transparent-state-machine.json.");
    }

    private static JsonDocument LoadFixture() => JsonDocument.Parse(File.ReadAllText(ResolveFixturePath()));

    private static RgbColor ParseHex(string hex)
    {
        Assert.IsTrue(RgbColor.TryParseHex(hex, out var color), $"Invalid hex color '{hex}'");
        return color;
    }

    private static bool ColorClose(RgbColor? actual, RgbColor expected, float tol = 0.03f) =>
        actual is { } a &&
        MathF.Abs(a.R - expected.R) <= tol &&
        MathF.Abs(a.G - expected.G) <= tol &&
        MathF.Abs(a.B - expected.B) <= tol;

    [TestMethod]
    public void FixtureSchemaAndVectorCount_IsExactly64AndMatchesDefaults()
    {
        using var doc = LoadFixture();
        var root = doc.RootElement;

        Assert.AreEqual("1.2.0", root.GetProperty("schemaVersion").GetString());

        int transitions = root.GetProperty("stateMachineTransitions").GetArrayLength();
        int workflows = root.GetProperty("multiStepWorkflows").GetArrayLength();
        int alphaLock = root.GetProperty("alphaLockMatrix").GetArrayLength();
        int gradients = root.GetProperty("gradientStopMatrix").GetArrayLength();
        int migration = root.GetProperty("legacyEraserMigrationVectors").GetArrayLength();
        int sampling = root.GetProperty("sampleCurrentLayerMatrix").GetArrayLength();

        Assert.AreEqual(24, transitions);
        Assert.AreEqual(2, workflows);
        Assert.AreEqual(14, alphaLock);
        Assert.AreEqual(4, gradients);
        Assert.AreEqual(4, migration);
        Assert.AreEqual(16, sampling);
        Assert.AreEqual(64, transitions + workflows + alphaLock + gradients + migration + sampling);

        // Verify defaults block matches C# core defaults (including flow == 0.94!)
        var defaults = root.GetProperty("defaults");
        Assert.AreEqual(defaults.GetProperty("foreground").GetString(), ColorContext4.DefaultPainting.Foreground.Hex);
        Assert.AreEqual(defaults.GetProperty("background").GetString(), ColorContext4.DefaultPainting.Background.Hex);
        Assert.AreEqual(defaults.GetProperty("transparentSlot").GetString(), ColorContext4.DefaultPainting.TransparentSlot.ToWireString());
        Assert.AreEqual(defaults.GetProperty("swappedFromTransparentBG").GetBoolean(), ColorContext4.DefaultPainting.SwappedFromTransparentBG);
        string actualBrushPresetId = BrushDefaults.DefaultBrushPresetId;
        string actualEraserPresetId = BrushDefaults.DefaultEraserPresetId;
        Assert.AreEqual(defaults.GetProperty("defaultBrushPresetId").GetString(), actualBrushPresetId);
        Assert.AreEqual(defaults.GetProperty("defaultEraserPresetId").GetString(), actualEraserPresetId);

        var defEraser = defaults.GetProperty("defaultEraserRecipe");
        var csEraser = BrushDefaults.DefaultHardRoundEraserRecipe;
        Assert.AreEqual(InkBrushFamily.Hard, csEraser.Family);
        Assert.AreEqual(InkBrushTipShape.Round, csEraser.Profile.TipShape);
        Assert.AreEqual((float)defEraser.GetProperty("size").GetDouble(), csEraser.Size, 1e-4f);
        Assert.AreEqual((float)defEraser.GetProperty("opacity").GetDouble(), csEraser.Opacity, 1e-4f);
        Assert.AreEqual((float)defEraser.GetProperty("hardness").GetDouble(), csEraser.Profile.Hardness, 1e-4f);
        Assert.AreEqual((float)defEraser.GetProperty("roundness").GetDouble(), csEraser.Profile.Roundness, 1e-4f);
        Assert.AreEqual((float)defEraser.GetProperty("spacing").GetDouble(), csEraser.Profile.Spacing, 1e-4f);
        Assert.AreEqual((float)defEraser.GetProperty("flow").GetDouble(), csEraser.Profile.Flow, 1e-4f);
        Assert.AreEqual(0.94f, csEraser.Profile.Flow, 1e-5f);
        Assert.AreEqual(defEraser.GetProperty("pressureSizeEnabled").GetBoolean(), csEraser.Profile.IsPressureSizeEnabled);
        Assert.AreEqual((float)defEraser.GetProperty("sizePressureMin").GetDouble(), csEraser.Profile.SizePressureMin, 1e-4f);
        Assert.AreEqual((float)defEraser.GetProperty("sizePressureCurve").GetDouble(), csEraser.Profile.SizePressureCurve, 1e-4f);
        Assert.AreEqual(defEraser.GetProperty("pressureOpacityEnabled").GetBoolean(), csEraser.Profile.IsPressureOpacityEnabled);
        Assert.AreEqual(defEraser.GetProperty("pressureFlowEnabled").GetBoolean(), csEraser.Profile.IsPressureFlowEnabled);
        Assert.AreEqual(defEraser.GetProperty("tiltEnabled").GetBoolean(), csEraser.Profile.IsTiltEnabled);
        Assert.AreEqual((float)defEraser.GetProperty("smoothing").GetDouble(), csEraser.Profile.Smoothing, 1e-4f);
        Assert.AreEqual(defEraser.GetProperty("predictionMs").GetInt32(), (int)csEraser.Profile.PredictionMs);
    }

    // ── Vectors 1–24: stateMachineTransitions ────────────────────────────────
    [TestMethod]
    public void StateMachineTransitions_All24VectorsPass()
    {
        using var doc = LoadFixture();
        int count = 0;

        foreach (var v in doc.RootElement.GetProperty("stateMachineTransitions").EnumerateArray())
        {
            count++;
            string id = v.GetProperty("id").GetString()!;
            string action = v.GetProperty("action").GetString()!;
            var before = v.GetProperty("before");
            var after = v.GetProperty("after");

            var state = new TransparentColorState();
            List<RgbColor>? initialRecent = null;
            if (before.TryGetProperty("recent", out var recEl))
            {
                initialRecent = recEl.EnumerateArray().Select(e => ParseHex(e.GetString()!)).ToList();
            }

            state.LoadNormalized(
                ParseHex(before.GetProperty("fg").GetString()!),
                ParseHex(before.GetProperty("bg").GetString()!),
                TransparentSlotExtensions.ParseTransparentSlot(before.GetProperty("transparentSlot").GetString()),
                before.GetProperty("swappedFromTransparentBG").GetBoolean(),
                editingMask: before.GetProperty("editingMask").GetBoolean(),
                recentColors: initialRecent);

            ColorTransitionResult result = action switch
            {
                "C" => state.ToggleTransparentInk(),
                "X" => state.SwapColors(),
                "D" => state.ResetDefaultColors(),
                "setBgTransparent" => state.SetBackgroundTransparent(
                    v.GetProperty("params").GetProperty("enabled").GetBoolean(),
                    v.GetProperty("params").TryGetProperty("swapKeyDisplay", out var sk) && sk.ValueKind == JsonValueKind.String
                        ? sk.GetString()
                        : null),
                "pickColor" => state.SetForegroundColor(
                    ParseHex(v.GetProperty("params").GetProperty("color").GetString()!),
                    v.GetProperty("params").GetProperty("remember").GetBoolean()),
                "rememberColor" => new ColorTransitionResult(
                    Toast: null,
                    Changed: state.RememberCurrentColor(),
                    RecordedHistoryColor: null),
                "setWillowMode" => state.OnSetWillowMode(
                    string.Equals(v.GetProperty("params").GetProperty("mode").GetString(), "fill", StringComparison.OrdinalIgnoreCase)
                        ? InkWillowMode.Fill
                        : InkWillowMode.Erase),
                _ => throw new AssertFailedException($"Unknown transition action '{action}' in vector '{id}'"),
            };

            Assert.AreEqual(after.GetProperty("fg").GetString(), state.Foreground.Hex, $"[{id}] fg mismatch");
            Assert.AreEqual(after.GetProperty("bg").GetString(), state.Background.Hex, $"[{id}] bg mismatch");
            Assert.AreEqual(after.GetProperty("transparentSlot").GetString(), state.TransparentSlot.ToWireString(), $"[{id}] transparentSlot mismatch");
            Assert.AreEqual(after.GetProperty("swappedFromTransparentBG").GetBoolean(), state.SwappedFromTransparentBG, $"[{id}] swappedFromTransparentBG mismatch");

            if (after.TryGetProperty("recent", out var expectedRecentEl))
            {
                var expectedRecent = expectedRecentEl.EnumerateArray().Select(e => e.GetString()!).ToArray();
                var actualRecent = state.RecentColors.Select(c => c.Hex).ToArray();
                CollectionAssert.AreEqual(expectedRecent, actualRecent, $"[{id}] recent history mismatch");
            }

            if (v.TryGetProperty("toast", out var toastEl))
            {
                string? expectedToast = toastEl.ValueKind == JsonValueKind.Null ? null : toastEl.GetString();
                Assert.AreEqual(expectedToast, result.Toast, $"[{id}] toast mismatch");
            }

            if (v.TryGetProperty("recordsHistoryColor", out var histEl))
            {
                string expectedHist = histEl.GetString()!;
                Assert.IsNotNull(result.RecordedHistoryColor, $"[{id}] expected history color {expectedHist}");
                Assert.AreEqual(expectedHist, result.RecordedHistoryColor.Value.Hex, $"[{id}] recorded history color mismatch");
                Assert.AreEqual(expectedHist, state.RecentColors[0].Hex, $"[{id}] recent[0] mismatch");
            }

            if (v.TryGetProperty("ui", out var ui))
            {
                Assert.AreEqual(ui.GetProperty("isTransparentForeground").GetBoolean(), state.IsTransparentForeground, $"[{id}] ui.isTransparentForeground");
                Assert.AreEqual(ui.GetProperty("isTransparentBackground").GetBoolean(), state.IsTransparentBackground, $"[{id}] ui.isTransparentBackground");
                Assert.AreEqual(ui.GetProperty("hexDisplay").GetString(), state.HexDisplay, $"[{id}] ui.hexDisplay");
                Assert.AreEqual(ui.GetProperty("wheelDimmed").GetBoolean(), state.WheelDimmed, $"[{id}] ui.wheelDimmed");
                Assert.AreEqual(ui.GetProperty("addSwatchEnabled").GetBoolean(), state.AddSwatchEnabled, $"[{id}] ui.addSwatchEnabled");
                Assert.AreEqual(ui.GetProperty("brushBottomEraseChecked").GetBoolean(), state.BrushBottomEraseChecked, $"[{id}] ui.brushBottomEraseChecked");
                Assert.AreEqual(ui.GetProperty("brushBottomPigmentEnabled").GetBoolean(), state.BrushBottomPigmentEnabled, $"[{id}] ui.brushBottomPigmentEnabled");
                Assert.AreEqual(ui.GetProperty("brushCursorDashed").GetBoolean(), state.IsBrushCursorDashed(InkTool.Brush), $"[{id}] ui.brushCursorDashed");
            }
        }

        Assert.AreEqual(24, count);
    }

    // ── Vectors 25–26: multiStepWorkflows ────────────────────────────────────
    [TestMethod]
    public void MultiStepWorkflows_All2VectorsPass()
    {
        using var doc = LoadFixture();
        int count = 0;

        foreach (var wf in doc.RootElement.GetProperty("multiStepWorkflows").EnumerateArray())
        {
            count++;
            string id = wf.GetProperty("id").GetString()!;
            var initial = wf.GetProperty("initial");
            bool pigment = initial.TryGetProperty("pigment", out var pigEl) ? pigEl.GetBoolean() : true;
            InkTool tool = InkTool.Brush;

            var state = new TransparentColorState();
            state.LoadNormalized(
                ParseHex(initial.GetProperty("fg").GetString()!),
                ParseHex(initial.GetProperty("bg").GetString()!),
                TransparentSlotExtensions.ParseTransparentSlot(initial.GetProperty("transparentSlot").GetString()),
                initial.GetProperty("swappedFromTransparentBG").GetBoolean(),
                editingMask: initial.GetProperty("editingMask").GetBoolean());

            int stepIndex = 0;
            foreach (var step in wf.GetProperty("steps").EnumerateArray())
            {
                stepIndex++;
                string op = step.GetProperty("op").GetString()!;
                switch (op)
                {
                    case "toggleBackgroundTransparent":
                        state.ToggleBackgroundTransparent("X");
                        break;
                    case "X":
                        state.SwapColors();
                        break;
                    case "C":
                        state.ToggleTransparentInk();
                        break;
                    case "pickColor":
                        state.SetForegroundColor(ParseHex(step.GetProperty("color").GetString()!), remember: true);
                        break;
                    case "enterMask":
                        Assert.IsTrue(state.SyncEditingMask(true), $"[{id} step {stepIndex}] enterMask must trigger plane switch");
                        break;
                    case "exitMask":
                        Assert.IsTrue(state.SyncEditingMask(false), $"[{id} step {stepIndex}] exitMask must trigger plane switch");
                        break;
                    default:
                        throw new AssertFailedException($"Unknown workflow op '{op}' in '{id}'");
                }

                var expect = step.GetProperty("expect");
                if (expect.TryGetProperty("editingMask", out var em))
                    Assert.AreEqual(em.GetBoolean(), state.IsEditingMask, $"[{id} step {stepIndex}] editingMask");
                if (expect.TryGetProperty("fg", out var fg))
                    Assert.AreEqual(fg.GetString(), state.Foreground.Hex, $"[{id} step {stepIndex}] fg");
                if (expect.TryGetProperty("bg", out var bg))
                    Assert.AreEqual(bg.GetString(), state.Background.Hex, $"[{id} step {stepIndex}] bg");
                if (expect.TryGetProperty("transparentSlot", out var ts))
                    Assert.AreEqual(ts.GetString(), state.TransparentSlot.ToWireString(), $"[{id} step {stepIndex}] transparentSlot");
                if (expect.TryGetProperty("swappedFromTransparentBG", out var sw))
                    Assert.AreEqual(sw.GetBoolean(), state.SwappedFromTransparentBG, $"[{id} step {stepIndex}] swappedFromTransparentBG");
                if (expect.TryGetProperty("brushBottomEraseChecked", out var ec))
                    Assert.AreEqual(ec.GetBoolean(), state.BrushBottomEraseChecked, $"[{id} step {stepIndex}] brushBottomEraseChecked");
                if (expect.TryGetProperty("brushBottomPigmentEnabled", out var pe))
                    Assert.AreEqual(pe.GetBoolean(), state.BrushBottomPigmentEnabled, $"[{id} step {stepIndex}] brushBottomPigmentEnabled");
                if (expect.TryGetProperty("brushBottomPigmentChecked", out var pc))
                    Assert.AreEqual(pc.GetBoolean(), state.IsBrushBottomPigmentChecked(pigment), $"[{id} step {stepIndex}] brushBottomPigmentChecked");
                if (expect.TryGetProperty("brushCursorDashed", out var cd))
                    Assert.AreEqual(cd.GetBoolean(), state.IsBrushCursorDashed(tool), $"[{id} step {stepIndex}] brushCursorDashed");

                if (expect.TryGetProperty("persistedWorkspaceColors", out var pwc))
                {
                    var persisted = state.PersistedPaintingColors;
                    Assert.AreEqual(pwc.GetProperty("fg").GetString(), persisted.Foreground.Hex, $"[{id} step {stepIndex}] persisted.fg");
                    Assert.AreEqual(pwc.GetProperty("bg").GetString(), persisted.Background.Hex, $"[{id} step {stepIndex}] persisted.bg");
                    Assert.AreEqual(pwc.GetProperty("transparentSlot").GetString(), persisted.TransparentSlot.ToWireString(), $"[{id} step {stepIndex}] persisted.slot");
                    Assert.AreEqual(pwc.GetProperty("swappedFromTransparentBG").GetBoolean(), persisted.SwappedFromTransparentBG, $"[{id} step {stepIndex}] persisted.swapped");
                }
            }
        }

        Assert.AreEqual(2, count);
    }

    // ── Vectors 27–40: alphaLockMatrix (14 vectors) ──────────────────────────
    [TestMethod]
    public void AlphaLockMatrix_All14VectorsPass()
    {
        using var doc = LoadFixture();
        int count = 0;

        foreach (var v in doc.RootElement.GetProperty("alphaLockMatrix").EnumerateArray())
        {
            count++;
            string id = v.GetProperty("id").GetString()!;
            bool alphaLock = v.GetProperty("alphaLock").GetBoolean();
            bool editingMask = v.GetProperty("editingMask").GetBoolean();

            AlphaLockDecision decision;
            if (v.TryGetProperty("tool", out var toolEl))
            {
                string toolName = toolEl.GetString()!;
                decision = toolName switch
                {
                    "brush" => AlphaLockPolicy.EvaluateBrushOrEraser(
                        InkTool.Brush,
                        v.GetProperty("transparentForeground").GetBoolean(),
                        alphaLock,
                        editingMask,
                        settingsPigment: true),
                    "eraser" => AlphaLockPolicy.EvaluateBrushOrEraser(
                        InkTool.Eraser,
                        v.GetProperty("transparentForeground").GetBoolean(),
                        alphaLock,
                        editingMask,
                        settingsPigment: true),
                    "willow" => AlphaLockPolicy.EvaluateWillow(
                        string.Equals(v.GetProperty("willowEffectiveMode").GetString(), "erase", StringComparison.OrdinalIgnoreCase)
                            ? InkWillowMode.Erase
                            : InkWillowMode.Fill,
                        alphaLock,
                        editingMask),
                    "bucket" => AlphaLockPolicy.EvaluateBucket(
                        v.GetProperty("transparentForeground").GetBoolean(),
                        alphaLock,
                        editingMask),
                    _ => throw new AssertFailedException($"Unknown tool '{toolName}' in '{id}'"),
                };
            }
            else
            {
                string cmd = v.GetProperty("command").GetString()!;
                bool slotTransparent = cmd == "editFillForeground"
                    ? v.GetProperty("transparentForeground").GetBoolean()
                    : v.GetProperty("transparentBackground").GetBoolean();
                decision = AlphaLockPolicy.EvaluateEditFill(slotTransparent, alphaLock, editingMask);
            }

            Assert.AreEqual(v.GetProperty("allowed").GetBoolean(), decision.Allowed, $"[{id}] allowed");

            if (v.TryGetProperty("toast", out var toastEl))
            {
                string? expectedToast = toastEl.ValueKind == JsonValueKind.Null ? null : toastEl.GetString();
                Assert.AreEqual(expectedToast, decision.Toast, $"[{id}] toast");
            }

            if (v.TryGetProperty("gpuFlags", out var gf))
            {
                Assert.AreEqual(gf.GetProperty("alphaLocked").GetBoolean(), decision.AlphaLockedFlag, $"[{id}] gpuFlags.alphaLocked");
                Assert.AreEqual(gf.GetProperty("erasing").GetBoolean(), decision.ErasingFlag, $"[{id}] gpuFlags.erasing");
                if (gf.TryGetProperty("pigment", out var pig))
                {
                    if (pig.ValueKind == JsonValueKind.True || pig.ValueKind == JsonValueKind.False)
                    {
                        Assert.AreEqual(pig.GetBoolean(), decision.PigmentFlag, $"[{id}] gpuFlags.pigment");
                    }
                    else
                    {
                        // "settings.pigment"
                        Assert.AreEqual(true, decision.PigmentFlag, $"[{id}] gpuFlags.pigment (settings.pigment)");
                    }
                }
            }

            if (v.TryGetProperty("skipsEmptyTiles", out var se))
                Assert.AreEqual(se.GetBoolean(), decision.SkipsEmptyTiles, $"[{id}] skipsEmptyTiles");
            if (v.TryGetProperty("effectiveColorOverride", out var eco))
                Assert.AreEqual(eco.GetString(), decision.EffectiveColorOverride?.Hex, $"[{id}] effectiveColorOverride");
            if (v.TryGetProperty("engineMethod", out var em))
                Assert.AreEqual(em.GetString(), decision.EngineMethod, $"[{id}] engineMethod");
            if (v.TryGetProperty("editSelectionMode", out var esm))
                Assert.AreEqual(esm.GetInt32(), decision.EditSelectionMode, $"[{id}] editSelectionMode");
            if (v.TryGetProperty("dispatchesTo", out var dt))
                Assert.AreEqual(dt.GetString(), decision.DispatchesTo, $"[{id}] dispatchesTo");
            if (v.TryGetProperty("undoLabel", out var ul))
                Assert.AreEqual(ul.GetString(), decision.UndoLabel, $"[{id}] undoLabel");
        }

        Assert.AreEqual(14, count);
    }

    // ── Vectors 41–44: gradientStopMatrix (4 vectors) ────────────────────────
    [TestMethod]
    public void GradientStopMatrix_All4VectorsPass()
    {
        using var doc = LoadFixture();
        int count = 0;

        foreach (var v in doc.RootElement.GetProperty("gradientStopMatrix").EnumerateArray())
        {
            count++;
            string id = v.GetProperty("id").GetString()!;
            var fg = ParseHex(v.GetProperty("foreground").GetString()!);
            var bg = ParseHex(v.GetProperty("background").GetString()!);
            bool fgTrans = v.GetProperty("foregroundTransparent").GetBoolean();
            bool bgTrans = v.GetProperty("backgroundTransparent").GetBoolean();

            var stops = GradientStopRules.BuildForegroundToBackgroundStops(fg, bg, fgTrans, bgTrans);
            var expectedStops = v.GetProperty("expectedStops").EnumerateArray().ToArray();

            Assert.AreEqual(expectedStops.Length, stops.Count, $"[{id}] stop count");
            for (int i = 0; i < expectedStops.Length; i++)
            {
                Assert.AreEqual((float)expectedStops[i].GetProperty("position").GetDouble(), stops[i].Position, 1e-4f, $"[{id}] stop[{i}].position");
                Assert.AreEqual(expectedStops[i].GetProperty("color").GetString(), stops[i].Color.Hex, $"[{id}] stop[{i}].color");
                Assert.AreEqual((float)expectedStops[i].GetProperty("opacity").GetDouble(), stops[i].Opacity, 1e-4f, $"[{id}] stop[{i}].opacity");
            }

            bool accepted = GradientStopRules.CanApplyGradient(stops);
            Assert.AreEqual(v.GetProperty("applyGradientAccepted").GetBoolean(), accepted, $"[{id}] applyGradientAccepted");
        }

        // Verify premultiplied midpoint interpolation stays halo-free (pure blue at 50% opacity, never purple/gray!)
        var fgTransStops = GradientStopRules.BuildForegroundToBackgroundStops(
            RgbColor.FromHex(0xFF0000), RgbColor.FromHex(0x0000FF), true, false);
        var mid = GradientStopRules.SampleColor(fgTransStops, reversed: false, position: 0.5f, fallback: default);
        Assert.AreEqual("#0000FF", mid.Hex);
        Assert.AreEqual(0.5f, mid.A, 1e-4f);

        // Verify custom multi-stop with different opacities uses premultiplied alpha weighting
        var customStops = new List<GradientStopModel>
        {
            new() { Position = 0f, Color = RgbColor.FromHex(0xFF0000), Opacity = 0f },
            new() { Position = 1f, Color = RgbColor.FromHex(0x0000FF), Opacity = 1f },
        };
        var weighted = GradientStopRules.SampleColor(customStops, reversed: false, position: 0.5f, fallback: default);
        Assert.AreEqual("#0000FF", weighted.Hex, "Premultiplied alpha interpolation must give 0 weight to 0-alpha red stop");
        Assert.AreEqual(0.5f, weighted.A, 1e-4f);

        Assert.AreEqual(4, count);
    }

    // ── Vectors 45–48: legacyEraserMigrationVectors (4 vectors) ──────────────
    [TestMethod]
    public void LegacyEraserMigrationVectors_All4VectorsPass()
    {
        using var doc = LoadFixture();
        int count = 0;

        static BrushRecipeModel? LookupPreset(string id) => id switch
        {
            "hard-round" => new BrushRecipeModel { Family = InkBrushFamily.Hard, Size = 36f, Opacity = 1f, Pigment = true, Profile = BrushDefaults.DefaultProfileFor(InkBrushFamily.Hard) },
            "airbrush" => new BrushRecipeModel { Family = InkBrushFamily.Air, Size = 128f, Opacity = 1f, Pigment = true, Profile = BrushDefaults.DefaultProfileFor(InkBrushFamily.Air) },
            "nineteen" => new BrushRecipeModel { Family = InkBrushFamily.Nineteen, Size = 19f, Opacity = 1f, Pigment = true, Profile = BrushDefaults.DefaultProfileFor(InkBrushFamily.Nineteen) },
            _ => null,
        };

        foreach (var v in doc.RootElement.GetProperty("legacyEraserMigrationVectors").EnumerateArray())
        {
            count++;
            string id = v.GetProperty("id").GetString()!;
            string inputJson = v.GetProperty("inputWorkspaceState").GetRawText();
            var state = JsonSerializer.Deserialize<WorkspaceStateModel>(inputJson, JsonSerializerOptions.Web)!;
            var res = WorkspaceMigration.NormalizeAndMigrate(state, LookupPreset);

            var expected = v.GetProperty("expected");
            if (expected.TryGetProperty("selectedEraserPresetId", out var presetIdEl))
                Assert.AreEqual(presetIdEl.GetString(), res.SelectedEraserPresetId, $"[{id}] selectedEraserPresetId");

            if (expected.TryGetProperty("hasEraserEditEntry", out var hasEditEl))
                Assert.AreEqual(hasEditEl.GetBoolean(), res.EraserEdits.ContainsKey(res.SelectedEraserPresetId), $"[{id}] hasEraserEditEntry");

            if (expected.TryGetProperty("recipe", out var recipeEl))
            {
                Assert.IsTrue(res.EraserEdits.TryGetValue(res.SelectedEraserPresetId, out var migrated), $"[{id}] expected migrated recipe entry");
                Assert.AreEqual(InkBrushFamily.Hard, migrated.Family, $"[{id}] recipe.brush");
                Assert.AreEqual((float)recipeEl.GetProperty("size").GetDouble(), migrated.Size, 1e-4f, $"[{id}] recipe.size");
                Assert.AreEqual((float)recipeEl.GetProperty("opacity").GetDouble(), migrated.Opacity, 1e-4f, $"[{id}] recipe.opacity");
                Assert.AreEqual((float)recipeEl.GetProperty("hardness").GetDouble(), migrated.Profile.Hardness, 1e-4f, $"[{id}] recipe.hardness");
                Assert.AreEqual((float)recipeEl.GetProperty("flow").GetDouble(), migrated.Profile.Flow, 1e-4f, $"[{id}] recipe.flow");
                Assert.AreEqual(recipeEl.GetProperty("pressureSizeEnabled").GetBoolean(), migrated.Profile.IsPressureSizeEnabled, $"[{id}] recipe.pressureSizeEnabled");
                Assert.AreEqual(recipeEl.GetProperty("pressureOpacityEnabled").GetBoolean(), migrated.Profile.IsPressureOpacityEnabled, $"[{id}] recipe.pressureOpacityEnabled");
                Assert.AreEqual((float)recipeEl.GetProperty("smoothing").GetDouble(), migrated.Profile.Smoothing, 1e-4f, $"[{id}] recipe.smoothing");
                Assert.AreEqual(recipeEl.GetProperty("predictionMs").GetInt32(), (int)migrated.Profile.PredictionMs, $"[{id}] recipe.predictionMs");
            }

            if (expected.TryGetProperty("size", out var sizeEl))
            {
                var presetBase = LookupPreset(res.SelectedEraserPresetId)!.Value;
                var effective = res.EraserEdits.TryGetValue(res.SelectedEraserPresetId, out var ov)
                    ? ov
                    : BrushDefaults.DefaultEraserRecipeFor(res.SelectedEraserPresetId, presetBase);
                Assert.AreEqual((float)sizeEl.GetDouble(), effective.Size, 1e-4f, $"[{id}] effective size");
            }

            if (expected.TryGetProperty("transparentSlot", out var slotEl))
                Assert.AreEqual(slotEl.GetString(), res.TransparentSlot.ToWireString(), $"[{id}] transparentSlot");

            if (expected.TryGetProperty("swappedFromTransparentBG", out var swapEl))
                Assert.AreEqual(swapEl.GetBoolean(), res.SwappedFromTransparentBG, $"[{id}] swappedFromTransparentBG");
        }

        Assert.AreEqual(4, count);
    }

    [TestMethod]
    public void AdditionalCoreContracts_MigrationNormalizationPaddingAndMaskPersistencePass()
    {
        // Unknown enum strings safely fall back to defaults.
        var unknownState = new WorkspaceStateModel
        {
            CurrentBrush = "deleted-custom-brush",
            CurrentEraserBrush = "deleted-custom-eraser",
            BrushSmoothing = 0.72f,
            BrushPredictionMs = 14,
            TransparentSlot = "bogus-slot",
            SwappedFromTransparentBG = true,
            EyedropperSampleSource = "unknown-source",
        };
        static BrushRecipeModel? Lookup(string id) => id switch
        {
            "hard-round" => new BrushRecipeModel { Family = InkBrushFamily.Hard, Size = 36f, Opacity = 1f, Pigment = true, Profile = BrushDefaults.DefaultProfileFor(InkBrushFamily.Hard) },
            "nineteen" => new BrushRecipeModel { Family = InkBrushFamily.Nineteen, Size = 19f, Opacity = 1f, Pigment = true, Profile = BrushDefaults.DefaultProfileFor(InkBrushFamily.Nineteen) },
            _ => null,
        };
        var normalized = WorkspaceMigration.NormalizeAndMigrate(unknownState, Lookup);
        Assert.AreEqual(BrushDefaults.DefaultBrushPresetId, normalized.SelectedBrushPresetId);
        Assert.AreEqual(BrushDefaults.DefaultEraserPresetId, normalized.SelectedEraserPresetId);
        Assert.AreEqual(0, normalized.BrushEdits.Count, "v1.2.0 workspace must not leak legacy BrushSmoothing onto fallback brush.");
        Assert.AreEqual(InkTransparentSlot.None, normalized.TransparentSlot);
        Assert.IsFalse(normalized.SwappedFromTransparentBG);
        Assert.AreEqual(InkEyedropperSampleSource.AllLayers, normalized.EyedropperSampleSource);

        // IsBrushStroke & tool capability helpers
        Assert.IsTrue(InkTool.Brush.IsBrushStroke());
        Assert.IsTrue(InkTool.Eraser.IsBrushStroke());
        Assert.IsFalse(InkTool.Smudge.IsBrushStroke());
        Assert.IsFalse(InkTool.Willow.IsBrushStroke());
        Assert.IsTrue(InkTool.Liquify.SupportsInteractiveTipResize());
        Assert.IsFalse(InkTool.Picker.SupportsInteractiveTipResize());
        Assert.IsTrue(InkTool.Willow.SupportsTempEyedropper());
        Assert.IsFalse(InkTool.Liquify.SupportsTempEyedropper());

        // BrushRecipeModel value equality
        var r1 = BrushDefaults.DefaultHardRoundEraserRecipe;
        var r2 = new LegacyEraserSettings().ToRecipe();
        Assert.AreEqual(r1, r2);
        Assert.AreNotEqual(r1, r1 with { Size = 60f });

        // Trap #7: Editing mask colors must never clobber persisted painting 4-tuple
        var state = new TransparentColorState();
        state.LoadNormalized(RgbColor.FromHex(0xDD2233), RgbColor.FromHex(0x112233), InkTransparentSlot.Background, false);
        state.SwapColors(); // FG=#112233 transparent, BG=#DD2233, swapped=true
        Assert.IsTrue(state.SyncEditingMask(true));
        state.SetForegroundColor(RgbColor.FromHex(0xFF0000), remember: true); // Mask becomes #363636
        Assert.AreEqual("#363636", state.Foreground.Hex);

        var persisted = state.PersistedPaintingColors;
        Assert.AreEqual("#112233", persisted.Foreground.Hex);
        Assert.AreEqual("#DD2233", persisted.Background.Hex);
        Assert.AreEqual(InkTransparentSlot.Foreground, persisted.TransparentSlot);
        Assert.IsTrue(persisted.SwappedFromTransparentBG);

        // RememberColor guard while FG transparent
        Assert.IsTrue(state.SyncEditingMask(false));
        int recentBefore = state.RecentColors.Count;
        Assert.IsFalse(state.RememberCurrentColor());
        Assert.AreEqual(recentBefore, state.RecentColors.Count);
    }

    // ── Vectors 49–64: sampleCurrentLayerMatrix (16 live ABI v4 P/Invoke vectors) ──
    [TestMethod]
    public void SampleCurrentLayerMatrix_All16LiveAbiV4VectorsPass()
    {
        uint abi = InkStoneNative.inkstone_abi_version();
        Assert.AreEqual(
            InkStoneNative.ExpectedAbiVersion,
            abi,
            $"Native inkstone_core.dll ABI mismatch (expected v{InkStoneNative.ExpectedAbiVersion}, got v{abi}). Rebuild & stage inkstone-ffi first.");

        using var doc = LoadFixture();
        var matrix = doc.RootElement.GetProperty("sampleCurrentLayerMatrix").EnumerateArray().ToArray();
        Assert.AreEqual(16, matrix.Length);

        // Verify all 16 vector IDs from the fixture are executed and accounted for.
        var executed = new HashSet<string>(StringComparer.Ordinal);

        // 1. oob_negative_and_past_bounds
        WithEngine(512, 256, paper: true, eng =>
        {
            var v = FindVector(matrix, "oob_negative_and_past_bounds");
            foreach (var pt in v.GetProperty("points").EnumerateArray())
            {
                float x = (float)pt.GetProperty("x").GetDouble();
                float y = (float)pt.GetProperty("y").GetDouble();
                Assert.IsNull(Sample(eng, x, y, InkEyedropperSampleSource.CurrentLayer, sampleMaskIfEditing: false),
                    $"OOB ({x},{y}) must return null");
            }
            executed.Add("oob_negative_and_past_bounds");
        });

        // 2, 4, 5, 6, 7, 9, 10, 11, 12, 13, 15, 16 on standard 512x256 canvas
        WithEngine(512, 256, paper: true, eng =>
        {
            var red = RgbColor.FromHex(0xFF0000);
            var blue = RgbColor.FromHex(0x0000FF);
            var white = RgbColor.FromHex(0xFFFFFF);

            var paperId = FindLayerByKind(eng, InkLayerKind.Paper);
            var baseLayerId = ActiveLayerId(eng);
            FillRect(eng, 0, 0, 256, 256, red);

            AssertOk(InkStoneNative.inkstone_layer_add(eng, InkLayerKind.Paint, out var blueId));
            FillRect(eng, 16, 16, 80, 80, blue);
            AssertOk(InkStoneNative.inkstone_layer_set_opacity(eng, blueId, 0.5f, 1));
            AssertOk(InkStoneNative.inkstone_layer_set_blend(eng, blueId, InkBlendMode.Multiply));

            // 2. ignores_opacity_and_multiply_blend_mode
            var allBlue = Sample(eng, 48, 48, InkEyedropperSampleSource.AllLayers, false);
            var curBlue = Sample(eng, 48, 48, InkEyedropperSampleSource.CurrentLayer, false);
            Assert.IsTrue(ColorClose(curBlue, blue), $"Expected pure blue, got {curBlue}");
            Assert.IsFalse(ColorClose(allBlue, blue, 0.1f), $"AllLayers should reflect Multiply+50% blend, got {allBlue}");
            executed.Add("ignores_opacity_and_multiply_blend_mode");

            // 4. transparent_pixel_in_allocated_tile_returns_null
            Assert.IsNull(Sample(eng, 160, 48, InkEyedropperSampleSource.CurrentLayer, false));
            Assert.IsTrue(ColorClose(Sample(eng, 160, 48, InkEyedropperSampleSource.AllLayers, false), red));
            executed.Add("transparent_pixel_in_allocated_tile_returns_null");

            // 5. sparse_unallocated_tile_returns_null_without_gpu_sync
            Assert.IsNull(Sample(eng, 300, 48, InkEyedropperSampleSource.CurrentLayer, false));
            Assert.IsTrue(ColorClose(Sample(eng, 300, 48, InkEyedropperSampleSource.AllLayers, false), white));
            executed.Add("sparse_unallocated_tile_returns_null_without_gpu_sync");

            // 6. zero_opacity_layer_returns_null
            AssertOk(InkStoneNative.inkstone_layer_set_opacity(eng, blueId, 0f, 1));
            Assert.IsNull(Sample(eng, 48, 48, InkEyedropperSampleSource.CurrentLayer, false));
            AssertOk(InkStoneNative.inkstone_layer_set_opacity(eng, blueId, 0.5f, 1));
            executed.Add("zero_opacity_layer_returns_null");

            // 7. hidden_layer_returns_null
            AssertOk(InkStoneNative.inkstone_layer_set_visible(eng, blueId, 0));
            Assert.IsNull(Sample(eng, 48, 48, InkEyedropperSampleSource.CurrentLayer, false));
            AssertOk(InkStoneNative.inkstone_doc_is_layer_visible(eng, blueId, out byte visHidden));
            Assert.AreEqual((byte)0, visHidden);
            AssertOk(InkStoneNative.inkstone_layer_set_visible(eng, blueId, 1));
            executed.Add("hidden_layer_returns_null");

            // 9. enabled_white_mask_with_black_spot
            AssertOk(InkStoneNative.inkstone_mask_create(eng, InkLayerMaskSource.White));
            PaintDot(eng, 48, 48, radius: 12, color: RgbColor.FromHex(0x000000), opacity: 1f);
            AssertOk(InkStoneNative.inkstone_layer_set_active(eng, blueId, editMask: 0));
            Assert.IsNull(Sample(eng, 48, 48, InkEyedropperSampleSource.CurrentLayer, false));
            Assert.IsTrue(ColorClose(Sample(eng, 80, 48, InkEyedropperSampleSource.CurrentLayer, false), blue));
            executed.Add("enabled_white_mask_with_black_spot");

            // 11. disabled_mask_ignores_black_spot
            AssertOk(InkStoneNative.inkstone_mask_toggle_enabled(eng, blueId));
            Assert.IsTrue(ColorClose(Sample(eng, 48, 48, InkEyedropperSampleSource.CurrentLayer, false), blue));
            AssertOk(InkStoneNative.inkstone_mask_toggle_enabled(eng, blueId)); // re-enable
            executed.Add("disabled_mask_ignores_black_spot");

            // 10. enabled_mask_gray_pixel_returns_unattenuated_layer_color
            AssertOk(InkStoneNative.inkstone_layer_set_active(eng, blueId, editMask: 1));
            PaintDot(eng, 48, 48, radius: 12, color: RgbColor.FromHex(0x808080), opacity: 1f);
            AssertOk(InkStoneNative.inkstone_layer_set_active(eng, blueId, editMask: 0));
            Assert.IsTrue(ColorClose(Sample(eng, 48, 48, InkEyedropperSampleSource.CurrentLayer, false), blue));
            executed.Add("enabled_mask_gray_pixel_returns_unattenuated_layer_color");

            // 12. enabled_uniform_black_mask_returns_null
            AssertOk(InkStoneNative.inkstone_mask_remove(eng, applyToLayer: 0));
            AssertOk(InkStoneNative.inkstone_mask_create(eng, InkLayerMaskSource.Black));
            AssertOk(InkStoneNative.inkstone_layer_set_active(eng, blueId, editMask: 0));
            Assert.IsNull(Sample(eng, 80, 48, InkEyedropperSampleSource.CurrentLayer, false));
            AssertOk(InkStoneNative.inkstone_mask_remove(eng, applyToLayer: 0));
            executed.Add("enabled_uniform_black_mask_returns_null");

            // 13. uncommitted_floating_paint_transform_into_sparse_tile
            AssertOk(InkStoneNative.inkstone_transform_begin(eng, out _));
            AssertOk(InkStoneNative.inkstone_transform_set_matrix(eng, InkAffineTransform.Translation(260f, 0f)));
            Assert.IsTrue(ColorClose(Sample(eng, 308, 48, InkEyedropperSampleSource.CurrentLayer, false), blue));
            Assert.IsNull(Sample(eng, 48, 48, InkEyedropperSampleSource.CurrentLayer, false));
            AssertOk(InkStoneNative.inkstone_transform_cancel(eng));
            executed.Add("uncommitted_floating_paint_transform_into_sparse_tile");

            // 15. active_paper_layer_visible_vs_hidden
            AssertOk(InkStoneNative.inkstone_layer_set_active(eng, paperId, editMask: 0));
            Assert.IsTrue(ColorClose(Sample(eng, 300, 48, InkEyedropperSampleSource.CurrentLayer, false), white));
            AssertOk(InkStoneNative.inkstone_layer_set_visible(eng, paperId, 0));
            Assert.IsNull(Sample(eng, 300, 48, InkEyedropperSampleSource.CurrentLayer, false));
            AssertOk(InkStoneNative.inkstone_layer_set_visible(eng, paperId, 1));
            executed.Add("active_paper_layer_visible_vs_hidden");

            // 8 & 16: group active blueLayer -> test hidden ancestor group AND active group isolated composite
            AssertOk(InkStoneNative.inkstone_layer_set_active(eng, blueId, editMask: 0));
            AssertOk(InkStoneNative.inkstone_layer_group_active(eng, out var groupId));

            // 8. hidden_ancestor_group_returns_null
            AssertOk(InkStoneNative.inkstone_layer_set_visible(eng, groupId, 0));
            AssertOk(InkStoneNative.inkstone_layer_set_active(eng, blueId, editMask: 0));
            Assert.IsNull(Sample(eng, 48, 48, InkEyedropperSampleSource.CurrentLayer, false));
            AssertOk(InkStoneNative.inkstone_doc_is_layer_visible(eng, blueId, out byte childVisUnderHiddenGroup));
            Assert.AreEqual((byte)0, childVisUnderHiddenGroup);
            AssertOk(InkStoneNative.inkstone_layer_set_visible(eng, groupId, 1));
            executed.Add("hidden_ancestor_group_returns_null");

            // 16. active_group_composites_children_only
            AssertOk(InkStoneNative.inkstone_layer_set_active(eng, groupId, editMask: 0));
            Assert.IsTrue(ColorClose(Sample(eng, 48, 48, InkEyedropperSampleSource.CurrentLayer, false), blue));
            Assert.IsNull(Sample(eng, 160, 48, InkEyedropperSampleSource.CurrentLayer, false));
            executed.Add("active_group_composites_children_only");
        });

        // 3. unpremultiplies_semitransparent_pixel
        WithEngine(512, 256, paper: false, eng =>
        {
            var blue = RgbColor.FromHex(0x0000FF);
            PaintDot(eng, 48, 48, radius: 18, color: blue, opacity: 0.5f);
            var sampled = Sample(eng, 48, 48, InkEyedropperSampleSource.CurrentLayer, false);
            Assert.IsTrue(ColorClose(sampled, blue, tol: 0.01f), $"Expected unpremultiplied #0000FF within 0.01, got {sampled}");
            executed.Add("unpremultiplies_semitransparent_pixel");
        });

        // 14. regression_5_active_mask_transform_samples_transformed_mask_and_untransformed_paint
        WithEngine(512, 256, paper: false, eng =>
        {
            var blue = RgbColor.FromHex(0x0000FF);
            var white = RgbColor.FromHex(0xFFFFFF);
            FillRect(eng, 0, 0, 256, 128, blue);
            AssertOk(InkStoneNative.inkstone_mask_create(eng, InkLayerMaskSource.Black));
            PaintDot(eng, 64, 64, radius: 24, color: white, opacity: 1f);

            Assert.IsTrue(ColorClose(Sample(eng, 64, 64, InkEyedropperSampleSource.CurrentLayer, sampleMaskIfEditing: false), blue));
            Assert.IsNull(Sample(eng, 184, 64, InkEyedropperSampleSource.CurrentLayer, sampleMaskIfEditing: false));

            AssertOk(InkStoneNative.inkstone_transform_begin(eng, out _));
            AssertOk(InkStoneNative.inkstone_transform_set_matrix(eng, InkAffineTransform.Translation(120f, 0f)));

            // CRITICAL Regression #5 / Trap #2: must NOT sample white mask (#FFFFFF) as paint!
            var oldSpot = Sample(eng, 64, 64, InkEyedropperSampleSource.CurrentLayer, sampleMaskIfEditing: false);
            var movedSpot = Sample(eng, 184, 64, InkEyedropperSampleSource.CurrentLayer, sampleMaskIfEditing: false);
            Assert.IsNull(oldSpot, $"Old mask spot must be masked out (null), got {oldSpot}");
            Assert.IsTrue(ColorClose(movedSpot, blue), $"Moved mask spot must sample underlying blue paint (#0000FF), NOT white mask! Got {movedSpot}");

            AssertOk(InkStoneNative.inkstone_transform_cancel(eng));
            executed.Add("regression_5_active_mask_transform_samples_transformed_mask_and_untransformed_paint");
        });

        foreach (var v in matrix)
        {
            string id = v.GetProperty("id").GetString()!;
            Assert.IsTrue(executed.Contains(id), $"Fixture vector '{id}' was not executed.");
        }
        Assert.AreEqual(16, executed.Count);
    }

    // ── Helpers for live ABI v4 engine tests ─────────────────────────────────
    private static JsonElement FindVector(JsonElement[] items, string id) =>
        items.First(e => string.Equals(e.GetProperty("id").GetString(), id, StringComparison.Ordinal));

    private static void AssertOk(InkStatus status) =>
        Assert.AreEqual(InkStatus.Ok, status, $"Native call failed: {status} ({InkStoneNative.GetLastError()})");

    private static void WithEngine(uint width, uint height, bool paper, Action<nint> body)
    {
        nint eng = InkStoneNative.inkstone_engine_create(width, height, 300, InkColorSpace.SRgb, paper ? (byte)1 : (byte)0);
        Assert.AreNotEqual((nint)0, eng, $"Failed to create InkEngine: {InkStoneNative.GetLastError()}");
        try
        {
            body(eng);
        }
        finally
        {
            InkStoneNative.inkstone_engine_destroy(eng);
        }
    }

    private static InkUuid ActiveLayerId(nint eng)
    {
        AssertOk(InkStoneNative.inkstone_doc_get_info(eng, out var info));
        return info.ActiveLayerId;
    }

    private static InkUuid FindLayerByKind(nint eng, InkLayerKind kind)
    {
        AssertOk(InkStoneNative.inkstone_layers_list(eng, null, 0, out nuint count));
        var buf = new InkLayerDesc[(int)count];
        fixed (InkLayerDesc* ptr = buf)
        {
            AssertOk(InkStoneNative.inkstone_layers_list(eng, ptr, count, out _));
        }
        return buf.First(l => l.Kind == kind).Id;
    }

    private static RgbColor? Sample(nint eng, float x, float y, InkEyedropperSampleSource source, bool sampleMaskIfEditing)
    {
        AssertOk(InkStoneNative.inkstone_color_sample_ex(
            eng, x, y, source, sampleMaskIfEditing ? (byte)1 : (byte)0, out var color, out byte found));
        return found != 0 ? RgbColor.FromNative(color) : null;
    }

    private static void FillRect(nint eng, float x, float y, float w, float h, RgbColor color)
    {
        InkPoint* pts = stackalloc InkPoint[4];
        pts[0] = new InkPoint(x, y);
        pts[1] = new InkPoint(x + w, y);
        pts[2] = new InkPoint(x + w, y + h);
        pts[3] = new InkPoint(x, y + h);
        AssertOk(InkStoneNative.inkstone_selection_lasso(eng, pts, 4, InkMaskOp.Replace));
        AssertOk(InkStoneNative.inkstone_pixels_fill(eng, color.ToNative()));
        AssertOk(InkStoneNative.inkstone_selection_clear(eng));
    }

    private static void PaintDot(nint eng, float cx, float cy, float radius, RgbColor color, float opacity)
    {
        var profile = BrushDefaults.DefaultProfileFor(InkBrushFamily.Hard);
        profile.Hardness = 1f;
        profile.Flow = 1f;
        profile.IsPressureSizeEnabled = false;
        profile.IsPressureOpacityEnabled = false;
        profile.IsPressureFlowEnabled = false;
        profile.Smoothing = 0f;
        profile.PredictionMs = 0;

        var settings = new InkBrushSettings
        {
            Brush = InkBrushFamily.Hard,
            Size = radius * 2f,
            Opacity = opacity,
            Color = color.ToNative(),
            Profile = profile,
            Pigment = 0,
        };

        AssertOk(InkStoneNative.inkstone_color_set_foreground(eng, color.ToNative()));
        AssertOk(InkStoneNative.inkstone_stroke_begin_ex(eng, InkTool.Brush, &settings, erasing: 0, grainSeed: 1));
        var sample = new InkPenSample
        {
            X = cx,
            Y = cy,
            Pressure = 1f,
            Timestamp = 0.0,
        };
        AssertOk(InkStoneNative.inkstone_stroke_push_samples_with_angle(eng, &sample, 1, out _));
        AssertOk(InkStoneNative.inkstone_stroke_end(eng));
    }
}
