using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using InkStone.App.Shortcuts;
using InkStone.App.WhatsNew;

namespace InkStone.Tests;

[TestClass]
public sealed class WhatsNewTests
{
    private sealed class StubShortcutDisplayProvider : IShortcutDisplayProvider
    {
        private readonly Dictionary<ShortcutAction, string[]> _tokens = new();

        public event Action? Changed;

        public void Set(ShortcutAction action, params string[] tokens)
        {
            _tokens[action] = tokens;
        }

        public void Unbind(ShortcutAction action) => _tokens.Remove(action);

        public void RaiseChanged() => Changed?.Invoke();

        public string? GetDisplayString(ShortcutAction action) =>
            _tokens.TryGetValue(action, out string[]? tokens) && tokens.Length > 0
                ? string.Join("+", tokens)
                : null;

        public string[] GetDisplayTokens(ShortcutAction action) =>
            _tokens.TryGetValue(action, out string[]? tokens) ? tokens : [];

        public string FormatTooltip(string baseText, ShortcutAction action, string? extra = null) => baseText;
        public string FormatTooltipWithParens(string baseText, ShortcutAction action) => baseText;
        public string FormatToastWithKey(string prefix, ShortcutAction action, string keyClausePrefix, string keyClauseSuffix) => prefix;
        public string FormatShortcut(ShortcutAction action) => GetDisplayString(action) ?? string.Empty;
    }

    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"InkStone-WhatsNewTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [TestMethod]
    public void FreshInstall_Upgrade_And_AlreadySeen_VersionGating()
    {
        string tempDir = CreateTempDir();
        try
        {
            var store = new FileWhatsNewStateStore(tempDir);
            var state = new WhatsNewState(store);

            // 1. Fresh install: null -> should present once
            Assert.IsNull(state.LastSeenVersion);
            Assert.IsTrue(state.ShouldPresent());

            int shownCount = 0;
            bool firstPresented = state.TryPresentIfNeeded(() => shownCount++);
            Assert.IsTrue(firstPresented);
            Assert.AreEqual(1, shownCount);
            Assert.AreEqual(WhatsNewState.CurrentVersion, state.LastSeenVersion);
            Assert.IsFalse(state.ShouldPresent());

            // 2. Subsequent launch reading same persisted file: must not re-present
            var relaunched = new WhatsNewState(new FileWhatsNewStateStore(tempDir));
            Assert.AreEqual(WhatsNewState.CurrentVersion, relaunched.LastSeenVersion);
            Assert.IsFalse(relaunched.ShouldPresent());
            Assert.IsFalse(relaunched.TryPresentIfNeeded(() => shownCount++));
            Assert.AreEqual(1, shownCount);

            // 3. Upgrade from 1.1.5 -> CurrentVersion: must trigger once and update persisted version
            store.WriteLastSeenVersion("1.1.5");
            var upgraded = new WhatsNewState(new FileWhatsNewStateStore(tempDir));
            Assert.AreEqual("1.1.5", upgraded.LastSeenVersion);
            Assert.IsTrue(upgraded.ShouldPresent());
            Assert.IsTrue(upgraded.TryPresentIfNeeded(() => shownCount++));
            Assert.AreEqual(2, shownCount);
            Assert.AreEqual(WhatsNewState.CurrentVersion, upgraded.LastSeenVersion);
            Assert.IsFalse(upgraded.ShouldPresent());

            // 4. Corrupt JSON on disk degrades cleanly to null and self-heals on next mark
            File.WriteAllText(store.FilePath, "{ not valid json");
            var healed = new WhatsNewState(new FileWhatsNewStateStore(tempDir));
            Assert.IsNull(healed.LastSeenVersion);
            Assert.IsTrue(healed.ShouldPresent());
            Assert.IsTrue(healed.MarkSeen());
            Assert.AreEqual(WhatsNewState.CurrentVersion, new FileWhatsNewStateStore(tempDir).ReadLastSeenVersion());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void PersistBeforeShow_WritesLastSeenVersionBeforeWindowDisplaysOrCrashes()
    {
        string tempDir = CreateTempDir();
        try
        {
            var state = new WhatsNewState(new FileWhatsNewStateStore(tempDir));
            string? observedOnDiskDuringShow = null;

            Assert.ThrowsExactly<InvalidOperationException>(() =>
            {
                state.TryPresentIfNeeded(() =>
                {
                    // Disk state MUST already be persisted before window creation/display completes
                    observedOnDiskDuringShow = new FileWhatsNewStateStore(tempDir).ReadLastSeenVersion();
                    throw new InvalidOperationException("Simulated crash during window creation");
                });
            });

            Assert.AreEqual(WhatsNewState.CurrentVersion, observedOnDiskDuringShow);

            var afterCrashLaunch = new WhatsNewState(new FileWhatsNewStateStore(tempDir));
            Assert.AreEqual(WhatsNewState.CurrentVersion, afterCrashLaunch.LastSeenVersion);
            Assert.IsFalse(afterCrashLaunch.ShouldPresent(), "Crash while showing What's New must not nag on next launch.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void SuppressionPolicy_SilencesAutomationSelfTestDemoAndPenSandbox()
    {
        static string? EmptyEnv(string _) => null;

        Assert.IsFalse(WhatsNewSuppressionPolicy.ShouldSuppressAutoPresent([], EmptyEnv));
        Assert.IsTrue(WhatsNewSuppressionPolicy.ShouldSuppressAutoPresent(["--skip-whats-new"], EmptyEnv));
        Assert.IsTrue(WhatsNewSuppressionPolicy.ShouldSuppressAutoPresent(["--self-test"], EmptyEnv));
        Assert.IsTrue(WhatsNewSuppressionPolicy.ShouldSuppressAutoPresent(["--demo-strokes"], EmptyEnv));
        Assert.IsTrue(WhatsNewSuppressionPolicy.ShouldSuppressAutoPresent(["--capture-whatsnew-scene=eraser"], EmptyEnv));

        Assert.IsTrue(WhatsNewSuppressionPolicy.ShouldSuppressAutoPresent([], k => k == "INKSTONE_SKIP_WHATS_NEW" ? "1" : null));
        Assert.IsTrue(WhatsNewSuppressionPolicy.ShouldSuppressAutoPresent([], k => k == "INKSTONE_SELF_TEST" ? "true" : null));
        Assert.IsTrue(WhatsNewSuppressionPolicy.ShouldSuppressAutoPresent([], k => k == "CI" ? "true" : null));
        Assert.IsTrue(WhatsNewSuppressionPolicy.ShouldSuppressAutoPresent([], k => k == "DOTNET_RUNNING_IN_TEST" ? "1" : null));
        Assert.IsTrue(WhatsNewSuppressionPolicy.ShouldSuppressAutoPresent(
            [],
            k => k == "LOCALAPPDATA" ? @"C:\Users\Test\AppData\Local\Temp\InkStone-pen-modes-abc123" : null));

        // Explicit --force-whats-new overrides automation suppression for dedicated What's New verification
        Assert.IsFalse(WhatsNewSuppressionPolicy.ShouldSuppressAutoPresent(
            ["--demo-strokes", "--force-whats-new"],
            k => k == "INKSTONE_SKIP_WHATS_NEW" ? "1" : null));
    }

    [TestMethod]
    public async Task StartupGate_WaitsForCrashRecoveryAndDelays180Ms()
    {
        var recordedDelays = new List<int>();
        var gate = new WhatsNewStartupGate((ms, ct) =>
        {
            recordedDelays.Add(ms);
            return Task.Delay(5, ct);
        });

        var recoveryTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool blocked = true;
        int polls = 0;

        Task<bool> waitTask = gate.WaitUntilReadyAsync(
            isBlocked: () =>
            {
                if (!blocked) return false;
                if (++polls >= 2) blocked = false;
                return true;
            },
            pendingRecoveryTask: () => recoveryTcs.Task,
            delayMs: WhatsNewStartupGate.DefaultDelayMs);

        // Must stay pending while crash-recovery prompt/task is unfinished
        await Task.Delay(30);
        Assert.IsFalse(waitTask.IsCompleted, "What's New must wait until crash recovery finishes.");

        recoveryTcs.SetResult();
        bool ready = await waitTask;
        Assert.IsTrue(ready);
        Assert.IsTrue(recordedDelays.Contains(WhatsNewStartupGate.DefaultDelayMs), "Gate must wait the standard 180 ms settle delay after recovery.");

        // Cancellation aborts cleanly without throwing
        using var cts = new CancellationTokenSource();
        var neverDone = new TaskCompletionSource();
        Task<bool> cancelledTask = gate.WaitUntilReadyAsync(
            isBlocked: () => false,
            pendingRecoveryTask: () => neverDone.Task,
            cancellationToken: cts.Token);
        cts.Cancel();
        Assert.IsFalse(await cancelledTask);
    }

    [TestMethod]
    public void Catalog_Keycaps_ZeroMacSymbols_And_LiveShortcutProvider()
    {
        var state = new WhatsNewState(new InMemoryWhatsNewStateStore());
        Assert.IsTrue(state.MarkSeen());
        Assert.AreEqual(WhatsNewState.CurrentVersion, state.LastSeenVersion);
        Assert.AreEqual(WhatsNewState.VersionBadgeText, $"v{state.LastSeenVersion}");
        Assert.AreEqual(3, WhatsNewContent.Chapters.Count);

        // Validate editorial copy & zero forbidden macOS symbols across defaults
        Assert.IsFalse(WhatsNewContent.ContainsForbiddenMacSymbol(WhatsNewContent.WindowTitle));
        Assert.IsFalse(WhatsNewContent.ContainsForbiddenMacSymbol(WhatsNewContent.FooterHint));
        foreach (WhatsNewChapter chapter in WhatsNewContent.Chapters)
        {
            Assert.IsFalse(WhatsNewContent.ContainsForbiddenMacSymbol(chapter.RailTitle));
            Assert.IsFalse(WhatsNewContent.ContainsForbiddenMacSymbol(chapter.RailSubtitle));
            Assert.IsFalse(WhatsNewContent.ContainsForbiddenMacSymbol(chapter.StageHeadline));
            Assert.IsFalse(WhatsNewContent.ContainsForbiddenMacSymbol(chapter.StageBody));

            IReadOnlyList<WhatsNewResolvedKeycap> fallbackCaps = WhatsNewContent.ResolveKeycaps(chapter, null);
            Assert.IsTrue(fallbackCaps.Count >= 2);
            foreach (var cap in fallbackCaps)
            {
                Assert.IsFalse(WhatsNewContent.ContainsForbiddenMacSymbol(cap.Keys), $"Unexpected macOS glyph in '{cap.Keys}'");
                Assert.IsFalse(WhatsNewContent.ContainsForbiddenMacSymbol(cap.Label));
            }
        }

        // Validate live ShortcutStore provider updates (including CSP Ctrl+Alt+拖动, Alt verb trim, and unbound omission)
        var provider = new StubShortcutDisplayProvider();
        provider.Set(ShortcutAction.ColorToggleTransparent, "C");
        provider.Set(ShortcutAction.ColorSwap, "X");
        provider.Set(ShortcutAction.ToolEraser, "E");
        provider.Set(ShortcutAction.ToolPicker, "I");
        provider.Set(ShortcutAction.EyedropperToggleSampleSource, "Shift", "I");
        provider.Set(ShortcutAction.GestureEyedropper, "Alt", "点击/拖动");
        provider.Set(ShortcutAction.GestureResizeBrush, "Ctrl", "Alt", "拖动");

        var ch2Caps = WhatsNewContent.ResolveKeycaps(WhatsNewContent.Chapters[1], provider);
        Assert.AreEqual("I", ch2Caps[0].Keys);
        Assert.AreEqual("Shift+I", ch2Caps[1].Keys);
        Assert.AreEqual("Alt", ch2Caps[2].Keys);

        var ch3Caps = WhatsNewContent.ResolveKeycaps(WhatsNewContent.Chapters[2], provider);
        Assert.AreEqual("Ctrl+,", ch3Caps[0].Keys);
        Assert.AreEqual("Ctrl+Alt+拖动", ch3Caps[1].Keys);

        // Unbinding an action omits it truthfully without crashing
        provider.Unbind(ShortcutAction.ColorSwap);
        var ch1Caps = WhatsNewContent.ResolveKeycaps(WhatsNewContent.Chapters[0], provider);
        Assert.AreEqual(2, ch1Caps.Count);
        Assert.IsTrue(ch1Caps.All(c => c.Label != "交换前背景"));
    }

    [TestMethod]
    public void RealShortcutStore_AllFourWindowsPresets_ResolveLiveKeycapsWithZeroMacSymbols()
    {
        var store = new ShortcutStore(inMemoryOnly: true);

        foreach (ShortcutPresetId preset in ShortcutActionMetadata.AllPresets)
        {
            store.ApplyPreset(preset, clearOverrides: true);

            foreach (WhatsNewChapter chapter in WhatsNewContent.Chapters)
            {
                var caps = WhatsNewContent.ResolveKeycaps(chapter, store);
                Assert.IsTrue(caps.Count >= 2, $"Preset {preset} chapter {chapter.Id} resolved too few keycaps.");
                foreach (var cap in caps)
                {
                    Assert.IsFalse(string.IsNullOrWhiteSpace(cap.Keys));
                    Assert.IsFalse(WhatsNewContent.ContainsForbiddenMacSymbol(cap.Keys),
                        $"Preset {preset} chapter {chapter.Id} leaked macOS glyph in '{cap.Keys}'.");
                }
            }

            var ch3 = WhatsNewContent.ResolveKeycaps(WhatsNewContent.Chapters[2], store);
            Assert.AreEqual("Ctrl+,", ch3[0].Keys);
            if (preset == ShortcutPresetId.CspFriendly)
            {
                StringAssert.Contains(ch3[1].Keys, "Ctrl+Alt");
            }
            else
            {
                StringAssert.Contains(ch3[1].Keys, "Alt");
            }
        }
    }

    [TestMethod]
    public void Navigator_KeyboardBoundaries_Chapter3Cta_And_ReplayReset()
    {
        var nav = new WhatsNewNavigator { HasShortcutSettingsCallback = true };

        Assert.AreEqual(0, nav.SelectedIndex);
        Assert.IsFalse(nav.CanMovePrevious);
        Assert.IsTrue(nav.CanMoveNext);
        Assert.IsFalse(nav.IsChapterActionVisible);

        // Boundary check at Ch 0 (no wrap)
        Assert.IsFalse(nav.MovePrevious());
        Assert.AreEqual(0, nav.SelectedIndex);

        // Right/Down -> Ch 1 -> Ch 2
        Assert.IsTrue(nav.MoveNext());
        Assert.AreEqual(1, nav.SelectedIndex);
        Assert.IsTrue(nav.CurrentChapter.StageBody.Contains("当前图层", StringComparison.Ordinal));
        Assert.IsFalse(nav.IsChapterActionVisible);

        Assert.IsTrue(nav.MoveNext());
        Assert.AreEqual(2, nav.SelectedIndex);
        Assert.IsFalse(nav.CanMoveNext);
        Assert.IsTrue(nav.IsChapterActionVisible);
        Assert.AreEqual("打开快捷键管理…", nav.CurrentChapter.ActionTitle);

        // Boundary check at Ch 2 (no wrap)
        Assert.IsFalse(nav.MoveNext());
        Assert.AreEqual(2, nav.SelectedIndex);

        // Ch 3 CTA hides when callback is absent
        nav.HasShortcutSettingsCallback = false;
        Assert.IsFalse(nav.IsChapterActionVisible);
        nav.HasShortcutSettingsCallback = true;

        // Digit shortcuts 1/2/3 + out-of-range ignored
        Assert.IsTrue(nav.SelectByDigit(1));
        Assert.AreEqual(0, nav.SelectedIndex);
        Assert.IsTrue(nav.SelectByDigit(3));
        Assert.AreEqual(2, nav.SelectedIndex);
        Assert.IsFalse(nav.SelectByDigit(0));
        Assert.IsFalse(nav.SelectByDigit(4));
        Assert.AreEqual(2, nav.SelectedIndex);

        // Help menu replay always resets to Chapter 1 (index 0)
        nav.ResetForReplay();
        Assert.AreEqual(0, nav.SelectedIndex);
    }

    [TestMethod]
    public void MediaResolver_DarkLightResolution_And_MissingAssetFallback()
    {
        var expected = WhatsNewMediaResolver.GetExpectedAssetRelativePaths();
        Assert.AreEqual(6, expected.Count);

        string tempDir = CreateTempDir();
        try
        {
            // Missing assets return null (triggering graceful vector fallback)
            foreach (WhatsNewChapter chapter in WhatsNewContent.Chapters)
            {
                Assert.IsNull(WhatsNewMediaResolver.ResolveScreenshotPath(chapter.ScreenshotBaseName, isDark: true, tempDir));
                Assert.IsNull(WhatsNewMediaResolver.ResolveScreenshotPath(chapter.ScreenshotBaseName, isDark: false, tempDir));
            }

            // Zero-byte placeholder must NOT be treated as a valid screenshot
            string assetDir = Path.Combine(tempDir, "Assets", "WhatsNew");
            Directory.CreateDirectory(assetDir);
            string zeroFile = Path.Combine(assetDir, "whatsnew-eraser-dark.png");
            File.WriteAllBytes(zeroFile, []);
            Assert.IsNull(WhatsNewMediaResolver.ResolveScreenshotPath("whatsnew-eraser", isDark: true, tempDir));

            // Real non-empty assets resolve cleanly per theme
            byte[] dummyPngHeader = [137, 80, 78, 71, 13, 10, 26, 10];
            foreach (string rel in expected)
            {
                string full = Path.Combine(tempDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, dummyPngHeader);
            }

            foreach (WhatsNewChapter chapter in WhatsNewContent.Chapters)
            {
                string? dark = WhatsNewMediaResolver.ResolveScreenshotPath(chapter.ScreenshotBaseName, isDark: true, tempDir);
                string? light = WhatsNewMediaResolver.ResolveScreenshotPath(chapter.ScreenshotBaseName, isDark: false, tempDir);
                Assert.IsNotNull(dark);
                Assert.IsNotNull(light);
                StringAssert.EndsWith(dark, $"{chapter.ScreenshotBaseName}-dark.png");
                StringAssert.EndsWith(light, $"{chapter.ScreenshotBaseName}-light.png");
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void WindowGeometry_PerMonitorV2Dpi_100To250_And_WorkAreaClamping()
    {
        double[] dpiScales = [1.0, 1.25, 1.5, 1.75, 2.0, 2.5];
        (int X, int Y, int W, int H)[] workAreas =
        [
            (0, 0, 1920, 1032),
            (0, 0, 2560, 1392),
            (0, 0, 2880, 1728),
            (-1920, 0, 1920, 1032), // Secondary left monitor with negative X
        ];

        foreach (double scale in dpiScales)
        {
            foreach (var wa in workAreas)
            {
                // Anchor partially off-screen to verify strict WorkArea clamping
                ClampedWindowRect rect = WhatsNewContent.ComputeClampedBounds(
                    dpiScale: scale,
                    workAreaX: wa.X,
                    workAreaY: wa.Y,
                    workAreaWidth: wa.W,
                    workAreaHeight: wa.H,
                    anchorX: wa.X - 400,
                    anchorY: wa.Y + wa.H - 50,
                    anchorWidth: 1200,
                    anchorHeight: 800);

                Assert.IsTrue(rect.Width > 0 && rect.Width <= wa.W, $"Width {rect.Width} exceeded WorkArea {wa.W} at {scale * 100}%");
                Assert.IsTrue(rect.Height > 0 && rect.Height <= wa.H, $"Height {rect.Height} exceeded WorkArea {wa.H} at {scale * 100}%");
                Assert.IsTrue(rect.X >= wa.X && rect.X + rect.Width <= wa.X + wa.W, $"X bounds leaked outside WorkArea at {scale * 100}%");
                Assert.IsTrue(rect.Y >= wa.Y && rect.Y + rect.Height <= wa.Y + wa.H, $"Y bounds leaked outside WorkArea at {scale * 100}%");
            }
        }
    }

    [TestMethod]
    public void SubscriptionTeardown_ZeroWeakReferenceLeak()
    {
        var provider = new StubShortcutDisplayProvider();

        static WeakReference CreateAndDetachSubscriber(StubShortcutDisplayProvider p)
        {
            var holder = new DisposableSubscriber(p);
            var weak = new WeakReference(holder);
            p.RaiseChanged();
            Assert.AreEqual(1, holder.NotificationCount);
            holder.Dispose();
            return weak;
        }

        WeakReference weakRef = CreateAndDetachSubscriber(provider);
        for (int i = 0; i < 4 && weakRef.IsAlive; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }

        Assert.IsFalse(weakRef.IsAlive, "Unsubscribed What's New shortcut listener must be garbage-collectable with zero retained references.");
    }

    [TestMethod]
    public void AutoPresentDisabled_PersistsAcrossRelaunchAndUpgrade_AndPreservesLastSeenVersion()
    {
        string tempDir = CreateTempDir();
        try
        {
            var store = new FileWhatsNewStateStore(tempDir);
            var state = new WhatsNewState(store);

            Assert.IsFalse(state.AutoPresentDisabled);
            Assert.IsTrue(state.ShouldAutoPresent());

            Assert.IsTrue(state.MarkSeen("1.1.5"));
            Assert.IsTrue(state.TrySetAutoPresentDisabled(true, out string? err));
            Assert.IsNull(err);
            Assert.IsTrue(state.AutoPresentDisabled);
            Assert.IsFalse(state.ShouldPresent());
            Assert.IsFalse(state.ShouldAutoPresent());
            Assert.IsFalse(state.ShouldAutoPresent("9.9.9"));

            int shown = 0;
            Assert.IsFalse(state.TryPresentIfNeeded(() => shown++));
            Assert.AreEqual(0, shown);

            // Relaunch reads both fields intact.
            var relaunched = new WhatsNewState(new FileWhatsNewStateStore(tempDir));
            Assert.AreEqual("1.1.5", relaunched.LastSeenVersion);
            Assert.IsTrue(relaunched.AutoPresentDisabled);
            Assert.IsFalse(relaunched.ShouldAutoPresent("9.9.9"));

            // Updating LastSeenVersion via MarkSeen (e.g. --force-whats-new) must preserve AutoPresentDisabled.
            Assert.IsTrue(relaunched.MarkSeen(WhatsNewState.CurrentVersion));
            var afterForce = new WhatsNewState(new FileWhatsNewStateStore(tempDir));
            Assert.AreEqual(WhatsNewState.CurrentVersion, afterForce.LastSeenVersion);
            Assert.IsTrue(afterForce.AutoPresentDisabled);

            // Turning opt-out off omits the flag from disk and preserves LastSeenVersion.
            Assert.IsTrue(afterForce.TrySetAutoPresentDisabled(false, out string? clearErr));
            Assert.IsNull(clearErr);
            Assert.IsFalse(afterForce.AutoPresentDisabled);
            Assert.AreEqual(WhatsNewState.CurrentVersion, afterForce.LastSeenVersion);
            Assert.IsFalse(File.ReadAllText(store.FilePath).Contains(WhatsNewState.AutoPresentDisabledKeyName, StringComparison.Ordinal));
            Assert.IsTrue(afterForce.ShouldAutoPresent("9.9.9"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void AutoPresentDisabled_CachesState_DoesNotWipeSiblingOnTransientReadFailure_AndRevertsOnWriteFailure()
    {
        var store = new CountingWhatsNewStateStore(initialVersion: WhatsNewState.CurrentVersion, autoPresentDisabled: false);
        var state = new WhatsNewState(store);

        Assert.AreEqual(1, store.ReadCount, "Constructor loads persisted snapshot once.");
        _ = state.AutoPresentDisabled;
        _ = state.AutoPresentDisabled;
        _ = state.ShouldAutoPresent();
        Assert.AreEqual(1, store.ReadCount, "Cached reads must not repeatedly hit disk.");

        // Even if the backing store's read path starts returning empty/null transiently,
        // TrySetAutoPresentDisabled writes the FULL cached snapshot and preserves LastSeenVersion!
        store.SimulateEmptyRead = true;
        Assert.IsTrue(state.TrySetAutoPresentDisabled(true, out string? err));
        Assert.IsNull(err);
        Assert.AreEqual(WhatsNewState.CurrentVersion, store.LastWrittenState!.LastSeenVersion);
        Assert.IsTrue(store.LastWrittenState.AutoPresentDisabled);

        // Likewise, MarkSeen writes the full snapshot preserving AutoPresentDisabled == true.
        Assert.IsTrue(state.MarkSeen("2.0.0"));
        Assert.AreEqual("2.0.0", store.LastWrittenState.LastSeenVersion);
        Assert.IsTrue(store.LastWrittenState.AutoPresentDisabled);

        // Reload re-reads from store explicitly.
        store.SimulateEmptyRead = false;
        state.Reload();
        Assert.AreEqual(2, store.ReadCount);
        Assert.AreEqual("2.0.0", state.LastSeenVersion);
        Assert.IsTrue(state.AutoPresentDisabled);

        // Write failure (IOException & UnauthorizedAccessException) reverts cache and reports friendly error.
        foreach (Exception writeError in new Exception[] { new IOException("disk full"), new UnauthorizedAccessException("denied") })
        {
            store.ThrowOnWrite = writeError;
            Assert.IsFalse(state.TrySetAutoPresentDisabled(false, out string? failMsg));
            Assert.IsFalse(string.IsNullOrWhiteSpace(failMsg));
            Assert.AreSame(writeError, state.LastWriteError);
            Assert.IsTrue(state.AutoPresentDisabled, "Failed write must revert cached AutoPresentDisabled.");
        }

        // Reset clears both version and opt-out.
        store.ThrowOnWrite = null;
        state.Reset();
        Assert.IsNull(state.LastSeenVersion);
        Assert.IsFalse(state.AutoPresentDisabled);
        Assert.IsTrue(state.ShouldAutoPresent());
    }

    [TestMethod]
    public void TwoOpenWindows_PreserveOtherWindowsOptOutAndSeenVersion()
    {
        string dir = CreateTempDir();
        try
        {
            var store = new FileWhatsNewStateStore(dir);
            store.WriteLastSeenVersion("1.1.0");
            var first = new WhatsNewState(store);
            var second = new WhatsNewState(new FileWhatsNewStateStore(dir));

            Assert.IsTrue(first.TrySetAutoPresentDisabled(true, out _));
            Assert.IsTrue(second.MarkSeen("2.0.0"));
            Assert.IsTrue(second.AutoPresentDisabled);
            Assert.AreEqual(new WhatsNewPersistedState("2.0.0", true), store.ReadState());
            Assert.IsTrue(first.TrySetAutoPresentDisabled(false, out _));
            Assert.AreEqual("2.0.0", first.LastSeenVersion);
            Assert.AreEqual(new WhatsNewPersistedState("2.0.0", false), store.ReadState());
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [TestMethod]
    public void LockedFileAtStartup_SuppressesAutomaticPromptAndPreservesOptOutOnRetry()
    {
        string tempDir = CreateTempDir();
        try
        {
            var store = new FileWhatsNewStateStore(tempDir);
            store.WriteState(new WhatsNewPersistedState("1.1.0", true));
            WhatsNewState state;
            using (File.Open(store.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                state = new WhatsNewState(store);
                Assert.IsFalse(state.TryPresentIfNeeded(() => Assert.Fail("Preferences are unavailable.")));
                Assert.IsFalse(state.MarkSeen());
                Assert.IsFalse(state.TrySetAutoPresentDisabled(false, out string? error));
                Assert.IsFalse(string.IsNullOrEmpty(error));
                Assert.ThrowsExactly<IOException>(() => store.WriteLastSeenVersion("2.0.0"));
            }

            Assert.AreEqual(new WhatsNewPersistedState("1.1.0", true), store.ReadState());
            Assert.IsFalse(state.ShouldPresent("2.0.0"));
            Assert.IsTrue(state.MarkSeen("2.0.0"));
            Assert.AreEqual(new WhatsNewPersistedState("2.0.0", true), store.ReadState());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void LegacyStateFile_WithoutOptOutKey_ReadsCleanly_AndForceFlagBypassesOptOutSuppression()
    {
        string tempDir = CreateTempDir();
        try
        {
            var store = new FileWhatsNewStateStore(tempDir);
            File.WriteAllText(store.FilePath, "{\n  \"lastSeenWhatsNewVersion\": \"1.1.5\"\n}");

            var state = new WhatsNewState(store);
            Assert.AreEqual("1.1.5", state.LastSeenVersion);
            Assert.IsFalse(state.AutoPresentDisabled);
            Assert.IsTrue(state.ShouldAutoPresent());

            // --force-whats-new still signals force-show regardless of opt-out preference.
            Assert.IsTrue(WhatsNewSuppressionPolicy.HasForceShowFlag(["--force-whats-new"]));
            Assert.IsFalse(WhatsNewSuppressionPolicy.ShouldSuppressAutoPresent(["--force-whats-new"], _ => null));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class CountingWhatsNewStateStore : IWhatsNewStateStore
    {
        private WhatsNewPersistedState _state;

        public CountingWhatsNewStateStore(string? initialVersion, bool autoPresentDisabled)
        {
            _state = new WhatsNewPersistedState(initialVersion, autoPresentDisabled);
        }

        public int ReadCount { get; private set; }
        public bool SimulateEmptyRead { get; set; }
        public Exception? ThrowOnWrite { get; set; }
        public WhatsNewPersistedState? LastWrittenState { get; private set; }

        public string? ReadLastSeenVersion() => ReadState().LastSeenVersion;

        public WhatsNewPersistedState ReadState()
        {
            ReadCount++;
            return SimulateEmptyRead ? new WhatsNewPersistedState(null, false) : _state;
        }

        public void WriteLastSeenVersion(string version) =>
            WriteState(new WhatsNewPersistedState(version, _state.AutoPresentDisabled));

        public void WriteState(WhatsNewPersistedState state)
        {
            if (ThrowOnWrite != null) throw ThrowOnWrite;
            _state = state;
            LastWrittenState = state;
        }

        public void Reset() => _state = new WhatsNewPersistedState(null, false);
    }

    private sealed class DisposableSubscriber : IDisposable
    {
        private IShortcutDisplayProvider? _provider;
        public int NotificationCount { get; private set; }

        public DisposableSubscriber(IShortcutDisplayProvider provider)
        {
            _provider = provider;
            _provider.Changed += OnChanged;
        }

        private void OnChanged() => NotificationCount++;

        public void Dispose()
        {
            if (_provider != null)
            {
                _provider.Changed -= OnChanged;
                _provider = null;
            }
        }
    }
}
