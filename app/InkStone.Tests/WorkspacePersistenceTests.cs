using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using InkStone.App.Models;
using InkStone.App.Native;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InkStone.Tests;

[TestClass]
public sealed class WorkspacePersistenceTests
{
    [TestMethod]
    public void ExpandedBrushGroups_DistinguishesNullOmitted_ExplicitEmpty_Valid_AndAllInvalid()
    {
        // 1. Omitted field -> null -> default all 4 groups expanded.
        var omitted = JsonSerializer.Deserialize<WorkspaceStateModel>("{}")!;
        Assert.IsNull(omitted.ExpandedBrushGroups);
        var omittedUi = WorkspaceMigration.NormalizeWorkspaceState(omitted);
        Assert.AreEqual(4, omittedUi.ExpandedBrushGroups.Count);
        Assert.IsTrue(omittedUi.ExpandedBrushGroups.Contains(InkBrushPresetGroup.Painting));
        Assert.IsTrue(omittedUi.ExpandedBrushGroups.Contains(InkBrushPresetGroup.Sketching));
        Assert.IsTrue(omittedUi.ExpandedBrushGroups.Contains(InkBrushPresetGroup.Texture));
        Assert.IsTrue(omittedUi.ExpandedBrushGroups.Contains(InkBrushPresetGroup.Custom));

        // 2. Explicit JSON null -> default all 4 groups expanded without throwing.
        var explicitNull = JsonSerializer.Deserialize<WorkspaceStateModel>("""{"expandedBrushGroups": null}""")!;
        Assert.IsNull(explicitNull.ExpandedBrushGroups);
        var nullUi = WorkspaceMigration.NormalizeWorkspaceState(explicitNull);
        Assert.AreEqual(4, nullUi.ExpandedBrushGroups.Count);

        // 3. Explicit empty array [] -> preserves all-collapsed state!
        var allCollapsed = JsonSerializer.Deserialize<WorkspaceStateModel>("""{"expandedBrushGroups": []}""")!;
        Assert.IsNotNull(allCollapsed.ExpandedBrushGroups);
        Assert.AreEqual(0, allCollapsed.ExpandedBrushGroups.Count);
        var collapsedUi = WorkspaceMigration.NormalizeWorkspaceState(allCollapsed);
        Assert.AreEqual(0, collapsedUi.ExpandedBrushGroups.Count, "Explicit [] must preserve user's all-collapsed state.");

        // 4. Valid subset with duplicates and unknown enum values -> keeps only valid distinct groups.
        var mixed = JsonSerializer.Deserialize<WorkspaceStateModel>("""{"expandedBrushGroups": [3, 1, 3, 999, -2]}""")!;
        var mixedUi = WorkspaceMigration.NormalizeWorkspaceState(mixed);
        CollectionAssert.AreEquivalent(
            new[] { InkBrushPresetGroup.Sketching, InkBrushPresetGroup.Custom },
            mixedUi.ExpandedBrushGroups.ToArray());

        // 5. Non-empty list with ONLY invalid enum values -> falls back to all 4 default groups.
        var allInvalid = JsonSerializer.Deserialize<WorkspaceStateModel>("""{"expandedBrushGroups": [99, -1, 42]}""")!;
        var invalidUi = WorkspaceMigration.NormalizeWorkspaceState(allInvalid);
        Assert.AreEqual(4, invalidUi.ExpandedBrushGroups.Count);
    }

    [TestMethod]
    public void NullColorLists_NormalizeSafelyWithoutThrowing()
    {
        string json = """
        {
          "recentHex": null,
          "customPaletteHex": null,
          "expandedBrushGroups": [0]
        }
        """;
        var state = JsonSerializer.Deserialize<WorkspaceStateModel>(json)!;
        var ui = WorkspaceMigration.NormalizeWorkspaceState(state);

        Assert.AreEqual(0, ui.RecentHex.Count);
        Assert.AreEqual(0, ui.CustomPaletteHex.Count);
        CollectionAssert.AreEquivalent(new[] { InkBrushPresetGroup.Painting }, ui.ExpandedBrushGroups.ToArray());

        // Whitespace-only entries inside lists are filtered cleanly.
        var withBlanks = new WorkspaceStateModel
        {
            RecentHex = ["#112233", "   ", "#AABBCC"],
            CustomPaletteHex = ["", "#FF0000"],
        };
        var cleanUi = WorkspaceMigration.NormalizeWorkspaceState(withBlanks);
        CollectionAssert.AreEqual(new[] { "#112233", "#AABBCC" }, cleanUi.RecentHex.ToArray());
        CollectionAssert.AreEqual(new[] { "#FF0000" }, cleanUi.CustomPaletteHex.ToArray());
    }

    [TestMethod]
    public void InspectorSplitRatio_ClampsValidRange_AndFallsBackOnInvalidValues()
    {
        Assert.AreEqual(0.5, WorkspaceMigration.NormalizeInspectorSplitRatio(0.0), 1e-6);
        Assert.AreEqual(0.5, WorkspaceMigration.NormalizeInspectorSplitRatio(-0.3), 1e-6);
        Assert.AreEqual(0.5, WorkspaceMigration.NormalizeInspectorSplitRatio(double.NaN), 1e-6);
        Assert.AreEqual(0.5, WorkspaceMigration.NormalizeInspectorSplitRatio(double.PositiveInfinity), 1e-6);
        Assert.AreEqual(0.5, WorkspaceMigration.NormalizeInspectorSplitRatio(double.NegativeInfinity), 1e-6);

        Assert.AreEqual(0.25, WorkspaceMigration.NormalizeInspectorSplitRatio(0.10), 1e-6);
        Assert.AreEqual(0.25, WorkspaceMigration.NormalizeInspectorSplitRatio(0.25), 1e-6);
        Assert.AreEqual(0.62, WorkspaceMigration.NormalizeInspectorSplitRatio(0.62), 1e-6);
        Assert.AreEqual(0.75, WorkspaceMigration.NormalizeInspectorSplitRatio(0.75), 1e-6);
        Assert.AreEqual(0.75, WorkspaceMigration.NormalizeInspectorSplitRatio(0.95), 1e-6);

        // Round-trip through WorkspaceStateModel JSON.
        var state = JsonSerializer.Deserialize<WorkspaceStateModel>("""{"inspectorSplitRatio": 0.64}""")!;
        Assert.AreEqual(0.64, WorkspaceMigration.NormalizeWorkspaceState(state).InspectorSplitRatio, 1e-6);

        var defaultState = JsonSerializer.Deserialize<WorkspaceStateModel>("{}")!;
        Assert.AreEqual(0.5, WorkspaceMigration.NormalizeWorkspaceState(defaultState).InspectorSplitRatio, 1e-6);
    }
}
