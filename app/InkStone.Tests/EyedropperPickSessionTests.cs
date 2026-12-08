using System;
using System.Collections.Generic;
using InkStone.App.Models;
using InkStone.App.Native;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InkStone.Tests;

[TestClass]
public sealed class EyedropperPickSessionTests
{
    [TestMethod]
    public void Sample_SynchronousStateSyncedReentry_DoesNotRecurseAndUpdatesLoupeOnce()
    {
        var session = new EyedropperPickSession();
        var colorState = new TransparentColorState();
        RgbColor sampledBlue = RgbColor.FromHex(0x2266EE);

        int sampleCalls = 0;
        int applyCalls = 0;
        int stateSyncCallbacks = 0;
        int loupeUpdates = 0;
        (RgbColor? Prev, RgbColor? Cur, string? Badge) lastLoupe = default;

        void OnStateSynced()
        {
            stateSyncCallbacks++;
            // Reproduce CanvasControl.OnViewModelStateSynced: when StateSynced fires during an active Pick,
            // it attempts to resample with forceSample: true. Before the fix, SetForegroundColor -> StateSynced
            // -> Sample(forceSample: true) -> SetForegroundColor caused a deterministic StackOverflow (0xC00000FD).
            if (session.CanResampleOnStateSync)
            {
                InvokeSample(forceSample: true);
            }
            else
            {
                // Even if a caller invokes Sample directly without checking CanResampleOnStateSync,
                // Sample itself must reject re-entry.
                bool reentered = InvokeSample(forceSample: true);
                Assert.IsFalse(reentered, "Direct re-entry into EyedropperPickSession.Sample must be blocked.");
            }
        }

        bool InvokeSample(bool forceSample) => session.Sample(
            docX: 120.4,
            docY: 80.7,
            forceSample: forceSample,
            isEditingMask: false,
            sampleSource: InkEyedropperSampleSource.AllLayers,
            isActiveLayerEffectivelyVisible: true,
            isTransparentForeground: colorState.IsTransparentForeground,
            currentForegroundColor: colorState.Foreground,
            samplePixel: (_, _, _, _) =>
            {
                sampleCalls++;
                return sampledBlue;
            },
            applyForegroundColor: c =>
            {
                applyCalls++;
                colorState.SetForegroundColor(c, remember: false);
                OnStateSynced();
            },
            notifyHiddenLayer: _ => Assert.Fail("Layer is visible; hidden toast should not fire."),
            updateLoupe: (prev, cur, badge) =>
            {
                loupeUpdates++;
                lastLoupe = (prev, cur, badge);
            });

        RgbColor initialFg = colorState.Foreground;
        session.Begin(initialFg);

        Assert.IsTrue(InvokeSample(forceSample: true));
        Assert.AreEqual(1, sampleCalls);
        Assert.AreEqual(1, applyCalls);
        Assert.AreEqual(1, stateSyncCallbacks);
        Assert.AreEqual(1, loupeUpdates);
        Assert.AreEqual(sampledBlue, colorState.Foreground);
        Assert.AreEqual(initialFg, lastLoupe.Prev);
        Assert.AreEqual(sampledBlue, lastLoupe.Cur);
        Assert.IsNull(lastLoupe.Badge);
        Assert.IsTrue(session.DidSample);
        Assert.IsFalse(session.IsSampling);
        Assert.IsTrue(session.CanResampleOnStateSync);
    }

    [TestMethod]
    public void ExternalStateSyncMidPick_ResamplesWithNewSourceWithoutRecursing()
    {
        var session = new EyedropperPickSession();
        var colorState = new TransparentColorState();
        RgbColor allLayersColor = RgbColor.FromHex(0xAA3333);
        RgbColor currentLayerColor = RgbColor.FromHex(0x33AA44);
        var source = InkEyedropperSampleSource.AllLayers;

        int applyCalls = 0;
        (RgbColor? Prev, RgbColor? Cur, string? Badge) lastLoupe = default;

        void FireStateSynced()
        {
            if (session.CanResampleOnStateSync)
            {
                SampleAtCurrentPos(forceSample: true);
            }
        }

        void SampleAtCurrentPos(bool forceSample) => session.Sample(
            docX: 64.2,
            docY: 64.8,
            forceSample: forceSample,
            isEditingMask: false,
            sampleSource: source,
            isActiveLayerEffectivelyVisible: true,
            isTransparentForeground: colorState.IsTransparentForeground,
            currentForegroundColor: colorState.Foreground,
            samplePixel: (_, _, src, _) => src == InkEyedropperSampleSource.AllLayers ? allLayersColor : currentLayerColor,
            applyForegroundColor: c =>
            {
                applyCalls++;
                colorState.SetForegroundColor(c, remember: false);
                FireStateSynced();
            },
            notifyHiddenLayer: _ => Assert.Fail("Unexpected hidden toast"),
            updateLoupe: (prev, cur, badge) => lastLoupe = (prev, cur, badge));

        session.Begin(colorState.Foreground);
        SampleAtCurrentPos(forceSample: true);
        Assert.AreEqual(allLayersColor, colorState.Foreground);
        Assert.AreEqual(1, applyCalls);
        Assert.IsNull(lastLoupe.Badge);

        // User toggles Shift+I (AllLayers -> CurrentLayer) while holding the eyedropper down.
        source = InkEyedropperSampleSource.CurrentLayer;
        FireStateSynced();

        Assert.AreEqual(currentLayerColor, colorState.Foreground);
        Assert.AreEqual(2, applyCalls);
        Assert.AreEqual(currentLayerColor, lastLoupe.Cur);
        Assert.AreEqual("当前图层", lastLoupe.Badge);
    }

    [TestMethod]
    public void Sample_SkipsRedundantApplyWhenOpaqueColorUnchanged_ButExitsTransparentForeground()
    {
        var session = new EyedropperPickSession();
        var colorState = new TransparentColorState();
        RgbColor sameColor = colorState.Foreground;
        int applyCalls = 0;

        // 1. Opaque FG already equals sampled color -> no redundant apply/StateSynced during drag
        session.Begin(sameColor);
        session.Sample(
            10, 10, forceSample: true,
            isEditingMask: false,
            sampleSource: InkEyedropperSampleSource.AllLayers,
            isActiveLayerEffectivelyVisible: true,
            isTransparentForeground: colorState.IsTransparentForeground,
            currentForegroundColor: colorState.Foreground,
            samplePixel: (_, _, _, _) => sameColor,
            applyForegroundColor: c => { applyCalls++; colorState.SetForegroundColor(c, remember: false); },
            notifyHiddenLayer: _ => { },
            updateLoupe: (_, _, _) => { });

        Assert.AreEqual(0, applyCalls, "Sampling the already-active opaque color should not redundantly fire SetForegroundColor.");
        Assert.IsTrue(session.DidSample);

        // 2. Transparent FG with the same hidden RGB -> MUST apply to exit transparent foreground mode
        colorState.ToggleTransparentInk();
        Assert.IsTrue(colorState.IsTransparentForeground);

        session.Begin(null);
        session.Sample(
            10, 10, forceSample: true,
            isEditingMask: false,
            sampleSource: InkEyedropperSampleSource.AllLayers,
            isActiveLayerEffectivelyVisible: true,
            isTransparentForeground: colorState.IsTransparentForeground,
            currentForegroundColor: colorState.Foreground,
            samplePixel: (_, _, _, _) => sameColor,
            applyForegroundColor: c => { applyCalls++; colorState.SetForegroundColor(c, remember: false); },
            notifyHiddenLayer: _ => { },
            updateLoupe: (_, _, _) => { });

        Assert.AreEqual(1, applyCalls, "Sampling while foreground is transparent must exit transparent foreground even when RGB matches.");
        Assert.IsFalse(colorState.IsTransparentForeground);
    }

    [TestMethod]
    public void FinishAndCancelDuringApply_HideLoupeAndPreventPostFinishReentry()
    {
        var session = new EyedropperPickSession();
        RgbColor red = RgbColor.FromHex(0xEE2222);
        int loupeShownCount = 0;
        int loupeHiddenCount = 0;

        // Case 1: Reset/Cancel triggered synchronously inside applyForegroundColor must not re-show loupe.
        session.Begin(RgbColor.FromHex(0x111111));
        session.Sample(
            5, 5, forceSample: true,
            isEditingMask: false,
            sampleSource: InkEyedropperSampleSource.AllLayers,
            isActiveLayerEffectivelyVisible: true,
            isTransparentForeground: false,
            currentForegroundColor: RgbColor.FromHex(0x111111),
            samplePixel: (_, _, _, _) => red,
            applyForegroundColor: _ => session.Reset(() => loupeHiddenCount++),
            notifyHiddenLayer: _ => { },
            updateLoupe: (_, _, _) => loupeShownCount++);

        Assert.IsFalse(session.IsActive);
        Assert.AreEqual(1, loupeHiddenCount);
        Assert.AreEqual(0, loupeShownCount, "Canceled pick gesture must not re-show the loupe after Reset.");

        // Case 2: Finish resets session before caller commits foreground color so StateSynced cannot re-enter.
        loupeShownCount = 0;
        loupeHiddenCount = 0;
        session.Begin(RgbColor.FromHex(0x111111));
        bool didSample = session.Finish(
            12, 12,
            isEditingMask: false,
            sampleSource: InkEyedropperSampleSource.AllLayers,
            isActiveLayerEffectivelyVisible: true,
            isTransparentForeground: false,
            currentForegroundColor: RgbColor.FromHex(0x111111),
            samplePixel: (_, _, _, _) => red,
            applyForegroundColor: _ => { },
            notifyHiddenLayer: _ => { },
            updateLoupe: (_, _, _) => loupeShownCount++,
            hideLoupe: () => loupeHiddenCount++);

        Assert.IsTrue(didSample);
        Assert.IsFalse(session.IsActive);
        Assert.IsFalse(session.CanResampleOnStateSync);
        Assert.AreEqual(1, loupeHiddenCount);
    }

    [TestMethod]
    public void HiddenCurrentLayer_ShowsToastOnce_AndTransparentHitIsNonDestructive()
    {
        var session = new EyedropperPickSession();
        var toasts = new List<string>();
        int applyCalls = 0;
        (RgbColor? Prev, RgbColor? Cur, string? Badge) lastLoupe = default;

        session.Begin(RgbColor.FromHex(0x123456));

        for (int i = 0; i < 3; i++)
        {
            session.Sample(
                10 + i, 20, forceSample: false,
                isEditingMask: false,
                sampleSource: InkEyedropperSampleSource.CurrentLayer,
                isActiveLayerEffectivelyVisible: false,
                isTransparentForeground: false,
                currentForegroundColor: RgbColor.FromHex(0x123456),
                samplePixel: (_, _, _, _) => RgbColor.FromHex(0xFFFFFF),
                applyForegroundColor: _ => applyCalls++,
                notifyHiddenLayer: msg => toasts.Add(msg),
                updateLoupe: (prev, cur, badge) => lastLoupe = (prev, cur, badge));
        }

        Assert.AreEqual(1, toasts.Count);
        Assert.AreEqual("当前图层已隐藏", toasts[0]);
        Assert.AreEqual(0, applyCalls);
        Assert.IsNull(lastLoupe.Cur);
        Assert.AreEqual("当前图层", lastLoupe.Badge);

        // Transparent pixel on visible layer: non-destructive, DidSample stays false.
        session.Sample(
            30, 40, forceSample: true,
            isEditingMask: false,
            sampleSource: InkEyedropperSampleSource.CurrentLayer,
            isActiveLayerEffectivelyVisible: true,
            isTransparentForeground: false,
            currentForegroundColor: RgbColor.FromHex(0x123456),
            samplePixel: (_, _, _, _) => null,
            applyForegroundColor: _ => applyCalls++,
            notifyHiddenLayer: msg => toasts.Add(msg),
            updateLoupe: (prev, cur, badge) => lastLoupe = (prev, cur, badge));

        Assert.AreEqual(0, applyCalls);
        Assert.IsFalse(session.DidSample);
        Assert.IsNull(lastLoupe.Cur);
    }
}
