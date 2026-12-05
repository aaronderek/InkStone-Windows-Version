using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using InkStone.App.Native;
using InkStone.App.Shortcuts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InkStone.Tests;

[TestClass]
public sealed class ShortcutCoreTests
{
    private static readonly char[] ForbiddenMacSymbols = ['⌘', '⌥', '⌃', '⇧', '⌫', '⌦', '↩', '⎋', '⇥'];

    private static string ResolveFixturePath()
    {
        string local = Path.Combine(AppContext.BaseDirectory, "Fixtures", "shortcut-actions-and-presets-reference.json");
        if (File.Exists(local)) return local;

        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            string candidate = Path.Combine(dir, "app", "InkStone.Tests", "Fixtures", "shortcut-actions-and-presets-reference.json");
            if (File.Exists(candidate)) return candidate;
            dir = Directory.GetParent(dir)?.FullName ?? dir;
        }
        Assert.Fail($"Unable to locate shortcut-actions-and-presets-reference.json from {AppContext.BaseDirectory}");
        return string.Empty;
    }

    private static string NewTempPath() =>
        Path.Combine(Path.GetTempPath(), $"inkstone-shortcuts-test-{Guid.NewGuid():N}.json");

    [TestInitialize]
    public void ResetLayoutHook()
    {
        WinScanCodeMap.ActiveLayoutLabelResolver = null;
    }

    [TestMethod]
    public void Catalog_MatchesFixture_88Actions_8Categories_12Repeatables_83NonGesture()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(ResolveFixturePath()));
        var root = doc.RootElement;

        Assert.AreEqual(88, ShortcutActionMetadata.AllActions.Length, "Total ShortcutAction count must be 88.");
        Assert.AreEqual(8, ShortcutActionMetadata.AllCategories.Length, "Total ShortcutCategory count must be 8.");
        Assert.AreEqual(4, ShortcutActionMetadata.AllPresets.Length, "Total ShortcutPresetId count must be 4.");

        // Verify exact category counts (17/14/5/10/17/9/11/5) against fixture.
        var expectedCategoryCounts = new Dictionary<ShortcutCategory, int>
        {
            [ShortcutCategory.Tools] = 17,
            [ShortcutCategory.BrushAndColor] = 14,
            [ShortcutCategory.CanvasGestures] = 5,
            [ShortcutCategory.View] = 10,
            [ShortcutCategory.Layers] = 17,
            [ShortcutCategory.Selection] = 9,
            [ShortcutCategory.FileAndEdit] = 11,
            [ShortcutCategory.Workspace] = 5,
        };

        foreach (var catElem in root.GetProperty("categories").EnumerateArray())
        {
            string wireId = catElem.GetProperty("id").GetString()!;
            int count = catElem.GetProperty("actionCount").GetInt32();
            Assert.IsTrue(ShortcutActionMetadata.TryParseCategoryWireId(wireId, out var cat), $"Unknown category wire ID: {wireId}");
            Assert.AreEqual(expectedCategoryCounts[cat], count);
            Assert.AreEqual(count, ShortcutActionMetadata.AllActions.Count(a => a.Category() == cat), $"Category {cat} count mismatch.");
        }

        // Verify every single action in the fixture matches enum wire ID, category, kind, title, repeatable.
        var seen = new HashSet<ShortcutAction>();
        int repeatableCount = 0;
        foreach (var actElem in root.GetProperty("actions").EnumerateArray())
        {
            string wireId = actElem.GetProperty("id").GetString()!;
            Assert.IsTrue(ShortcutActionMetadata.TryParseActionWireId(wireId, out var action), $"Missing ShortcutAction: {wireId}");
            Assert.IsTrue(seen.Add(action), $"Duplicate fixture action: {wireId}");

            Assert.AreEqual(actElem.GetProperty("category").GetString(), action.Category().WireId(), $"Category mismatch for {wireId}");
            string fixtureKind = actElem.GetProperty("kind").GetString()!;
            string actualKind = char.ToLowerInvariant(action.Kind().ToString()[0]) + action.Kind().ToString()[1..];
            Assert.AreEqual(fixtureKind, actualKind, $"Kind mismatch for {wireId}");
            Assert.AreEqual(actElem.GetProperty("title").GetString(), action.Title(), $"Title mismatch for {wireId}");

            bool fixtureRepeatable = actElem.GetProperty("repeatable").GetBoolean();
            Assert.AreEqual(fixtureRepeatable, action.IsRepeatable(), $"Repeatable mismatch for {wireId}");
            if (fixtureRepeatable) repeatableCount++;

            Assert.IsFalse(string.IsNullOrWhiteSpace(action.SearchAliases()), $"Empty SearchAliases for {wireId}");
            Assert.IsFalse(string.IsNullOrWhiteSpace(action.Glyph()), $"Empty Glyph for {wireId}");
        }

        Assert.AreEqual(88, seen.Count);
        Assert.AreEqual(12, repeatableCount, "Repeat whitelist must contain exactly 12 actions.");
        Assert.AreEqual(83, CanvasKeyboardDispatcher.GetAllNonGestureActions().Length, "Non-gesture route count must be 83.");
    }

    [TestMethod]
    public void AllFourWindowsPresets_ZeroConflicts_AllValid_F11Fullscreen_ZeroAltSpace_ZeroMacSymbols()
    {
        foreach (var preset in ShortcutActionMetadata.AllPresets)
        {
            var store = new ShortcutStore(inMemoryOnly: true);
            store.ApplyPreset(preset);

            var conflicts = store.GetAllConflicts();
            Assert.AreEqual(0, conflicts.Count, $"Preset {preset} has internal conflicts: {string.Join(", ", conflicts)}");
            Assert.IsFalse(store.UsesAltSpaceBinding(), $"Preset {preset} must NEVER bind Alt+Space by default.");
            Assert.AreEqual("F11", store.GetDisplayString(ShortcutAction.ViewToggleFullScreen), $"Preset {preset} fullscreen must be F11.");

            foreach (var action in ShortcutActionMetadata.AllActions)
            {
                if (store.GetBinding(action) is { } binding)
                {
                    string? err = store.Validate(binding, action);
                    Assert.IsNull(err, $"Preset {preset} action {action} failed Validate(): {err}");

                    string display = binding.GetDisplayString(action);
                    Assert.IsFalse(display.IndexOfAny(ForbiddenMacSymbols) >= 0, $"Preset {preset} action {action} contains macOS symbol: {display}");
                    foreach (string token in binding.GetDisplayTokens(action))
                        Assert.IsFalse(token.IndexOfAny(ForbiddenMacSymbols) >= 0, $"Preset {preset} token contains macOS symbol: {token}");
                }
            }
        }

        // Verify exact Windows-native preset ergonomics.
        var s = new ShortcutStore(inMemoryOnly: true);
        Assert.AreEqual(ShortcutPresetId.InkstoneDefault, s.ActivePreset);
        Assert.AreEqual("C", s.GetDisplayString(ShortcutAction.ColorToggleTransparent));
        Assert.IsNull(s.GetBinding(ShortcutAction.ColorToggleBackgroundTransparent));
        Assert.AreEqual("X", s.GetDisplayString(ShortcutAction.ColorSwap));
        Assert.AreEqual("D", s.GetDisplayString(ShortcutAction.ColorResetDefault));
        Assert.IsNull(s.GetBinding(ShortcutAction.EraserSyncToCurrentBrush));
        Assert.AreEqual("Shift+I", s.GetDisplayString(ShortcutAction.EyedropperToggleSampleSource));
        Assert.AreEqual("Alt + 右键拖动", s.GetDisplayString(ShortcutAction.GestureResizeBrush));
        Assert.AreEqual("空格 + 拖动", s.GetDisplayString(ShortcutAction.GesturePan));
        Assert.AreEqual("R + 拖动", s.GetDisplayString(ShortcutAction.GestureRotate));
        Assert.AreEqual("Shift + 空格 + 拖动", s.GetDisplayString(ShortcutAction.GestureRotateAlt));
        Assert.AreEqual("Alt + 点击/拖动", s.GetDisplayString(ShortcutAction.GestureEyedropper));
        Assert.AreEqual("Ctrl+Alt+Shift+E", s.GetDisplayString(ShortcutAction.FileExport));

        // Left-Handed preset: right-half cluster, Backspace/Shift+Backspace undo/redo (zero Right-Ctrl dependency!).
        s.ApplyPreset(ShortcutPresetId.LeftHanded);
        Assert.AreEqual("J", s.GetDisplayString(ShortcutAction.ToolBrush));
        Assert.AreEqual("K", s.GetDisplayString(ShortcutAction.ToolEraser));
        Assert.AreEqual("L", s.GetDisplayString(ShortcutAction.ColorToggleTransparent));
        Assert.AreEqual(";", s.GetDisplayString(ShortcutAction.ToolPicker));
        Assert.AreEqual("Shift+;", s.GetDisplayString(ShortcutAction.EyedropperToggleSampleSource));
        Assert.AreEqual("'", s.GetDisplayString(ShortcutAction.ColorSwap));
        Assert.AreEqual("Shift+'", s.GetDisplayString(ShortcutAction.ColorResetDefault));
        Assert.AreEqual("Backspace", s.GetDisplayString(ShortcutAction.EditUndo));
        Assert.AreEqual("Shift+Backspace", s.GetDisplayString(ShortcutAction.EditRedo));
        Assert.AreEqual("Shift+\\", s.GetDisplayString(ShortcutAction.LayerToggleAlphaLock));
        Assert.AreEqual("Alt + 右键拖动", s.GetDisplayString(ShortcutAction.GestureResizeBrush));
        Assert.AreEqual(". + 拖动", s.GetDisplayString(ShortcutAction.GestureRotate));
        Assert.IsNull(s.GetBinding(ShortcutAction.GestureRotateAlt));

        // CSP preset: P brush, Ctrl+Alt+LeftDrag resize, Shift+Space+Drag rotate.
        s.ApplyPreset(ShortcutPresetId.CspFriendly);
        Assert.AreEqual("P", s.GetDisplayString(ShortcutAction.ToolBrush));
        Assert.AreEqual("C", s.GetDisplayString(ShortcutAction.ColorToggleTransparent));
        Assert.AreEqual("Ctrl+Alt + 拖动", s.GetDisplayString(ShortcutAction.GestureResizeBrush));
        Assert.AreEqual("Shift + 空格 + 拖动", s.GetDisplayString(ShortcutAction.GestureRotateAlt));

        // Photoshop preset: Ctrl+Shift+X liquify, Alt+RightDrag resize.
        s.ApplyPreset(ShortcutPresetId.PhotoshopFriendly);
        Assert.AreEqual("Ctrl+Shift+X", s.GetDisplayString(ShortcutAction.ToolLiquify));
        Assert.AreEqual("Alt + 右键拖动", s.GetDisplayString(ShortcutAction.GestureResizeBrush));
        Assert.IsNull(s.GetBinding(ShortcutAction.GestureRotateAlt));
    }

    [TestMethod]
    public void ModifierDisplayOrder_StrictWindowsCtrlAltShiftKey()
    {
        var all = WinModifiers.Shift | WinModifiers.Alt | WinModifiers.Control;
        Assert.AreEqual("Ctrl+Alt+Shift", all.ToDisplayString());
        Assert.AreEqual("Ctrl+Alt+Shift+E", all.FormatChord("E"));
        CollectionAssert.AreEqual(new[] { "Ctrl", "Alt", "Shift" }, all.ToDisplayTokens());

        var ks = new WinKeyStroke(WinScanCodeMap.G, WinModifiers.Alt | WinModifiers.Control);
        Assert.AreEqual("Ctrl+Alt+G", ks.DisplayString);
        CollectionAssert.AreEqual(new[] { "Ctrl", "Alt", "G" }, ks.DisplayTokens);
    }

    [TestMethod]
    public void SparsePersistence_AndJsonImportExport_RoundTrip_AndErrorIsolation()
    {
        string path = NewTempPath();
        try
        {
            var store = new ShortcutStore(path);
            var customBrush = ShortcutBinding.FromKey(WinScanCodeMap.T);
            Assert.AreEqual(ShortcutAssignOutcome.Assigned, store.Assign(customBrush, ShortcutAction.ToolBrush).Outcome);
            Assert.AreEqual(ShortcutAssignOutcome.Assigned, store.Assign(null, ShortcutAction.GestureRotateAlt).Outcome);
            Assert.IsTrue(store.IsCustomized(ShortcutAction.ToolBrush));
            Assert.IsTrue(store.IsCustomized(ShortcutAction.GestureRotateAlt));
            Assert.AreEqual(2, store.CustomOverrideCount);

            store.ResizeGestureAdjustsHardness = false;
            store.DigitKeysSetOpacity = false;

            // Reload from isolated disk file.
            var reloaded = new ShortcutStore(path);
            Assert.AreEqual(ShortcutPresetId.InkstoneDefault, reloaded.ActivePreset);
            Assert.AreEqual(customBrush, reloaded.GetBinding(ShortcutAction.ToolBrush));
            Assert.IsNull(reloaded.GetBinding(ShortcutAction.GestureRotateAlt));
            Assert.IsFalse(reloaded.ResizeGestureAdjustsHardness);
            Assert.IsFalse(reloaded.DigitKeysSetOpacity);

            // Reverting back to preset default removes the sparse override cleanly!
            Assert.AreEqual(ShortcutAssignOutcome.Assigned, reloaded.Assign(ShortcutBinding.FromKey(WinScanCodeMap.B), ShortcutAction.ToolBrush).Outcome);
            Assert.IsFalse(reloaded.IsCustomized(ShortcutAction.ToolBrush));
            Assert.AreEqual(1, reloaded.CustomOverrideCount);

            // Export / Import round-trip.
            string exported = reloaded.ExportJson();
            var imported = new ShortcutStore(inMemoryOnly: true);
            imported.ImportJson(exported);
            Assert.AreEqual(reloaded.Configuration, imported.Configuration);

            // Malformed JSON throws and preserves existing configuration.
            var snapshot = imported.Configuration;
            Assert.ThrowsExactly<InvalidDataException>(() => imported.ImportJson("{not valid json"));
            Assert.AreEqual(snapshot, imported.Configuration);

            // Future schema version 99 throws clear error and preserves existing configuration.
            string v99 = """
            {
              "version": 99,
              "platform": "windows",
              "activePreset": "inkstoneDefault",
              "overrides": {}
            }
            """;
            var ex99 = Assert.ThrowsExactly<InvalidDataException>(() => imported.ImportJson(v99));
            StringAssert.Contains(ex99.Message, "更新版本");
            Assert.AreEqual(snapshot, imported.Configuration);

            // macOS platform export rejected cleanly.
            string macJson = """
            {
              "version": 1,
              "platform": "macos",
              "activePreset": "inkstoneDefault",
              "overrides": {}
            }
            """;
            Assert.ThrowsExactly<InvalidDataException>(() => imported.ImportJson(macJson));

            // Invalid override (Alt+F4) silently stripped while valid override survives!
            string mixedJson = """
            {
              "version": 1,
              "platform": "windows",
              "activePreset": "inkstoneDefault",
              "overrides": {
                "fileSave": {
                  "state": "bound",
                  "binding": { "type": "key", "key": { "scanCode": 62, "extended": false, "modifiers": 2, "keyLabel": "F4" } }
                },
                "toolBrush": {
                  "state": "bound",
                  "binding": { "type": "key", "key": { "scanCode": 20, "extended": false, "modifiers": 0, "keyLabel": "T" } }
                }
              }
            }
            """;
            var sanitized = new ShortcutStore(inMemoryOnly: true);
            sanitized.ImportJson(mixedJson);
            Assert.AreEqual("Ctrl+S", sanitized.GetDisplayString(ShortcutAction.FileSave));
            Assert.AreEqual("T", sanitized.GetDisplayString(ShortcutAction.ToolBrush));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [TestMethod]
    public void WindowsReservedHotkeys_AllRejected_AndAltSpaceAllowedForUserRebind()
    {
        var store = new ShortcutStore(inMemoryOnly: true);

        ShortcutBinding[] reservedKeys =
        [
            ShortcutBinding.FromKey(WinScanCodeMap.F4, WinModifiers.Alt),
            ShortcutBinding.FromKey(WinScanCodeMap.Tab, WinModifiers.Alt),
            ShortcutBinding.FromKey(WinScanCodeMap.Tab, WinModifiers.Alt | WinModifiers.Shift),
            ShortcutBinding.FromKey(WinScanCodeMap.Escape, WinModifiers.Alt),
            ShortcutBinding.FromKey(WinScanCodeMap.Delete, WinModifiers.Control | WinModifiers.Alt),
            ShortcutBinding.FromKey(WinScanCodeMap.Escape, WinModifiers.Control | WinModifiers.Shift),
            ShortcutBinding.FromKey(WinScanCodeMap.E, WinModifiers.Win),
            ShortcutBinding.FromKey(WinScanCodeMap.Space, WinModifiers.Win),
            ShortcutBinding.FromKey(WinScanCodeMap.PrintScreen),
            ShortcutBinding.FromKey(WinScanCodeMap.PrintScreen, WinModifiers.Alt),
            ShortcutBinding.FromKey(WinScanCodeMap.F10),
            ShortcutBinding.FromKey(WinScanCodeMap.Comma, WinModifiers.Control),
            ShortcutBinding.FromKey(WinScanCodeMap.C, WinModifiers.Control),
            ShortcutBinding.FromKey(WinScanCodeMap.V, WinModifiers.Control),
            ShortcutBinding.FromKey(WinScanCodeMap.X, WinModifiers.Control),
            ShortcutBinding.FromKey(WinScanCodeMap.A, WinModifiers.Control),
            ShortcutBinding.FromKey(WinScanCodeMap.Escape),
            ShortcutBinding.FromKey(WinScanCodeMap.Enter),
            ShortcutBinding.FromKey(WinScanCodeMap.NumEnter),
            ShortcutBinding.FromKey(WinScanCodeMap.Tab),
            ShortcutBinding.FromKey(WinScanCodeMap.Tab, WinModifiers.Shift),
            ShortcutBinding.FromKey(WinScanCodeMap.Left),
            ShortcutBinding.FromKey(WinScanCodeMap.Right, WinModifiers.Shift),
        ];

        foreach (var b in reservedKeys)
        {
            var res = store.Assign(b, ShortcutAction.FileSave);
            Assert.AreEqual(ShortcutAssignOutcome.Rejected, res.Outcome, $"Reserved shortcut should be rejected: {b}");
        }

        // Cross-kind rejections.
        Assert.AreEqual(ShortcutAssignOutcome.Rejected,
            store.Assign(ShortcutBinding.FromKey(WinScanCodeMap.B), ShortcutAction.GesturePan).Outcome);
        Assert.AreEqual(ShortcutAssignOutcome.Rejected,
            store.Assign(ShortcutBinding.FromGesture(WinScanCodeMap.Space), ShortcutAction.ToolBrush).Outcome);

        // User CAN explicitly rebind a canvas gesture to Alt+Space+Drag (Acceptance C5).
        var altSpaceDrag = ShortcutBinding.FromGesture(WinScanCodeMap.Space, WinModifiers.Alt, GestureMouseButton.Left);
        Assert.AreEqual(ShortcutAssignOutcome.Assigned, store.Assign(altSpaceDrag, ShortcutAction.GestureResizeBrush).Outcome);
        Assert.IsTrue(store.UsesAltSpaceBinding());
    }

    [TestMethod]
    public void ScopeAwareConflicts_Replace_Swap_AndCrossTypeCanSwapFalse()
    {
        var store = new ShortcutStore(inMemoryOnly: true);

        // 1. Key vs Key conflict + atomic Swap (B <-> E).
        var keyE = ShortcutBinding.FromKey(WinScanCodeMap.E);
        var res = store.Assign(keyE, ShortcutAction.ToolBrush);
        Assert.AreEqual(ShortcutAssignOutcome.Conflict, res.Outcome);
        CollectionAssert.AreEqual(new[] { ShortcutAction.ToolEraser }, res.ConflictingActions!.ToArray());
        Assert.IsTrue(store.CanSwap(keyE, ShortcutAction.ToolBrush, ShortcutAction.ToolEraser));
        Assert.IsTrue(store.SwapBinding(keyE, ShortcutAction.ToolBrush, ShortcutAction.ToolEraser));
        Assert.AreEqual("E", store.GetDisplayString(ShortcutAction.ToolBrush));
        Assert.AreEqual("B", store.GetDisplayString(ShortcutAction.ToolEraser));
        Assert.AreEqual(0, store.GetAllConflicts().Count);

        // 2. Gesture vs Gesture conflict + Replace.
        var shiftSpace = ShortcutBinding.FromGesture(WinScanCodeMap.Space, WinModifiers.Shift, GestureMouseButton.Left);
        var gRes = store.Assign(shiftSpace, ShortcutAction.GestureResizeBrush);
        Assert.AreEqual(ShortcutAssignOutcome.Conflict, gRes.Outcome);
        CollectionAssert.AreEqual(new[] { ShortcutAction.GestureRotateAlt }, gRes.ConflictingActions!.ToArray());
        store.ReplaceConflicts(shiftSpace, ShortcutAction.GestureResizeBrush);
        Assert.AreEqual(shiftSpace, store.GetBinding(ShortcutAction.GestureResizeBrush));
        Assert.IsNull(store.GetBinding(ShortcutAction.GestureRotateAlt));
        Assert.AreEqual(0, store.GetAllConflicts().Count);

        // 3. Cross-type conflict: bare R key vs R+Drag gesture -> detected, CanSwap == false.
        var keyR = ShortcutBinding.FromKey(WinScanCodeMap.R);
        var crossRes = store.Assign(keyR, ShortcutAction.PanelReference);
        Assert.AreEqual(ShortcutAssignOutcome.Conflict, crossRes.Outcome);
        CollectionAssert.AreEqual(new[] { ShortcutAction.GestureRotate }, crossRes.ConflictingActions!.ToArray());
        Assert.IsFalse(store.CanSwap(keyR, ShortcutAction.PanelReference, ShortcutAction.GestureRotate));

        // 4. Unbound source action (ToolGradient) -> CanSwap == false.
        Assert.IsFalse(store.CanSwap(keyE, ShortcutAction.ToolGradient, ShortcutAction.ToolBrush));

        // 5. Mouse-button scoping: Alt+RightDrag and Alt+LeftClick do NOT conflict.
        Assert.IsFalse(ShortcutStore.BindingsConflict(
            ShortcutBinding.FromGesture(null, WinModifiers.Alt, GestureMouseButton.Right),
            ShortcutBinding.FromGesture(null, WinModifiers.Alt, GestureMouseButton.Left)));
    }

    [TestMethod]
    public void GestureSpecificity_OrderIndependent_MouseButtonScoped_AndToolFallback()
    {
        var store = new ShortcutStore(inMemoryOnly: true);

        // Verify raw specificity scores.
        Assert.AreEqual(110, new CanvasGestureTrigger(WinScanCodeMap.Space, WinModifiers.Alt).Specificity);
        Assert.AreEqual(100, new CanvasGestureTrigger(WinScanCodeMap.Space, WinModifiers.None).Specificity);
        Assert.AreEqual(20, new CanvasGestureTrigger(null, WinModifiers.Control | WinModifiers.Alt).Specificity);
        Assert.AreEqual(10, new CanvasGestureTrigger(null, WinModifiers.Alt).Specificity);

        // Default preset: Alt+RightDrag -> ResizeBrush; Alt+Left -> Eyedropper; Shift+Space -> RotateAlt; Space -> Pan; Z+Alt -> ToolZoom.
        var empty = new HashSet<WinScanKey>();
        var space = new HashSet<WinScanKey> { WinScanCodeMap.Space };
        var keyR = new HashSet<WinScanKey> { WinScanCodeMap.R };
        var keyZ = new HashSet<WinScanKey> { WinScanCodeMap.Z };

        Assert.AreEqual(ShortcutAction.GestureResizeBrush,
            store.ResolveCanvasGesture(empty, WinModifiers.Alt, GestureMouseButton.Right));
        Assert.AreEqual(ShortcutAction.GestureEyedropper,
            store.ResolveCanvasGesture(empty, WinModifiers.Alt, GestureMouseButton.Left));
        Assert.AreEqual(ShortcutAction.GesturePan,
            store.ResolveCanvasGesture(space, WinModifiers.None, GestureMouseButton.Left));
        Assert.AreEqual(ShortcutAction.GestureRotateAlt,
            store.ResolveCanvasGesture(space, WinModifiers.Shift, GestureMouseButton.Left));
        Assert.AreEqual(ShortcutAction.ToolZoom,
            store.ResolveCanvasGesture(keyZ, WinModifiers.Alt, GestureMouseButton.Left));
        Assert.AreEqual(ShortcutAction.GestureRotate,
            store.ResolveCanvasGesture(keyR, WinModifiers.Shift, GestureMouseButton.Left));

        // CSP preset: Ctrl+Alt (20) beats Alt (10) on Left button; Alt alone still triggers Eyedropper.
        store.ApplyPreset(ShortcutPresetId.CspFriendly);
        Assert.AreEqual(ShortcutAction.GestureResizeBrush,
            store.ResolveCanvasGesture(empty, WinModifiers.Control | WinModifiers.Alt, GestureMouseButton.Left));
        Assert.AreEqual(ShortcutAction.GestureEyedropper,
            store.ResolveCanvasGesture(empty, WinModifiers.Alt, GestureMouseButton.Left));

        // Rebind ResizeBrush to Alt+Space+LeftDrag (110): beats Space (100) and Alt (10), falls back to Space when tool doesn't support resize!
        var altSpace = ShortcutBinding.FromGesture(WinScanCodeMap.Space, WinModifiers.Alt, GestureMouseButton.Left);
        store.ReplaceConflicts(altSpace, ShortcutAction.GestureResizeBrush);
        Assert.AreEqual(ShortcutAction.GestureResizeBrush,
            store.ResolveCanvasGesture(space, WinModifiers.Alt, GestureMouseButton.Left, toolSupportsBrushResize: true));
        Assert.AreEqual(ShortcutAction.GesturePan,
            store.ResolveCanvasGesture(space, WinModifiers.Alt, GestureMouseButton.Left, toolSupportsBrushResize: false));
    }

    [TestMethod]
    public void ShouldCaptureGestureKey_RepeatWhitelist_DigitOpacity_SpringZoom_AndFix5()
    {
        var store = new ShortcutStore(inMemoryOnly: true);
        var dispatcher = new CanvasKeyboardDispatcher(store);

        // Audit #33-3: explicit Shift+R and Alt+R must NOT be hijacked by R+Drag gesture.
        store.ReplaceConflicts(ShortcutBinding.FromKey(WinScanCodeMap.R, WinModifiers.Shift), ShortcutAction.ToolEraser);
        Assert.IsFalse(store.ShouldCaptureGestureKey(WinScanCodeMap.R, WinModifiers.Shift));
        Assert.AreEqual(ShortcutAction.ToolEraser,
            dispatcher.HandleKeyDown(WinScanCodeMap.R, WinModifiers.Shift, isRepeat: false, InkTool.Brush, false).Action);

        // Rebind gestureRotate to Alt+R and bare R to ToolWand -> bare R must invoke ToolWand, NOT pre-capture!
        store.ReplaceConflicts(ShortcutBinding.FromGesture(WinScanCodeMap.R, WinModifiers.Alt), ShortcutAction.GestureRotate);
        store.ReplaceConflicts(ShortcutBinding.FromKey(WinScanCodeMap.R), ShortcutAction.ToolWand);
        Assert.IsFalse(store.ShouldCaptureGestureKey(WinScanCodeMap.R, WinModifiers.None));
        Assert.AreEqual(ShortcutAction.ToolWand,
            dispatcher.HandleKeyDown(WinScanCodeMap.R, WinModifiers.None, isRepeat: false, InkTool.Brush, false).Action);

        // Reset to default for repeat whitelist, digit opacity, spring zoom & FIX-5 checks.
        store.ApplyPreset(ShortcutPresetId.InkstoneDefault);

        // Repeat whitelist: BrushSizeIncrease (repeatable) fires on repeat; ToolBrush (non-repeatable) suppressed.
        var repSize = dispatcher.HandleKeyDown(WinScanCodeMap.RightBracket, WinModifiers.None, isRepeat: true, InkTool.Brush, false);
        Assert.AreEqual(CanvasKeyDispatchKind.Action, repSize.Kind);
        Assert.AreEqual(ShortcutAction.BrushSizeIncrease, repSize.Action);

        var repBrush = dispatcher.HandleKeyDown(WinScanCodeMap.B, WinModifiers.None, isRepeat: true, InkTool.Eraser, false);
        Assert.AreEqual(CanvasKeyDispatchKind.SuppressedRepeat, repBrush.Kind);

        // Digit opacity vs explicit binding priority.
        var d5 = dispatcher.HandleKeyDown(WinScanCodeMap.Digit5, WinModifiers.None, isRepeat: false, InkTool.Brush, false);
        Assert.AreEqual(CanvasKeyDispatchKind.DigitOpacity, d5.Kind);
        Assert.AreEqual(0.5f, d5.OpacityValue!.Value, 1e-4f);

        var d0 = dispatcher.HandleKeyDown(WinScanCodeMap.Digit0, WinModifiers.None, isRepeat: false, InkTool.Brush, false);
        Assert.AreEqual(CanvasKeyDispatchKind.DigitOpacity, d0.Kind);
        Assert.AreEqual(1.0f, d0.OpacityValue!.Value, 1e-4f);

        store.Assign(ShortcutBinding.FromKey(WinScanCodeMap.Digit5), ShortcutAction.ToolEraser);
        var bound5 = dispatcher.HandleKeyDown(WinScanCodeMap.Digit5, WinModifiers.None, isRepeat: false, InkTool.Brush, false);
        Assert.AreEqual(CanvasKeyDispatchKind.Action, bound5.Kind);
        Assert.AreEqual(ShortcutAction.ToolEraser, bound5.Action);
        store.Reset(ShortcutAction.ToolEraser);

        // Spring-loaded Zoom: tap switches tool, hold+drag resolves ToolZoom (spec 100) and springs back.
        var zDown = dispatcher.HandleKeyDown(WinScanCodeMap.Z, WinModifiers.None, isRepeat: false, InkTool.Brush, false);
        Assert.AreEqual(CanvasKeyDispatchKind.CapturedSpringZoomKey, zDown.Kind);
        Assert.AreEqual(ShortcutAction.ToolZoom, dispatcher.ResolvePointerGesture(WinModifiers.None, GestureMouseButton.Left, InkTool.Brush));
        Assert.AreEqual(ShortcutAction.ToolZoom, dispatcher.ResolvePointerGesture(WinModifiers.Alt, GestureMouseButton.Left, InkTool.Brush));
        var (_, switchOnTap) = dispatcher.HandleKeyUp(WinScanCodeMap.Z);
        Assert.IsTrue(switchOnTap);

        dispatcher.HandleKeyDown(WinScanCodeMap.Z, WinModifiers.None, isRepeat: false, InkTool.Brush, false);
        Assert.AreEqual(ShortcutAction.ToolZoom, dispatcher.ResolvePointerGesture(WinModifiers.None, GestureMouseButton.Left, InkTool.Brush));
        dispatcher.MarkSpringZoomUsedAsGesture();
        var (_, switchAfterDrag) = dispatcher.HandleKeyUp(WinScanCodeMap.Z);
        Assert.IsFalse(switchAfterDrag);

        // FIX-5(a): ToolBucket recalls lastFillTool when ToolGradient is unbound, pins to Bucket when bound.
        Assert.AreEqual(InkTool.Gradient, store.ResolveToolBucketTarget(InkTool.Gradient));
        store.Assign(ShortcutBinding.FromKey(WinScanCodeMap.U), ShortcutAction.ToolGradient);
        Assert.AreEqual(InkTool.Bucket, store.ResolveToolBucketTarget(InkTool.Gradient));
        store.Reset(ShortcutAction.ToolGradient);

        // FIX-5(b): Default Backspace falls back to EditClearPixels; LeftHanded explicit Backspace hits EditUndo!
        Assert.AreEqual(ShortcutAction.EditClearPixels,
            store.FindActionForKeyDown(WinScanCodeMap.Backspace, WinModifiers.None, canvasOnly: true));
        Assert.AreEqual(ShortcutAction.EditFillForeground,
            store.FindActionForKeyDown(WinScanCodeMap.Delete, WinModifiers.Alt, canvasOnly: false));
        Assert.AreEqual(ShortcutAction.EditRedo,
            store.FindActionForKeyDown(WinScanCodeMap.Y, WinModifiers.Control, canvasOnly: false));

        store.ApplyPreset(ShortcutPresetId.LeftHanded);
        Assert.AreEqual(ShortcutAction.EditUndo,
            store.FindActionForKeyDown(WinScanCodeMap.Backspace, WinModifiers.None, canvasOnly: true));
        Assert.AreEqual(ShortcutAction.EditClearPixels,
            store.FindActionForKeyDown(WinScanCodeMap.Delete, WinModifiers.None, canvasOnly: true));
    }

    [TestMethod]
    public void HardwareScanCodes_CjkImeImmunity_AndMenuAcceleratorSafety()
    {
        var store = new ShortcutStore(inMemoryOnly: true);

        // Simulate VK_PROCESSKEY (0xE5) from Microsoft Pinyin / Sogou / Rime while hardware scan codes arrive intact.
        Assert.AreEqual(ShortcutAction.BrushSizeDecrease,
            store.FindActionForKeyDown(WinScanCodeMap.ResolveKey(0x1A, false, virtualKey: 0xE5, fallbackChar: "【")!.Value, WinModifiers.None));
        Assert.AreEqual(ShortcutAction.BrushSizeIncrease,
            store.FindActionForKeyDown(WinScanCodeMap.ResolveKey(0x1B, false, virtualKey: 0xE5, fallbackChar: "】")!.Value, WinModifiers.None));
        Assert.AreEqual(ShortcutAction.BrushHardnessDecrease,
            store.FindActionForKeyDown(WinScanCodeMap.ResolveKey(0x1A, false, virtualKey: 0xE5, fallbackChar: "【")!.Value, WinModifiers.Shift));
        Assert.AreEqual(ShortcutAction.BrushHardnessIncrease,
            store.FindActionForKeyDown(WinScanCodeMap.ResolveKey(0x1B, false, virtualKey: 0xE5, fallbackChar: "】")!.Value, WinModifiers.Shift));
        Assert.AreEqual(ShortcutAction.LayerToggleAlphaLock,
            store.FindActionForKeyDown(WinScanCodeMap.ResolveKey(0x35, false, virtualKey: 0xE5, fallbackChar: "／")!.Value, WinModifiers.None));
        Assert.AreEqual(ShortcutAction.ViewResetOrientation,
            store.FindActionForKeyDown(WinScanCodeMap.ResolveKey(0x2B, false, virtualKey: 0xE5, fallbackChar: "、")!.Value, WinModifiers.None));

        // Character fallback also normalizes full-width punctuation when scanCode == 0.
        Assert.AreEqual(WinScanCodeMap.Semicolon, WinScanCodeMap.ResolveKey(0, false, 0xE5, "；"));
        Assert.AreEqual(WinScanCodeMap.Quote, WinScanCodeMap.ResolveKey(0, false, 0xE5, "’"));

        // Single-key & Shift-only bindings MUST NEVER be menu accelerators (TextBox safety!).
        Assert.IsFalse(store.GetKeyStroke(ShortcutAction.LayerToggleAlphaLock)!.Value.IsMenuAccelerator);
        Assert.IsFalse(store.GetKeyStroke(ShortcutAction.ColorToggleTransparent)!.Value.IsMenuAccelerator);
        Assert.IsFalse(store.GetKeyStroke(ShortcutAction.EyedropperToggleSampleSource)!.Value.IsMenuAccelerator);
        Assert.IsFalse(store.GetKeyStroke(ShortcutAction.EditClearPixels)!.Value.IsMenuAccelerator);

        // Ctrl / Alt / Function keys ARE menu accelerators.
        Assert.IsTrue(store.GetKeyStroke(ShortcutAction.LayerMergeDown)!.Value.IsMenuAccelerator);
        Assert.IsTrue(store.GetKeyStroke(ShortcutAction.EditFillForeground)!.Value.IsMenuAccelerator);
        Assert.IsTrue(store.GetKeyStroke(ShortcutAction.ViewToggleFullScreen)!.Value.IsMenuAccelerator);
    }

    [TestMethod]
    public void AltGrFilter_RejectsSyntheticIsoPair_PreservesRealLeftCtrlAlt_AndNonAltGrRightAlt()
    {
        var filter = new AltGrFilter();

        // 1. German/French ISO layout: synthetic LeftCtrl + RightAlt at identical timestamp (1000 ms).
        filter.ProcessKey(WinScanCodeMap.LeftCtrl, isDown: true, timestampMs: 1000, layoutHasAltGr: true, peekedRightAltAtSameTime: true);
        var mods = filter.ProcessKey(WinScanCodeMap.RightAlt, isDown: true, timestampMs: 1000, layoutHasAltGr: true);
        Assert.IsTrue(filter.IsAltGrActive);
        Assert.AreEqual(WinModifiers.None, mods, "Synthetic AltGr must NEVER produce Ctrl+Alt.");

        // Release AltGr cleanly.
        filter.ProcessKey(WinScanCodeMap.LeftCtrl, isDown: false, timestampMs: 1200, layoutHasAltGr: true);
        mods = filter.ProcessKey(WinScanCodeMap.RightAlt, isDown: false, timestampMs: 1200, layoutHasAltGr: true);
        Assert.IsFalse(filter.IsAltGrActive);
        Assert.AreEqual(WinModifiers.None, mods);

        // 2. Without PeekMessage lookahead, <= 10 ms timestamp correlation still catches AltGr!
        filter.ProcessKey(WinScanCodeMap.LeftCtrl, isDown: true, timestampMs: 2000, layoutHasAltGr: true);
        mods = filter.ProcessKey(WinScanCodeMap.RightAlt, isDown: true, timestampMs: 2005, layoutHasAltGr: true);
        Assert.IsTrue(filter.IsAltGrActive);
        Assert.AreEqual(WinModifiers.None, mods);
        filter.Reset();

        // 3. Real Left Ctrl + Left Alt (even 0 ms apart) MUST yield Control | Alt!
        filter.ProcessKey(WinScanCodeMap.LeftCtrl, isDown: true, timestampMs: 3000, layoutHasAltGr: true);
        mods = filter.ProcessKey(WinScanCodeMap.LeftAlt, isDown: true, timestampMs: 3000, layoutHasAltGr: true);
        Assert.IsFalse(filter.IsAltGrActive);
        Assert.AreEqual(WinModifiers.Control | WinModifiers.Alt, mods);
        filter.Reset();

        // 4. Real Left Ctrl held > 10 ms before Right Alt yields Control | Alt!
        filter.ProcessKey(WinScanCodeMap.LeftCtrl, isDown: true, timestampMs: 4000, layoutHasAltGr: true);
        mods = filter.ProcessKey(WinScanCodeMap.RightAlt, isDown: true, timestampMs: 4080, layoutHasAltGr: true);
        Assert.IsFalse(filter.IsAltGrActive);
        Assert.AreEqual(WinModifiers.Control | WinModifiers.Alt, mods);
        filter.Reset();

        // 5. Non-AltGr layout (US ANSI / CJK): Right Alt alone yields plain Alt (for Left-Handed Alt+RightDrag).
        mods = filter.ProcessKey(WinScanCodeMap.RightAlt, isDown: true, timestampMs: 5000, layoutHasAltGr: false);
        Assert.IsFalse(filter.IsAltGrActive);
        Assert.AreEqual(WinModifiers.Alt, mods);
    }

    [TestMethod]
    public void BrushResizeController_Deadzone_AxisLock_Math_NullHardness_EarlyRelease_AndRollbacks()
    {
        var ctrl = new BrushResizeController();

        // 1. Deadzone (< 6 DIP) does not mutate or lock axis.
        var start = ctrl.Begin(anchorX: 200, anchorY: 200, startSize: 40f, startHardness: 0.5f, isLiquify: false, adjustsHardnessSetting: true);
        Assert.AreEqual("40 px", start.HudText);
        var tiny = ctrl.Move(203, 204, zoom: 1.0); // hypot == 5 < 6
        Assert.IsFalse(tiny.Changed);
        Assert.AreEqual(BrushResizeAxisLock.Unlocked, tiny.AxisLock);

        // 2. Horizontal lock: startSize + (dx * 2) / max(zoom, 0.05) = 40 + 50 / 1 = 90.
        //    Verifier #76: CurrentHardness stays preserved for radial preview/HUD even while update.Hardness == null.
        var horiz = ctrl.Move(225, 204, zoom: 1.0);
        Assert.IsTrue(horiz.Changed);
        Assert.AreEqual(BrushResizeAxisLock.Horizontal, horiz.AxisLock);
        Assert.AreEqual(90f, horiz.Size, 0.05f);
        Assert.IsNull(horiz.Hardness);
        Assert.AreEqual(0.5f, ctrl.CurrentHardness!.Value, 0.001f);
        Assert.AreEqual("90 px", horiz.HudText);

        // Early keyboard key/modifier release MUST stay locked in Resizing and commit on pointer up!
        ctrl.OnTriggerKeyOrModifierReleased();
        Assert.IsTrue(ctrl.IsActive);
        var more = ctrl.Move(230, 204, zoom: 1.0);
        Assert.AreEqual(100f, more.Size, 0.05f);
        var (shouldCommit, finalSize, _) = ctrl.EndOnPointerUp();
        Assert.IsTrue(shouldCommit);
        Assert.AreEqual(100f, finalSize, 0.05f);
        Assert.AreEqual(BrushResizePhase.Idle, ctrl.Phase);

        // 3. Vertical hardness lock: up 36 DIP -> +0.30 (0.5 -> 0.8), size stays locked!
        ctrl.Begin(200, 200, startSize: 60f, startHardness: 0.5f, isLiquify: false, adjustsHardnessSetting: true);
        var vert = ctrl.Move(202, 164, zoom: 1.0);
        Assert.AreEqual(BrushResizeAxisLock.Vertical, vert.AxisLock);
        Assert.AreEqual(0.8f, vert.Hardness!.Value, 0.005f);
        Assert.AreEqual(60f, vert.Size, 0.001f);
        Assert.AreEqual("硬度 80%", vert.HudText);

        // 4. Esc rollback enters ReleasedAfterCancel; subsequent moves ignored; pointer up does NOT commit!
        var escRollback = ctrl.CancelByEscape();
        Assert.IsTrue(escRollback.WasActive);
        Assert.AreEqual(60f, escRollback.StartSize, 0.001f);
        Assert.AreEqual(0.5f, escRollback.StartHardness!.Value, 0.001f);
        Assert.AreEqual(BrushResizePhase.ReleasedAfterCancel, ctrl.Phase);
        var ignoredMove = ctrl.Move(320, 100, zoom: 1.0);
        Assert.IsFalse(ignoredMove.Changed);
        var (commitAfterEsc, _, _) = ctrl.EndOnPointerUp();
        Assert.IsFalse(commitAfterEsc);
        Assert.AreEqual(BrushResizePhase.Idle, ctrl.Phase);

        // 5. Hard cancel (LostFocus / PointerCaptureLost / Deactivated) reverts directly to Idle.
        ctrl.Begin(200, 200, startSize: 44f, startHardness: 0.55f, isLiquify: false, adjustsHardnessSetting: true);
        ctrl.Move(228, 200, zoom: 1.0);
        var hardRollback = ctrl.CancelHard();
        Assert.IsTrue(hardRollback.WasActive);
        Assert.AreEqual(44f, hardRollback.StartSize, 0.001f);
        Assert.AreEqual(0.55f, hardRollback.StartHardness!.Value, 0.001f);
        Assert.AreEqual(BrushResizePhase.Idle, ctrl.Phase);

        // 6. Smudge (startHardness == null per #13/#14) & Liquify (clamped [8, 1024] integer) never lock Vertical.
        ctrl.Begin(200, 200, startSize: 30f, startHardness: null, isLiquify: false, adjustsHardnessSetting: true);
        var smudgeDrag = ctrl.Move(202, 140, zoom: 1.0);
        Assert.AreEqual(BrushResizeAxisLock.Horizontal, smudgeDrag.AxisLock);
        ctrl.EndOnPointerUp();

        ctrl.Begin(200, 200, startSize: 180f, startHardness: null, isLiquify: true, adjustsHardnessSetting: true);
        var liqDrag = ctrl.Move(1000, 200, zoom: 0.5);
        Assert.AreEqual(1024f, liqDrag.Size);
        Assert.AreEqual("1024 px", liqDrag.HudText);
        ctrl.EndOnPointerUp();

        // 7. HUD anchor placement clamped safely inside viewport.
        var (hx, hy) = BrushResizeController.ComputeHudPosition(10, 20, radiusDip: 40, viewportWidth: 800, viewportHeight: 600);
        Assert.IsTrue(hx >= 12.0 && hy >= 46.0);
    }

    [TestMethod]
    public void DynamicDisplayProvider_FormatsTooltipsAndToasts_AndOmitsUnboundKeys()
    {
        IShortcutDisplayProvider provider = new ShortcutStore(inMemoryOnly: true);
        var store = (ShortcutStore)provider;

        Assert.AreEqual("交换前景与背景色 (X)", provider.FormatTooltipWithParens("交换前景与背景色", ShortcutAction.ColorSwap));
        Assert.AreEqual("背景色已设为透明（按 X 切换擦除）", provider.FormatToastWithKey("背景色已设为透明", ShortcutAction.ColorSwap, "切换擦除"));
        CollectionAssert.AreEqual(new[] { "Alt", "右键拖动" }, provider.GetDisplayTokens(ShortcutAction.GestureResizeBrush));

        // Switch to Left-Handed -> live dynamic update.
        store.ApplyPreset(ShortcutPresetId.LeftHanded);
        Assert.AreEqual("交换前景与背景色 (')", provider.FormatTooltipWithParens("交换前景与背景色", ShortcutAction.ColorSwap));
        Assert.AreEqual("背景色已设为透明（按 ' 切换擦除）", provider.FormatToastWithKey("背景色已设为透明", ShortcutAction.ColorSwap, "切换擦除"));

        // Unbind ColorSwap -> gracefully omits parentheses & key clause!
        store.Assign(null, ShortcutAction.ColorSwap);
        Assert.AreEqual("交换前景与背景色", provider.FormatTooltipWithParens("交换前景与背景色", ShortcutAction.ColorSwap));
        Assert.AreEqual("背景色已设为透明", provider.FormatToastWithKey("背景色已设为透明", ShortcutAction.ColorSwap, "切换擦除"));
        Assert.AreEqual(0, provider.GetDisplayTokens(ShortcutAction.ColorSwap).Length);
    }

    [TestMethod]
    public void Search_LParamDecoding_AndResetAll_WorkDeterministically()
    {
        var store = new ShortcutStore(inMemoryOnly: true);
        int notifyCount = 0;
        store.Changed += () => notifyCount++;

        // Search by Chinese title, English alias, category title, and formatted keycap.
        var transparentHits = store.SearchActions("透明");
        CollectionAssert.Contains(transparentHits.ToArray(), ShortcutAction.ColorToggleTransparent);
        CollectionAssert.Contains(transparentHits.ToArray(), ShortcutAction.ColorToggleBackgroundTransparent);

        var aliasHits = store.SearchActions("eyedropper");
        CollectionAssert.Contains(aliasHits.ToArray(), ShortcutAction.ToolPicker);
        CollectionAssert.Contains(aliasHits.ToArray(), ShortcutAction.EyedropperToggleSampleSource);

        var keycapHits = store.SearchActions("Ctrl+Alt+Shift+E");
        CollectionAssert.Contains(keycapHits.ToArray(), ShortcutAction.FileExport);

        Assert.AreEqual(5, store.SearchActions("", category: ShortcutCategory.CanvasGestures).Count);

        // Win32 lParam decoding distinguishes Enter vs NumEnter, Delete vs NumDot, Left vs Right Alt.
        Assert.AreEqual(WinScanCodeMap.Enter, WinScanCodeMap.FromWin32LParam((nint)(0x1C << 16)));
        Assert.AreEqual(WinScanCodeMap.NumEnter, WinScanCodeMap.FromWin32LParam((nint)((0x1C << 16) | (1 << 24))));
        Assert.AreEqual(WinScanCodeMap.NumDot, WinScanCodeMap.FromWin32LParam((nint)(0x53 << 16)));
        Assert.AreEqual(WinScanCodeMap.Delete, WinScanCodeMap.FromWin32LParam((nint)((0x53 << 16) | (1 << 24))));
        Assert.AreEqual(WinScanCodeMap.LeftAlt, WinScanCodeMap.FromWin32LParam((nint)(0x38 << 16)));
        Assert.AreEqual(WinScanCodeMap.RightAlt, WinScanCodeMap.FromWin32LParam((nint)((0x38 << 16) | (1 << 24))));

        // ResetAllToActivePreset clears overrides and restores behavior switches.
        store.Assign(ShortcutBinding.FromKey(WinScanCodeMap.T), ShortcutAction.ToolBrush);
        store.ResizeGestureAdjustsHardness = false;
        store.DigitKeysSetOpacity = false;
        Assert.IsTrue(store.HasCustomOverrides);
        store.ResetAllToActivePreset();
        Assert.IsFalse(store.HasCustomOverrides);
        Assert.IsTrue(store.ResizeGestureAdjustsHardness);
        Assert.IsTrue(store.DigitKeysSetOpacity);
        Assert.IsTrue(notifyCount >= 4);
    }

    [TestMethod]
    public void Verifier25Regressions_ShouldCaptureGestureKey_AltGr_AndImportSanitization()
    {
        // Defect #1(a): Explicit bare F2 (IsMenuAccelerator == true) must NOT be hijacked by Alt+F2+Drag gesture.
        var store = new ShortcutStore(inMemoryOnly: true);
        store.ReplaceConflicts(ShortcutBinding.FromGesture(WinScanCodeMap.F2, WinModifiers.Alt), ShortcutAction.GestureRotate);
        store.ReplaceConflicts(ShortcutBinding.FromKey(WinScanCodeMap.F2), ShortcutAction.LayerRename);
        Assert.IsFalse(store.ShouldCaptureGestureKey(WinScanCodeMap.F2, WinModifiers.None),
            "Explicit bare F2 binding must beat Alt+F2 pre-capture.");

        // Defect #1(b): Secondary Backspace alias for EditClearPixels=Delete must NOT break explicit Backspace+Drag gesture.
        store.ApplyPreset(ShortcutPresetId.InkstoneDefault);
        var bsGesture = ShortcutBinding.FromGesture(WinScanCodeMap.Backspace, WinModifiers.None, GestureMouseButton.Left);
        Assert.AreEqual(ShortcutAssignOutcome.Assigned, store.Assign(bsGesture, ShortcutAction.GesturePan).Outcome);
        Assert.IsTrue(store.ShouldCaptureGestureKey(WinScanCodeMap.Backspace, WinModifiers.None),
            "Secondary Backspace alias must not block explicitly bound Backspace+Drag gesture.");

        // Defect #2(a): Holding Right-Shift across SyncModifierSnapshot and releasing Right-Shift must NOT stick!
        var filter = new AltGrFilter();
        var snapMods = filter.SyncModifierSnapshot(
            leftCtrl: false, rightCtrl: false, leftAlt: false, rightAlt: false,
            leftShift: false, rightShift: true, leftWin: false, rightWin: false,
            layoutHasAltGr: true);
        Assert.AreEqual(WinModifiers.Shift, snapMods);
        var afterRelease = filter.ProcessKey(WinScanCodeMap.RightShift, isDown: false, timestampMs: 100, layoutHasAltGr: true);
        Assert.AreEqual(WinModifiers.None, afterRelease, "Right-Shift must not stick after SyncModifierSnapshot.");

        // Defect #2(b): Releasing RightAlt BEFORE LeftCtrl during ISO AltGr must NOT flash phantom Control!
        filter.Reset();
        filter.ProcessKey(WinScanCodeMap.LeftCtrl, isDown: true, timestampMs: 500, layoutHasAltGr: true);
        filter.ProcessKey(WinScanCodeMap.RightAlt, isDown: true, timestampMs: 502, layoutHasAltGr: true);
        Assert.AreEqual(WinModifiers.None, filter.EffectiveModifiers);
        var afterRightAltUp = filter.ProcessKey(WinScanCodeMap.RightAlt, isDown: false, timestampMs: 700, layoutHasAltGr: true);
        Assert.AreEqual(WinModifiers.None, afterRightAltUp, "Releasing RightAlt before LeftCtrl must not flash phantom Control.");
        var afterLeftCtrlUp = filter.ProcessKey(WinScanCodeMap.LeftCtrl, isDown: false, timestampMs: 702, layoutHasAltGr: true);
        Assert.AreEqual(WinModifiers.None, afterLeftCtrlUp);
        Assert.IsFalse(filter.IsAltGrActive);

        // Defect #2(c): Pre-held AltGr on pointer-down snapshot must stay suppressed on ISO layout!
        filter.Reset();
        var preHeld = filter.SyncModifierSnapshot(
            leftCtrl: true, rightCtrl: false, leftAlt: false, rightAlt: true,
            leftShift: false, rightShift: false, leftWin: false, rightWin: false,
            layoutHasAltGr: true);
        Assert.AreEqual(WinModifiers.None, preHeld, "Pre-held AltGr on ISO layout must not leak Ctrl+Alt.");

        // Defect #3(a): v99 JSON with unknown future preset ID must STILL report future-version error!
        string v99FuturePreset = """
        {
          "version": 99,
          "platform": "windows",
          "activePreset": "futurePreset2028",
          "overrides": {}
        }
        """;
        var exFuture = Assert.ThrowsExactly<InvalidDataException>(() => store.ImportJson(v99FuturePreset));
        StringAssert.Contains(exFuture.Message, "更新版本");

        // Defect #3(b): version 0 rejected cleanly.
        Assert.ThrowsExactly<InvalidDataException>(() => store.ImportJson("""{"version":0,"activePreset":"inkstoneDefault","overrides":{}}"""));

        // Defect #3(c): Redundant override matching preset default AND malformed individual override stripped cleanly.
        string dirtyJson = """
        {
          "version": 1,
          "platform": "windows",
          "activePreset": "inkstoneDefault",
          "overrides": {
            "toolBrush": {
              "state": "bound",
              "binding": { "type": "key", "key": { "scanCode": 48, "extended": false, "modifiers": 0, "keyLabel": "B" } }
            },
            "toolEraser": {
              "state": "bogusState"
            },
            "toolSmudge": {
              "state": "bound",
              "binding": { "type": "unknownType" }
            },
            "toolLasso": {
              "state": "bound",
              "binding": { "type": "key", "key": { "scanCode": 20, "extended": false, "modifiers": 0, "keyLabel": "T" } }
            }
          }
        }
        """;
        var cleanStore = new ShortcutStore(inMemoryOnly: true);
        cleanStore.ImportJson(dirtyJson);
        Assert.IsFalse(cleanStore.IsCustomized(ShortcutAction.ToolBrush), "Redundant default override must be stripped.");
        Assert.AreEqual("E", cleanStore.GetDisplayString(ShortcutAction.ToolEraser));
        Assert.AreEqual("S", cleanStore.GetDisplayString(ShortcutAction.ToolSmudge));
        Assert.AreEqual("T", cleanStore.GetDisplayString(ShortcutAction.ToolLasso));
        Assert.AreEqual(1, cleanStore.CustomOverrideCount);
    }

    [TestMethod]
    public void ShortcutManagerViewModel_WeakReferenceNoLeak_RecordingTeardown_PeakModifier_AndConflictFallback()
    {
        var store = new ShortcutStore(inMemoryOnly: true);
        var uiPrefs = new ShortcutUiPreferencesStore(inMemoryOnly: true);
        using var vm = new ShortcutManagerViewModel(store, uiPrefs);

        // Audit #40: WindowTitle is always static "键盘快捷键".
        Assert.AreEqual("键盘快捷键", vm.WindowTitle);
        Assert.AreEqual(88, vm.VisibleActions.Count);

        // Audit #33-1 / C12: Repeated search rebuilds (25x) must allow old row ViewModels to be GC'd!
        static List<WeakReference> CaptureRowsAndRebuild(ShortcutManagerViewModel model)
        {
            var refs = new List<WeakReference>();
            foreach (var item in model.VisibleItems)
            {
                if (item is ShortcutActionRowModel row)
                    refs.Add(new WeakReference(row));
            }
            for (int i = 0; i < 25; i++)
            {
                model.ApplySearch(i % 2 == 0 ? "橡皮" : "笔刷");
            }
            model.ApplySearch(string.Empty);
            return refs;
        }

        var oldRefs = CaptureRowsAndRebuild(vm);
        Assert.IsTrue(oldRefs.Count >= 80);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        int survivors = oldRefs.Count(r => r.IsAlive);
        Assert.AreEqual(0, survivors, $"Expected 0 leaked ShortcutActionRowModel instances after 25 search rebuilds, got {survivors}.");

        // Regression #33-7: Clearing search restores full list & filter.
        Assert.AreEqual(ShortcutFilter.All, vm.SelectedFilter);
        Assert.AreEqual(88, vm.VisibleActions.Count);

        // Idempotent recording teardown + single-recorder invariant.
        vm.BeginRecording(ShortcutAction.ToolBrush);
        Assert.IsTrue(vm.IsRecording);
        Assert.AreEqual(1, vm.Recorder.ActiveSessionCount);
        vm.BeginRecording(ShortcutAction.ToolEraser);
        Assert.AreEqual(ShortcutAction.ToolEraser, vm.Recorder.RecordingAction);
        Assert.AreEqual(1, vm.Recorder.ActiveSessionCount);
        vm.StopRecording();
        vm.StopRecording(); // idempotent second call
        Assert.IsFalse(vm.IsRecording);
        Assert.AreEqual(0, vm.Recorder.ActiveSessionCount);

        // Peak-Modifier Commit: Ctrl + Alt held & released commits Ctrl+Alt + 拖动!
        vm.SelectFilter(ShortcutFilter.ForCategory(ShortcutCategory.CanvasGestures));
        Assert.AreEqual("键盘快捷键", vm.WindowTitle);
        Assert.AreEqual(5, vm.VisibleActions.Count);
        vm.BeginRecording(ShortcutAction.GestureResizeBrush);
        vm.Recorder.HandleKeyDown(WinScanCodeMap.LeftCtrl, 100, layoutHasAltGr: false);
        vm.Recorder.HandleKeyDown(WinScanCodeMap.LeftAlt, 120, layoutHasAltGr: false);
        vm.Recorder.HandleKeyUp(WinScanCodeMap.LeftAlt, 200, layoutHasAltGr: false);
        vm.Recorder.HandleKeyUp(WinScanCodeMap.LeftCtrl, 220, layoutHasAltGr: false);
        Assert.IsFalse(vm.IsRecording);
        Assert.AreEqual("Ctrl+Alt + 拖动", store.GetDisplayString(ShortcutAction.GestureResizeBrush));

        // Right-click/barrel capture inside capsule: Alt + Right button -> Alt + 右键拖动!
        vm.BeginRecording(ShortcutAction.GestureResizeBrush);
        vm.Recorder.HandleKeyDown(WinScanCodeMap.LeftAlt, 300, layoutHasAltGr: false);
        Assert.IsTrue(vm.Recorder.HandlePointerButtonInCapsule(GestureMouseButton.Right));
        Assert.IsFalse(vm.IsRecording);
        Assert.AreEqual("Alt + 右键拖动", store.GetDisplayString(ShortcutAction.GestureResizeBrush));

        // Inline zero-modal conflict feedback + atomic Swap & Replace.
        vm.SelectFilter(ShortcutFilter.All);
        var conflictRes = vm.ApplyRecordedBinding(ShortcutAction.ToolBrush, ShortcutBinding.FromKey(WinScanCodeMap.E));
        Assert.AreEqual(ShortcutAssignOutcome.Conflict, conflictRes.Outcome);
        var brushRow = vm.FindRow(ShortcutAction.ToolBrush)!;
        Assert.IsTrue(brushRow.IsConflictFeedback);
        Assert.IsTrue(brushRow.CanSwap);
        vm.ResolveConflictSwap(ShortcutAction.ToolBrush);
        Assert.AreEqual("E", store.GetDisplayString(ShortcutAction.ToolBrush));
        Assert.AreEqual("B", store.GetDisplayString(ShortcutAction.ToolEraser));
        Assert.IsFalse(brushRow.HasFeedback);

        // Regression #33-7: Conflict filter auto-falls back to All AND updates persisted LastFilter = "all".
        store.Assign(ShortcutBinding.FromKey(WinScanCodeMap.B), ShortcutAction.ToolBrush, force: true);
        Assert.IsTrue(vm.ShowConflictsFilter);
        vm.SelectFilter(ShortcutFilter.Conflicts);
        Assert.AreEqual(ShortcutFilter.Conflicts, vm.SelectedFilter);
        Assert.AreEqual("conflicts", uiPrefs.LastFilter);

        store.Reset(ShortcutAction.ToolBrush);
        store.Reset(ShortcutAction.ToolEraser);
        Assert.AreEqual(ShortcutFilter.All, vm.SelectedFilter);
        Assert.AreEqual("all", uiPrefs.LastFilter);
        Assert.AreEqual("键盘快捷键", vm.WindowTitle);
    }

    [TestMethod]
    public void ShortcutActionRouter_All83NonGestureActionsRouted_ReboundCtrlAndFix5aWork()
    {
        var store = new ShortcutStore(inMemoryOnly: true);
        var dispatcher = new CanvasKeyboardDispatcher(store);
        var nonGestures = CanvasKeyboardDispatcher.GetAllNonGestureActions();

        Assert.AreEqual(83, nonGestures.Length);
        Assert.AreEqual(83, ShortcutActionRouter.RoutedActions.Count);

        var target = new RecordingShortcutTarget();
        foreach (var action in nonGestures)
        {
            Assert.IsTrue(ShortcutActionRouter.CanRoute(action), $"Missing router entry for {action}");
            int before = target.Calls.Count;
            Assert.IsTrue(ShortcutActionRouter.Execute(action, target, store), $"Route failed for {action}");
            Assert.AreEqual(before + 1, target.Calls.Count, $"Route for {action} did not invoke target");
        }

        // Gestures must never be in the non-gesture command router.
        foreach (var action in ShortcutActionMetadata.AllActions.Where(a => a.Kind() == ShortcutKind.CanvasGesture))
            Assert.IsFalse(ShortcutActionRouter.CanRoute(action));

        // B4.1 / Audit #33-2: Rebind the 5 previously missed actions to Ctrl+<key> and verify end-to-end dispatch!
        var rebound = new (ShortcutAction Action, WinScanKey Key, string ExpectedCall)[]
        {
            (ShortcutAction.ToolCycleFill, WinScanCodeMap.F1, "SelectTool:Gradient"),
            (ShortcutAction.BrushSizeDecrease, WinScanCodeMap.F2, "AdjustBrushSizeBySteps:-1"),
            (ShortcutAction.BrushSizeIncrease, WinScanCodeMap.F3, "AdjustBrushSizeBySteps:1"),
            (ShortcutAction.BrushHardnessDecrease, WinScanCodeMap.F4, "AdjustHardnessByDelta:-0.05"),
            (ShortcutAction.BrushHardnessIncrease, WinScanCodeMap.F5, "AdjustHardnessByDelta:0.05"),
        };

        foreach (var (action, key, expectedCall) in rebound)
        {
            store.ReplaceConflicts(ShortcutBinding.FromKey(key, WinModifiers.Control), action);
            var dispatch = dispatcher.HandleKeyDown(key, WinModifiers.Control, isRepeat: false, InkTool.Brush, hasFloatingTransform: false, canvasOnly: false);
            Assert.AreEqual(CanvasKeyDispatchKind.Action, dispatch.Kind);
            Assert.AreEqual(action, dispatch.Action);

            target.Calls.Clear();
            target.ActiveFillTool = InkTool.Bucket;
            Assert.IsTrue(ShortcutActionRouter.Execute(dispatch.Action!.Value, target, store));
            Assert.AreEqual(expectedCall, target.Calls.Single());
        }

        // FIX-5(a): ToolBucket recalls lastFillTool (Gradient) when ToolGradient is unbound,
        // and pins strictly to Bucket once ToolGradient is bound!
        store.ApplyPreset(ShortcutPresetId.InkstoneDefault);
        target.ActiveFillTool = InkTool.Gradient;
        target.Calls.Clear();
        ShortcutActionRouter.Execute(ShortcutAction.ToolBucket, target, store);
        Assert.AreEqual("SelectTool:Gradient", target.Calls.Single());

        store.ReplaceConflicts(ShortcutBinding.FromKey(WinScanCodeMap.F6, WinModifiers.Control), ShortcutAction.ToolGradient);
        target.Calls.Clear();
        ShortcutActionRouter.Execute(ShortcutAction.ToolBucket, target, store);
        Assert.AreEqual("SelectTool:Bucket", target.Calls.Single());

        // Gallery allowed subset check.
        Assert.IsTrue(ShortcutActionRouter.IsAllowedInGallery(ShortcutAction.EditSearch));
        Assert.IsTrue(ShortcutActionRouter.IsAllowedInGallery(ShortcutAction.FileNew));
        Assert.IsTrue(ShortcutActionRouter.IsAllowedInGallery(ShortcutAction.FileOpen));
        Assert.IsTrue(ShortcutActionRouter.IsAllowedInGallery(ShortcutAction.FileReturnGallery));
        Assert.IsTrue(ShortcutActionRouter.IsAllowedInGallery(ShortcutAction.ViewToggleFullScreen));
        Assert.IsFalse(ShortcutActionRouter.IsAllowedInGallery(ShortcutAction.ToolBrush));
    }

    [TestMethod]
    public void WintabEraserDetector_RejectsNormalWacomNibs_AndDetectsTpsInvertAndEraserCursors()
    {
        // Normal drawing stylus nibs and mouse pucks MUST return false (Verifier #76 P0 regression).
        uint[] normalNibs = [0x0802u, 0x0822u, 0x0812u, 0x0804u, 0x0902u, 0x0912u, 0x0006u, 0x0007u, 0x0000u];
        foreach (uint csr in normalNibs)
        {
            Assert.IsFalse(WintabEraserDetector.IsWintabEraser(0u, csr), $"Normal nib 0x{csr:X4} must not be classified as eraser.");
            Assert.IsFalse(WintabEraserDetector.IsWintabEraser(0u, csr, "Grip Pen"), $"Normal nib 0x{csr:X4} ('Grip Pen') must not be eraser.");
        }

        // Universal PK_STATUS TPS_INVERT (0x0010) ALWAYS returns true regardless of CSR_TYPE.
        Assert.IsTrue(WintabEraserDetector.IsWintabEraser(WintabEraserDetector.TpsInvert, 0u));
        Assert.IsTrue(WintabEraserDetector.IsWintabEraser(WintabEraserDetector.TpsInvert, 0x0802u));

        // Wacom eraser cursors (bit 3 = 0x0008 set on stylus family) MUST return true.
        uint[] eraserCursors = [0x080Au, 0x082Au, 0x081Au, 0x091Au, 0x080Eu];
        foreach (uint csr in eraserCursors)
        {
            Assert.IsTrue(WintabEraserDetector.IsWintabEraser(0u, csr), $"Wacom eraser cursor 0x{csr:X4} must be detected.");
        }

        // Vendor-neutral CSR_NAME fallback for non-Wacom drivers omitting CSR_TYPE.
        Assert.IsTrue(WintabEraserDetector.IsWintabEraser(0u, 0u, "Stylus Eraser"));
        Assert.IsTrue(WintabEraserDetector.IsWintabEraser(0u, 0u, "笔尾橡皮"));
        Assert.IsFalse(WintabEraserDetector.IsWintabEraser(0u, 0u, "Stylus Tip"));
    }

    [TestMethod]
    public void ImportJson_RejectsCrossActionConflicts_DuplicateKeys_InvalidMouseButton_AndInvalidModifierBitsAtomically()
    {
        var store = new ShortcutStore(inMemoryOnly: true);
        Assert.AreEqual(ShortcutAssignOutcome.Assigned,
            store.Assign(ShortcutBinding.FromKey(WinScanCodeMap.T), ShortcutAction.ToolBrush).Outcome);
        var baseline = store.Configuration;
        int notifyCount = 0;
        store.Changed += () => notifyCount++;

        // 1. Key vs preset conflict: moving FileSave onto Ctrl+N (owned by FileNew) must reject atomically.
        string keyConflictJson = """
        {
          "version": 1,
          "platform": "windows",
          "activePreset": "inkstoneDefault",
          "overrides": {
            "fileSave": {
              "state": "bound",
              "binding": { "type": "key", "key": { "scanCode": 49, "extended": false, "modifiers": 1, "keyLabel": "N" } }
            }
          }
        }
        """;
        var keyEx = Assert.ThrowsExactly<InvalidDataException>(() => store.ImportJson(keyConflictJson));
        StringAssert.Contains(keyEx.Message, "冲突");
        Assert.AreEqual(baseline, store.Configuration);
        Assert.AreEqual(0, store.GetAllConflicts().Count);
        Assert.AreEqual(0, notifyCount);

        // 2. Gesture vs preset conflict: binding GesturePan to Alt+LeftDrag collides with GestureEyedropper.
        string gestureConflictJson = """
        {
          "version": 1,
          "platform": "windows",
          "activePreset": "inkstoneDefault",
          "overrides": {
            "gesturePan": {
              "state": "bound",
              "binding": { "type": "gesture", "gesture": { "scanCode": null, "extended": false, "modifiers": 2, "mouseButton": "left" } }
            }
          }
        }
        """;
        var gestEx = Assert.ThrowsExactly<InvalidDataException>(() => store.ImportJson(gestureConflictJson));
        StringAssert.Contains(gestEx.Message, "冲突");
        Assert.AreEqual(baseline, store.Configuration);

        // 3. Two overrides colliding with each other on an unused key (F6).
        string peerConflictJson = """
        {
          "version": 1,
          "platform": "windows",
          "activePreset": "inkstoneDefault",
          "overrides": {
            "toolBrush": {
              "state": "bound",
              "binding": { "type": "key", "key": { "scanCode": 64, "extended": false, "modifiers": 0, "keyLabel": "F6" } }
            },
            "toolEraser": {
              "state": "bound",
              "binding": { "type": "key", "key": { "scanCode": 64, "extended": false, "modifiers": 0, "keyLabel": "F6" } }
            }
          }
        }
        """;
        Assert.ThrowsExactly<InvalidDataException>(() => store.ImportJson(peerConflictJson));
        Assert.AreEqual(baseline, store.Configuration);

        // 4. Duplicate action keys inside overrides JSON object must reject atomically.
        string duplicateKeyJson = """
        {
          "version": 1,
          "platform": "windows",
          "activePreset": "inkstoneDefault",
          "overrides": {
            "toolBrush": {
              "state": "bound",
              "binding": { "type": "key", "key": { "scanCode": 64, "extended": false, "modifiers": 0, "keyLabel": "F6" } }
            },
            "toolBrush": {
              "state": "bound",
              "binding": { "type": "key", "key": { "scanCode": 65, "extended": false, "modifiers": 0, "keyLabel": "F7" } }
            }
          }
        }
        """;
        var dupEx = Assert.ThrowsExactly<InvalidDataException>(() => store.ImportJson(duplicateKeyJson));
        StringAssert.Contains(dupEx.Message, "重复");
        Assert.AreEqual(baseline, store.Configuration);

        // 5. Unknown mouseButton string must NOT silently coerce to Left.
        string badMouseButtonJson = """
        {
          "version": 1,
          "platform": "windows",
          "activePreset": "inkstoneDefault",
          "overrides": {
            "gestureResizeBrush": {
              "state": "bound",
              "binding": { "type": "gesture", "gesture": { "scanCode": null, "extended": false, "modifiers": 2, "mouseButton": "righ" } }
            }
          }
        }
        """;
        var mbEx = Assert.ThrowsExactly<InvalidDataException>(() => store.ImportJson(badMouseButtonJson));
        StringAssert.Contains(mbEx.Message, "鼠标按键");
        Assert.AreEqual(baseline, store.Configuration);

        // 6. Invalid modifier high bits (>= 16) must be rejected instead of silently masked.
        string badModKeyJson = """
        {
          "version": 1,
          "platform": "windows",
          "activePreset": "inkstoneDefault",
          "overrides": {
            "toolBrush": {
              "state": "bound",
              "binding": { "type": "key", "key": { "scanCode": 64, "extended": false, "modifiers": 16, "keyLabel": "F6" } }
            }
          }
        }
        """;
        Assert.ThrowsExactly<InvalidDataException>(() => store.ImportJson(badModKeyJson));
        Assert.AreEqual(baseline, store.Configuration);

        string badModGestureJson = """
        {
          "version": 1,
          "platform": "windows",
          "activePreset": "inkstoneDefault",
          "overrides": {
            "gestureResizeBrush": {
              "state": "bound",
              "binding": { "type": "gesture", "gesture": { "scanCode": null, "extended": false, "modifiers": 34, "mouseButton": "right" } }
            }
          }
        }
        """;
        Assert.ThrowsExactly<InvalidDataException>(() => store.ImportJson(badModGestureJson));
        Assert.AreEqual(baseline, store.Configuration);
        Assert.AreEqual(0, notifyCount, "Rejected imports must never emit Changed notifications.");
    }

    [TestMethod]
    public void TryReset_AndViewModelResetAction_DetectConflicts_SupportForceOverride_AndSurfaceInlineConflictUi()
    {
        var store = new ShortcutStore(inMemoryOnly: true);
        var uiPrefs = new ShortcutUiPreferencesStore(inMemoryOnly: true);
        using var vm = new ShortcutManagerViewModel(store, uiPrefs);

        // Move default Brush key ('B') onto PanelReference (unbinding ToolBrush via ReplaceConflicts).
        var keyB = ShortcutBinding.FromKey(WinScanCodeMap.B);
        store.ReplaceConflicts(keyB, ShortcutAction.PanelReference);
        Assert.IsNull(store.GetBinding(ShortcutAction.ToolBrush));
        Assert.AreEqual("B", store.GetDisplayString(ShortcutAction.PanelReference));

        // Conflict-aware TryReset(force: false) must detect collision with PanelReference without mutating.
        var resetConflict = store.TryReset(ShortcutAction.ToolBrush, force: false);
        Assert.AreEqual(ShortcutAssignOutcome.Conflict, resetConflict.Outcome);
        CollectionAssert.AreEqual(new[] { ShortcutAction.PanelReference }, resetConflict.ConflictingActions!.ToArray());
        Assert.IsNull(store.GetBinding(ShortcutAction.ToolBrush));
        Assert.AreEqual(0, store.GetAllConflicts().Count);

        // ViewModel.ResetAction surfaces inline conflict UI instead of creating a silent conflict.
        var vmResult = vm.ResetAction(ShortcutAction.ToolBrush);
        Assert.AreEqual(ShortcutAssignOutcome.Conflict, vmResult.Outcome);
        var brushRow = vm.FindRow(ShortcutAction.ToolBrush)!;
        Assert.IsTrue(brushRow.IsConflictFeedback);
        Assert.AreEqual(keyB, brushRow.PendingConflictBinding);

        // Resolving via Replace cleanly restores ToolBrush='B' and unbinds PanelReference.
        vm.ResolveConflictReplace(ShortcutAction.ToolBrush);
        Assert.AreEqual("B", store.GetDisplayString(ShortcutAction.ToolBrush));
        Assert.IsNull(store.GetBinding(ShortcutAction.PanelReference));
        Assert.AreEqual(0, store.GetAllConflicts().Count);
        Assert.IsFalse(brushRow.HasFeedback);

        // Force reset clears colliding action atomically.
        store.ReplaceConflicts(keyB, ShortcutAction.PanelReference);
        var forceReset = store.TryReset(ShortcutAction.ToolBrush, force: true);
        Assert.AreEqual(ShortcutAssignOutcome.Assigned, forceReset.Outcome);
        Assert.AreEqual("B", store.GetDisplayString(ShortcutAction.ToolBrush));
        Assert.IsNull(store.GetBinding(ShortcutAction.PanelReference));
        Assert.AreEqual(0, store.GetAllConflicts().Count);
    }

    private sealed class RecordingShortcutTarget : IShortcutActionTarget
    {
        public List<string> Calls { get; } = [];
        public InkTool ActiveFillTool { get; set; } = InkTool.Bucket;

        public void SelectTool(InkTool tool) => Calls.Add($"SelectTool:{tool}");
        public void ToggleWillowMode() => Calls.Add("ToggleWillowMode");
        public void ToggleEyedropperSampleSource() => Calls.Add("ToggleEyedropperSampleSource");
        public void AdjustBrushSizeBySteps(int steps) => Calls.Add($"AdjustBrushSizeBySteps:{steps}");
        public void AdjustHardnessByDelta(float delta) => Calls.Add($"AdjustHardnessByDelta:{delta:0.##}");
        public void ToggleTransparentForeground() => Calls.Add("ToggleTransparentForeground");
        public void ToggleBackgroundTransparent() => Calls.Add("ToggleBackgroundTransparent");
        public void SwapColors() => Calls.Add("SwapColors");
        public void ResetColors() => Calls.Add("ResetColors");
        public void SyncEraserToCurrentBrush() => Calls.Add("SyncEraserToCurrentBrush");
        public void TogglePigmentMixing() => Calls.Add("TogglePigmentMixing");
        public void TogglePressureSize() => Calls.Add("TogglePressureSize");
        public void TogglePressureOpacity() => Calls.Add("TogglePressureOpacity");
        public void TogglePressureFlow() => Calls.Add("TogglePressureFlow");
        public void ToggleSmudgeAxisLock() => Calls.Add("ToggleSmudgeAxisLock");
        public void FitToWindow() => Calls.Add("FitToWindow");
        public void ActualPixels() => Calls.Add("ActualPixels");
        public void ZoomIn() => Calls.Add("ZoomIn");
        public void ZoomOut() => Calls.Add("ZoomOut");
        public void FlipViewHorizontal() => Calls.Add("FlipViewHorizontal");
        public void FlipViewVertical() => Calls.Add("FlipViewVertical");
        public void RotateViewLeft15() => Calls.Add("RotateViewLeft15");
        public void RotateViewRight15() => Calls.Add("RotateViewRight15");
        public void ResetViewOrientation() => Calls.Add("ResetViewOrientation");
        public void ToggleFullScreen() => Calls.Add("ToggleFullScreen");
        public void AddPaintLayer() => Calls.Add("AddPaintLayer");
        public void AddGroupLayer() => Calls.Add("AddGroupLayer");
        public void GroupActiveLayer() => Calls.Add("GroupActiveLayer");
        public void ToggleActiveLayerVisible() => Calls.Add("ToggleActiveLayerVisible");
        public void DuplicateActiveLayer() => Calls.Add("DuplicateActiveLayer");
        public void RenameActiveLayer() => Calls.Add("RenameActiveLayer");
        public void ShiftActiveLayer(int delta) => Calls.Add($"ShiftActiveLayer:{delta}");
        public void ToggleActiveClip() => Calls.Add("ToggleActiveClip");
        public void ToggleActiveAlphaLock() => Calls.Add("ToggleActiveAlphaLock");
        public void SelectActiveLayerAlpha() => Calls.Add("SelectActiveLayerAlpha");
        public void MergeDown() => Calls.Add("MergeDown");
        public void MergeGroup() => Calls.Add("MergeGroup");
        public void MergeVisible() => Calls.Add("MergeVisible");
        public void RemoveActiveLayer() => Calls.Add("RemoveActiveLayer");
        public void ToggleMaskSoloPreview() => Calls.Add("ToggleMaskSoloPreview");
        public void ToggleActiveLayerMaskEnabled() => Calls.Add("ToggleActiveLayerMaskEnabled");
        public void ClearSelection() => Calls.Add("ClearSelection");
        public void InvertSelection() => Calls.Add("InvertSelection");
        public void RequestRefineSelectionDialog() => Calls.Add("RequestRefineSelectionDialog");
        public void FillForeground() => Calls.Add("FillForeground");
        public void FillBackground() => Calls.Add("FillBackground");
        public void ClearPixels() => Calls.Add("ClearPixels");
        public void TransformFlipHorizontal() => Calls.Add("TransformFlipHorizontal");
        public void TransformFlipVertical() => Calls.Add("TransformFlipVertical");
        public void TransformRotate90CW() => Calls.Add("TransformRotate90CW");
        public void Undo() => Calls.Add("Undo");
        public void Redo() => Calls.Add("Redo");
        public void RequestFocusSearch() => Calls.Add("RequestFocusSearch");
        public void RequestNewCanvasDialog() => Calls.Add("RequestNewCanvasDialog");
        public void RequestOpenFileDialog() => Calls.Add("RequestOpenFileDialog");
        public void RequestPlaceImageDialog() => Calls.Add("RequestPlaceImageDialog");
        public void RequestCanvasPropertiesDialog() => Calls.Add("RequestCanvasPropertiesDialog");
        public void ToggleGallery() => Calls.Add("ToggleGallery");
        public void SaveDocument() => Calls.Add("SaveDocument");
        public void RequestSaveAsDialog() => Calls.Add("RequestSaveAsDialog");
        public void RequestExportDialog() => Calls.Add("RequestExportDialog");
        public void ToggleInspector() => Calls.Add("ToggleInspector");
        public void RequestShowBrushLibrary() => Calls.Add("RequestShowBrushLibrary");
        public void RequestShowBrushParameters() => Calls.Add("RequestShowBrushParameters");
        public void ToggleReferenceImage() => Calls.Add("ToggleReferenceImage");
        public void RequestShowGradientPanel() => Calls.Add("RequestShowGradientPanel");
    }
}
