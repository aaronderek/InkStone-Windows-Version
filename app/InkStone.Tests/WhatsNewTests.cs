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
            Assert.AreEqual("1.2.0", state.LastSeenVersion);
            Assert.IsFalse(state.ShouldPresent());

            // 2. Subsequent launch reading same persisted file: must not re-present
            var relaunched = new WhatsNewState(new FileWhatsNewStateStore(tempDir));
            Assert.AreEqual("1.2.0", relaunched.LastSeenVersion);
            Assert.IsFalse(relaunched.ShouldPresent());
            Assert.IsFalse(relaunched.TryPresentIfNeeded(() => shownCount++));
            Assert.AreEqual(1, shownCount);

            // 3. Upgrade from 1.1.5 -> 1.2.0: must trigger once and update persisted version
            store.WriteLastSeenVersion("1.1.5");
            var upgraded = new WhatsNewState(new FileWhatsNewStateStore(tempDir));
            Assert.AreEqual("1.1.5", upgraded.LastSeenVersion);
            Assert.IsTrue(upgraded.ShouldPresent());
            Assert.IsTrue(upgraded.TryPresentIfNeeded(() => shownCount++));
            Assert.AreEqual(2, shownCount);
            Assert.AreEqual("1.2.0", upgraded.LastSeenVersion);
            Assert.IsFalse(upgraded.ShouldPresent());

            // 4. Corrupt JSON on disk degrades cleanly to null and self-heals on next mark
            File.WriteAllText(store.FilePath, "{ not valid json");
            var healed = new WhatsNewState(new FileWhatsNewStateStore(tempDir));
            Assert.IsNull(healed.LastSeenVersion);
            Assert.IsTrue(healed.ShouldPresent());
            Assert.IsTrue(healed.MarkSeen());
            Assert.AreEqual("1.2.0", new FileWhatsNewStateStore(tempDir).ReadLastSeenVersion());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void AutoPresentDisabled_SuppressesAutomaticPresentation_AcrossRelaunchAndUpgrade()
    {
        string tempDir = CreateTempDir();
        try
        {
            var state = new WhatsNewState(new FileWhatsNewStateStore(tempDir));
            Assert.IsFalse(state.AutoPresentDisabled);
            Assert.IsTrue(state.ShouldPresent());

            Assert.IsTrue(state.SetAutoPresentDisabled(true));
            Assert.IsTrue(state.AutoPresentDisabled);
            Assert.IsFalse(state.ShouldPresent());

            int shown = 0;
            Assert.IsFalse(state.TryPresentIfNeeded(() => shown++));
            Assert.AreEqual(0, shown, "Opt-out must prevent the automatic window.");

            // Relaunch reads the persisted preference.
            var relaunched = new WhatsNewState(new FileWhatsNewStateStore(tempDir));
            Assert.IsTrue(relaunched.AutoPresentDisabled);
            Assert.IsFalse(relaunched.ShouldPresent());

            // A later release must still honour the opt-out.
            Assert.IsFalse(relaunched.ShouldPresent("9.9.9"));

            // Turning it back off restores the automatic prompt.
            Assert.IsTrue(relaunched.SetAutoPresentDisabled(false));
            Assert.IsFalse(relaunched.AutoPresentDisabled);
            Assert.IsTrue(relaunched.ShouldPresent());
            Assert.IsTrue(relaunched.TryPresentIfNeeded(() => shown++));
            Assert.AreEqual(1, shown);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void AutoPresentDisabled_And_LastSeenVersion_DoNotOverwriteEachOther()
    {
        string tempDir = CreateTempDir();
        try
        {
            var store = new FileWhatsNewStateStore(tempDir);

            store.WriteLastSeenVersion("1.1.5");
            store.WriteAutoPresentDisabled(true);
            Assert.AreEqual("1.1.5", store.ReadLastSeenVersion(), "Writing the flag must keep the version.");
            Assert.IsTrue(store.ReadAutoPresentDisabled());

            store.WriteLastSeenVersion("1.2.0");
            Assert.AreEqual("1.2.0", store.ReadLastSeenVersion());
            Assert.IsTrue(store.ReadAutoPresentDisabled(), "Writing the version must keep the flag.");

            store.WriteAutoPresentDisabled(false);
            Assert.AreEqual("1.2.0", store.ReadLastSeenVersion());
            Assert.IsFalse(store.ReadAutoPresentDisabled());
            Assert.IsFalse(File.ReadAllText(store.FilePath).Contains(WhatsNewState.AutoPresentDisabledKeyName),
                "A cleared flag should not linger in the file.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void LegacyStateFile_WithoutFlag_StillReadsAndDefaultsToAutoPresent()
    {
        string tempDir = CreateTempDir();
        try
        {
            var store = new FileWhatsNewStateStore(tempDir);
            File.WriteAllText(store.FilePath, "{\n  \"lastSeenWhatsNewVersion\": \"1.1.5\"\n}");

            Assert.AreEqual("1.1.5", store.ReadLastSeenVersion());
            Assert.IsFalse(store.ReadAutoPresentDisabled());

            var state = new WhatsNewState(store);
            Assert.IsTrue(state.ShouldPresent(), "A 1.1.5 -> 1.2.0 upgrade without opt-out must still present.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void AutoPresentDisabled_DoesNotAffectForcedOrManualReplayGate()
    {
        var store = new InMemoryWhatsNewStateStore();
        var state = new WhatsNewState(store);
        state.SetAutoPresentDisabled(true);

        // The automatic gate is closed...
        Assert.IsFalse(state.ShouldPresent());
        // ...but the opt-out is a pure read-side flag: MarkSeen and Reset still behave normally.
        Assert.IsTrue(state.MarkSeen());
        Assert.AreEqual("1.2.0", state.LastSeenVersion);
        Assert.IsTrue(state.AutoPresentDisabled);

        state.Reset();
        Assert.IsFalse(state.AutoPresentDisabled, "Reset() clears every persisted What's New field.");
        Assert.IsTrue(state.ShouldPresent());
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

            Assert.AreEqual("1.2.0", observedOnDiskDuringShow);

            var afterCrashLaunch = new WhatsNewState(new FileWhatsNewStateStore(tempDir));
            Assert.AreEqual("1.2.0", afterCrashLaunch.LastSeenVersion);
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
        Assert.AreEqual("1.2.0", state.LastSeenVersion);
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

    private sealed class ThrowingWriteStore : IWhatsNewStateStore
    {
        private readonly Exception _error;

        public ThrowingWriteStore(Exception error) => _error = error;

        public string? ReadLastSeenVersion() => WhatsNewState.CurrentVersion;

        public void WriteLastSeenVersion(string version) { }

        public void Reset() { }

        public bool ReadAutoPresentDisabled() => false;

        public void WriteAutoPresentDisabled(bool disabled) => throw _error;
    }

    [TestMethod]
    public void AutoPresentDisabled_WriteFailureIsReportedInsteadOfThrowing()
    {
        // The preference write runs from the window's Click handler. An exception escaping that handler
        // tears the whole app down, so every failure has to come back as a false return value instead.
        var cases = new Exception[]
        {
            new IOException("disk full"),
            new UnauthorizedAccessException("access denied"),
            new InvalidOperationException("unexpected store failure"),
        };

        foreach (Exception error in cases)
        {
            var state = new WhatsNewState(new ThrowingWriteStore(error));

            Assert.IsFalse(state.SetAutoPresentDisabled(true), $"{error.GetType().Name} must be reported as a failed write.");
            Assert.IsNotNull(state.LastWriteError);
            Assert.AreEqual(error.GetType(), state.LastWriteError!.GetType());
            Assert.IsFalse(state.AutoPresentDisabled, "A failed write must not report the opt-out as saved.");
            Assert.IsTrue(state.ShouldPresent("9.9.9"), "A failed write must leave the automatic gate intact.");
        }
    }

    [TestMethod]
    public void AutoPresentDisabled_UnwritableStateFile_ReportsFalseAndStaysOff()
    {
        string tempDir = CreateTempDir();
        try
        {
            // A directory sitting where the state file belongs makes the atomic move fail.
            Directory.CreateDirectory(Path.Combine(tempDir, FileWhatsNewStateStore.FileName));

            var state = new WhatsNewState(new FileWhatsNewStateStore(tempDir));

            Assert.IsFalse(state.SetAutoPresentDisabled(true));
            Assert.IsNotNull(state.LastWriteError);
            Assert.IsFalse(state.AutoPresentDisabled);
            Assert.IsTrue(state.ShouldPresent("9.9.9"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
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
