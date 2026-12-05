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

    public IReadOnlyList<DiscoveredRecoveryEntry> DiscoverStartupRecoveryEntries() =>
        RecoveryCatalog.DiscoverAndPrune(RecoveryCatalog.DefaultRecoveryDirectory, DateTimeOffset.UtcNow);

    public bool IsRecoveryEntryLocked(DiscoveredRecoveryEntry entry)
    {
        if (entry.Metadata.WasLocked) return true;
        if (Guid.TryParse(entry.Metadata.ProjectId, out Guid pid) && FindProject(pid)?.IsLocked == true)
            return true;
        // Fail closed for legacy/missing-sidecar checkpoints of unknown provenance whenever the
        // library contains any locked artwork so crash recovery can never bypass Gallery Vault.
        if (entry.MetadataPath == null && ReadProjectCatalog()?.Any(p => p.IsLocked) == true)
            return true;
        return false;
    }

    public async Task<bool> VerifyRecoveryAccessAsync(DiscoveredRecoveryEntry entry, string reason)
    {
        if (!IsRecoveryEntryLocked(entry)) return true;
        return await VerifyLockedRecoveryActionAsync(reason);
    }

    public async Task<bool> VerifyLockedRecoveryActionAsync(string reason)
    {
        if (VerifyGalleryVaultAsync == null) return false;
        return await VerifyGalleryVaultAsync(reason);
    }

    public bool RestoreRecoveryEntry(DiscoveredRecoveryEntry entry)
    {
        Guid? targetProjectId = null;
        string? targetFilePath = null;
        string title = string.IsNullOrWhiteSpace(entry.Metadata.Title)
            ? RecoveryCatalog.FallbackRecoveryTitle
            : entry.Metadata.Title.Trim();

        if (Guid.TryParse(entry.Metadata.ProjectId, out Guid pid) && FindProject(pid) is { } existing)
        {
            targetProjectId = pid;
            if (!string.IsNullOrWhiteSpace(existing.Title))
            {
                title = existing.Title;
            }
        }
        else if (!string.IsNullOrWhiteSpace(entry.Metadata.FilePath) &&
                 !IsManagedLibraryPath(entry.Metadata.FilePath) &&
                 File.Exists(entry.Metadata.FilePath))
        {
            targetFilePath = entry.Metadata.FilePath;
        }

        InkStatus status = Session.RestoreStartupCheckpoint(entry.CheckpointPath, targetProjectId, targetFilePath);
        if (status != InkStatus.Ok)
        {
            string? detail = Session.LastError ?? InkStoneNative.GetLastError();
            RaiseNotification(string.IsNullOrWhiteSpace(detail)
                ? "无法恢复上次的画稿副本。"
                : $"无法恢复上次的画稿副本：{detail}");
            return false;
        }

        ActiveProjectId = targetProjectId;
        ActiveFilePath = targetFilePath;
        DocumentTitle = title;
        IsGalleryVisible = false;
        SelectTool(InkTool.Brush);
        SyncFromEngine();
        ResetOrientationRequested?.Invoke();
        FitToWindowRequested?.Invoke();
        MarkUserActivity();
        RaiseNotification("已恢复上次未保存的画稿，请及时保存。");
        return true;
    }

    public bool SaveRecoveryEntryCopy(DiscoveredRecoveryEntry entry, string destinationPath)
    {
        if (string.IsNullOrWhiteSpace(destinationPath) || IsManagedLibraryPath(destinationPath))
        {
            RaiseNotification("请选择作品库之外的位置另存恢复副本。");
            return false;
        }

        try
        {
            File.Copy(entry.CheckpointPath, destinationPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RaiseNotification($"无法另存恢复副本：{ex.Message}");
            return false;
        }

        RecoveryCatalog.DeleteCheckpointFiles(entry.CheckpointPath);
        if (Session.OpenDocument(destinationPath) == InkStatus.Ok)
        {
            ActiveProjectId = null;
            ActiveFilePath = destinationPath;
            DocumentTitle = Path.GetFileNameWithoutExtension(destinationPath);
            IsGalleryVisible = false;
            SelectTool(InkTool.Brush);
            SyncFromEngine();
            ResetOrientationRequested?.Invoke();
            FitToWindowRequested?.Invoke();
            MarkUserActivity();
        }
        RaiseNotification("已将恢复画稿另存为副本。");
        return true;
    }

    public void DiscardRecoveryEntries(IEnumerable<DiscoveredRecoveryEntry> entries)
    {
        foreach (var entry in entries)
        {
            RecoveryCatalog.DeleteCheckpointFiles(entry.CheckpointPath);
        }
    }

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
                RecoveryCheckpointMetadata baseMetadata = BuildCheckpointMetadata();
                _checkpointTask = Task.Run(() =>
                {
                    bool wasLocked = baseMetadata.WasLocked ||
                        (projectId is { } pid && FindProject(pid)?.IsLocked == true);
                    Session.CaptureCheckpoint(wasLocked == baseMetadata.WasLocked
                        ? baseMetadata
                        : baseMetadata with { WasLocked = true });
                });
            }
        };
        _recoveryTimer.Start();
    }
}
