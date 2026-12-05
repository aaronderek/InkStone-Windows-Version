using System.Collections.Generic;
using InkStone.App.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InkStone.Tests;

[TestClass]
public sealed class TopmostPolicyTests
{
    [TestMethod]
    public void NestedRefCountedSuspend_LowersOnce_AndRestoresOnlyStillRegisteredAndPinnedWindows()
    {
        var coordinator = new TopmostSuspensionCoordinator<string>();

        bool refPinned = true;
        var refCalls = new List<bool>();
        coordinator.Register("ref", () => refPinned, v => refCalls.Add(v));

        bool unpinnedPinned = false;
        var unpinnedCalls = new List<bool>();
        coordinator.Register("unpinned", () => unpinnedPinned, v => unpinnedCalls.Add(v));

        bool closingPinned = true;
        var closingCalls = new List<bool>();
        coordinator.Register("closing", () => closingPinned, v => closingCalls.Add(v));

        bool unpinnedDuringModal = true;
        var unpinnedDuringCalls = new List<bool>();
        coordinator.Register("toggleOff", () => unpinnedDuringModal, v => unpinnedDuringCalls.Add(v));

        // Depth 0 -> 1 lowers only currently-pinned windows.
        var outer = coordinator.Suspend();
        Assert.AreEqual(1, coordinator.SuspensionDepth);
        Assert.IsTrue(coordinator.IsSuspended);
        CollectionAssert.AreEqual(new[] { false }, refCalls);
        Assert.AreEqual(0, unpinnedCalls.Count, "Unpinned window must not receive redundant SetTopmost calls.");
        CollectionAssert.AreEqual(new[] { false }, closingCalls);
        CollectionAssert.AreEqual(new[] { false }, unpinnedDuringCalls);

        // Nested suspend increments depth without redundant SetTopmost(false) calls.
        var inner = coordinator.Suspend();
        Assert.AreEqual(2, coordinator.SuspensionDepth);
        Assert.AreEqual(1, refCalls.Count);

        // Window closes while modal is open -> unregistered -> must NOT be restored.
        Assert.IsTrue(coordinator.Unregister("closing"));

        // User unpins toggleOff while modal is open -> must NOT be restored.
        unpinnedDuringModal = false;

        // Disposing inner (depth 2 -> 1) must NOT restore yet.
        inner.Dispose();
        Assert.AreEqual(1, coordinator.SuspensionDepth);
        CollectionAssert.AreEqual(new[] { false }, refCalls);

        // Idempotent second Dispose on inner must NOT drop depth below 1!
        inner.Dispose();
        Assert.AreEqual(1, coordinator.SuspensionDepth);
        CollectionAssert.AreEqual(new[] { false }, refCalls);

        // Disposing outer (depth 1 -> 0) restores ONLY "ref".
        outer.Dispose();
        Assert.AreEqual(0, coordinator.SuspensionDepth);
        Assert.IsFalse(coordinator.IsSuspended);
        CollectionAssert.AreEqual(new[] { false, true }, refCalls);
        Assert.AreEqual(0, unpinnedCalls.Count);
        CollectionAssert.AreEqual(new[] { false }, closingCalls, "Unregistered window must not be restored.");
        CollectionAssert.AreEqual(new[] { false }, unpinnedDuringCalls, "Window unpinned during suspension must not be restored.");

        // Idempotent second Dispose on outer is a no-op.
        outer.Dispose();
        Assert.AreEqual(0, coordinator.SuspensionDepth);
        CollectionAssert.AreEqual(new[] { false, true }, refCalls);
    }

    [TestMethod]
    public void PinningWhileAPickerIsOpen_DefersTopmostUntilTheLastPickerCloses()
    {
        var coordinator = new TopmostSuspensionCoordinator<int>();
        bool pinned = false;
        var calls = new List<bool>();
        coordinator.Register(1, () => pinned, calls.Add);
        using (coordinator.Suspend())
        {
            using (coordinator.Suspend())
            {
                pinned = true;
                coordinator.ApplyPinPreference(1);
            }
            Assert.IsEmpty(calls);
        }
        CollectionAssert.AreEqual(new[] { true }, calls);
        pinned = false;
        coordinator.ApplyPinPreference(1);
        CollectionAssert.AreEqual(new[] { true, false }, calls);
    }

    [TestMethod]
    public void WindowRegisteredWhileSuspended_IsLoweredImmediately_AndRestoredOnExit()
    {
        var coordinator = new TopmostSuspensionCoordinator<int>();
        bool pinned = true;
        var calls = new List<bool>();

        using (coordinator.Suspend())
        {
            coordinator.Register(42, () => pinned, v => calls.Add(v));
            CollectionAssert.AreEqual(new[] { false }, calls);
        }

        CollectionAssert.AreEqual(new[] { false, true }, calls);
    }
}
