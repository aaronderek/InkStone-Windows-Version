using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using InkStone.App.Native;
using Microsoft.UI.Dispatching;

namespace InkStone.App.Models;

public sealed partial class StudioViewModel
{
    private DispatcherQueueTimer? _recoveryTimer;
    private Task? _checkpointTask;
    private readonly IdleCheckpointGate _checkpointGate = new(Environment.TickCount64);
    private readonly RecoveryRetryPolicy _recoveryRetryPolicy = new();
    private bool _retryPanelAttachment;
    private bool _startupRecoveryPromptActive;
    internal event Func<bool>? DeviceRestored;

    public bool IsRecovering => Session.IsRecovering;
    public bool HasRecoveryFailed => _recoveryRetryPolicy.HasExceededRetries;
    internal bool StartupRecoveryPromptActive
    {
        get => _startupRecoveryPromptActive;
        set => _startupRecoveryPromptActive = value;
    }

    private static bool AnotherEditorIsRunning()
    {
        using var current = System.Diagnostics.Process.GetCurrentProcess();
        var processes = System.Diagnostics.Process.GetProcessesByName(current.ProcessName);
        try { return processes.Any(p => p.Id != current.Id); }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    public IReadOnlyList<DiscoveredRecoveryEntry> DiscoverStartupRecoveryEntries() =>
        RecoveryCatalog.DiscoverAndPrune(RecoveryCatalog.DefaultRecoveryDirectory, DateTimeOffset.UtcNow,
            skipLegacy: AnotherEditorIsRunning());

    // An unavailable gallery cannot establish ownership. Always reload it under the
    // cross-process mutex, including after returning from the picker or Vault dialog.
    private bool? AssessRecoveryProtection(DiscoveredRecoveryEntry entry)
    {
        try
        {
            var locks = ReadProjectCatalog()?.ToDictionary(p => p.Id, p => p.IsLocked);
            return RecoveryCatalog.RequiresVault(entry, locks, IsManagedLibraryPath,
                () => new GalleryVault().GetStatus().State != GalleryVaultState.Missing);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    public bool IsRecoveryEntryLocked(DiscoveredRecoveryEntry entry) =>
        Session.WithFreshRecoveryCatalog(() => AssessRecoveryProtection(entry) != false, true);

    private async Task<bool> WithRecoveryAccessAsync(IReadOnlyList<DiscoveredRecoveryEntry> entries,
        string reason, Func<DiscoveredRecoveryEntry, bool, bool> action)
    {
        var claims = new List<FileStream>();
        try
        {
            var current = new List<DiscoveredRecoveryEntry>();
            foreach (var entry in entries)
            {
                if (!RecoveryCatalog.IsOwnedFormat(entry.CheckpointPath) && AnotherEditorIsRunning()) break;
                var claim = RecoveryCatalog.TryClaim(entry.CheckpointPath);
                if (claim == null) break;
                claims.Add(claim);
                if (RecoveryCatalog.ReadClaimedEntry(entry.CheckpointPath) is not { } latest) break;
                current.Add(latest);
            }
            if (current.Count == entries.Count)
            {
                bool requiresVerification = current.Any(IsRecoveryEntryLocked);
                bool verified = requiresVerification && VerifyGalleryVaultAsync != null && await VerifyGalleryVaultAsync(reason);
                if ((!requiresVerification || verified) && Session.IsNativeLoaded &&
                    Session.WithFreshRecoveryCatalog(() =>
                    {
                        var protection = current.Select(AssessRecoveryProtection).ToArray();
                        if (protection.Any(p => !p.HasValue || (p.Value && !verified))) return false;
                        if (current.Any(e => !RecoveryCatalog.IsOwnedFormat(e.CheckpointPath)) && AnotherEditorIsRunning())
                            return false;
                        for (int i = 0; i < current.Count; i++)
                            if (!action(current[i], protection[i] == true)) return false;
                        return true;
                    }, false)) return true;
            }
            RaiseNotification("恢复操作未完成。请检查副本或保险箱状态后重试。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        {
            RaiseNotification($"恢复操作未完成：{ex.Message}");
        }
        finally { foreach (var claim in claims) claim.Dispose(); }
        return false;
    }

    public Task<bool> RestoreRecoveryEntryAsync(DiscoveredRecoveryEntry entry) =>
        WithRecoveryAccessAsync([entry], "恢复这幅上锁的画稿", (current, locked) =>
        {
            Guid id = Session.ImportRecoveryProject(current.CheckpointPath, current.Metadata.Title, locked);
            if (id == Guid.Empty) return false;
            ActiveProjectId = id;
            ActiveFilePath = null;
            DocumentTitle = FindProject(id)?.Title ?? current.Metadata.Title;
            IsGalleryVisible = false;
            SelectTool(InkTool.Brush);
            SyncFromEngine();
            ResetOrientationRequested?.Invoke();
            FitToWindowRequested?.Invoke();
            MarkUserActivity();
            RefreshGallery();
            bool removed = RecoveryCatalog.TryDeleteCheckpoint(current.CheckpointPath);
            RaiseNotification(removed ? "画稿已恢复为作品库中的新作品。" : "已恢复为新作品，旧恢复副本未能清理。");
            return true;
        });

    public Task<bool> SaveRecoveryEntryCopyAsync(DiscoveredRecoveryEntry entry, string destinationPath) =>
        WithRecoveryAccessAsync([entry], "另存这幅上锁的恢复画稿", (current, _) =>
        {
            if (string.IsNullOrWhiteSpace(destinationPath) || IsManagedLibraryPath(destinationPath)) return false;
            RecoveryCatalog.WriteValidatedCopy(current.CheckpointPath, destinationPath);
            bool removed = RecoveryCatalog.TryDeleteCheckpoint(current.CheckpointPath);
            RaiseNotification(removed ? $"已将恢复画稿另存至 {destinationPath}" : $"已另存至 {destinationPath}，旧恢复副本未能清理。");
            return true;
        });

    public Task<bool> DiscardRecoveryEntriesAsync(IReadOnlyList<DiscoveredRecoveryEntry> entries) =>
        WithRecoveryAccessAsync(entries, "清理受作品库保险箱保护的恢复副本",
            (entry, _) => RecoveryCatalog.TryDeleteCheckpoint(entry.CheckpointPath));

    private RecoveryCheckpointMetadata BuildCheckpointMetadata()
    {
        Guid? projectId = ActiveProjectId;
        bool wasLocked = projectId is { } pid && IsLoadedProjectLocked(pid);
        string title = string.IsNullOrWhiteSpace(DocumentTitle) ? "未命名作品" : DocumentTitle.Trim();
        return new RecoveryCheckpointMetadata(
            ProjectId: projectId?.ToString("D"),
            FilePath: ActiveFilePath,
            Title: title,
            Width: (int)DocumentWidth,
            Height: (int)DocumentHeight,
            SavedAtUtc: DateTimeOffset.UtcNow,
            WasLocked: wasLocked);
    }

    private bool IsLoadedProjectLocked(Guid projectId)
    {
        foreach (var project in GalleryProjects)
        {
            if (project.Id == projectId) return project.IsLocked;
        }
        foreach (var stack in GalleryStacks)
        {
            foreach (var child in stack.Children)
            {
                if (child.Id == projectId) return child.IsLocked;
            }
        }
        return false;
    }

    /// <summary>
    /// Marks recent user drawing/editing activity so background recovery checkpoints
    /// defer until the user has been idle for >= 3 seconds (Issue #19).
    /// </summary>
    public void MarkUserActivity() => _checkpointGate.MarkActivity(Environment.TickCount64);

    public bool RetryDeviceRecovery()
    {
        _recoveryRetryPolicy.ResetForManualRetry();
        if (AttemptDeviceRecovery())
        {
            return true;
        }
        if (Session.IsRecovering)
        {
            RaiseNotification("显卡仍未就绪，请稍后再试或选择放弃并退出。");
        }
        return false;
    }

    /// <summary>
    /// Escalation hook called by CanvasControl when bounded render-error retries exhaust (Issue #20).
    /// Returns true if a device removal was detected or recovered.
    /// </summary>
    internal bool EscalateRenderErrorToDeviceCheck()
    {
        if (AttemptDeviceRecovery()) return true;
        return Session.IsRecovering;
    }

    private bool AttemptDeviceRecovery()
    {
        if (Session.RecoverDevice())
        {
            _recoveryRetryPolicy.RecordSucceeded();
            Session.SetTool(ActiveTool);
            Session.SetForegroundColor(ForegroundColor);
            Session.SetBackgroundColor(BackgroundColor);
            ApplyActiveBrushToEngine();
            _retryPanelAttachment = DeviceRestored?.Invoke() == false;
            SyncFromEngine();
            NotifyCanvasRedraw();
            RaiseNotification(Session.RecoveryMessage);
            return true;
        }
        return false;
    }

    private void StartRecoveryTimer(DispatcherQueue? queue)
    {
        if (queue == null || !Session.IsNativeLoaded) return;
        _checkpointGate.MarkActivity(Environment.TickCount64);
        _recoveryTimer = queue.CreateTimer();
        _recoveryTimer.Interval = TimeSpan.FromSeconds(2);
        _recoveryTimer.Tick += (_, _) =>
        {
            if (GalleryOperationPending || IsSavingDocument || _startupRecoveryPromptActive || _checkpointTask?.IsCompleted == false) return;
            Session.PollBackgroundUndo();

            if (!Session.IsRecovering || !_recoveryRetryPolicy.HasExceededRetries)
            {
                if (AttemptDeviceRecovery())
                {
                    // Restored cleanly
                }
                else if (Session.IsRecovering)
                {
                    if (_recoveryRetryPolicy.RecordFailedAttempt())
                    {
                        RaiseNotification("显卡连接多次恢复失败。您可以重试恢复，或在关闭窗口时选择放弃并退出。");
                    }
                }
                else if (_retryPanelAttachment && Session.IsNativeLoaded)
                {
                    _retryPanelAttachment = DeviceRestored?.Invoke() == false;
                }
            }

            if (_checkpointGate.ShouldStartCheckpoint(
                Environment.TickCount64,
                Session.IsNativeLoaded,
                IsGalleryVisible,
                isBusy: GalleryOperationPending || IsSavingDocument || _startupRecoveryPromptActive || _checkpointTask?.IsCompleted == false))
            {
                Guid? projectId = ActiveProjectId;
                long generation = Session.DocumentGeneration;
                RecoveryCheckpointMetadata baseMetadata = BuildCheckpointMetadata();
                _checkpointTask = Task.Run(() =>
                {
                    bool wasLocked = baseMetadata.WasLocked ||
                        (projectId is { } pid && Session.WithFreshRecoveryCatalog(() => FindProject(pid)?.IsLocked != false, true));
                    Session.CaptureCheckpoint(wasLocked == baseMetadata.WasLocked
                        ? baseMetadata
                        : baseMetadata with { WasLocked = true }, generation);
                });
            }
        };
        _recoveryTimer.Start();
    }
}
