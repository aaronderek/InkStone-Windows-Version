using InkStone.App.Native;

namespace InkStone.App.Models;

public sealed unsafe partial class InkStoneSession
{
    // Dirty polling never waits on compression, thumbnail rendering or tile readback.
    private readonly object _engineLifetime = new();
    private Func<nint, InkStatus> _restoreSource;
    private string? _checkpointPath;
    private ulong _checkpointRevision;
    private long _documentGeneration;
    private bool _recovering;
    private bool _explicitlyDiscarded;
    internal bool IsRecovering { get { lock (_sync) return _recovering; } }
    internal bool HasPendingRecoveryCheckpoint { get { lock (_sync) return _checkpointPath != null; } }
    private bool _captureFailed;
    internal event Action? DeviceLost;
    internal string RecoveryMessage { get; private set; } = string.Empty;

    internal void MarkChangesDiscarded()
    {
        lock (_sync)
        {
            _explicitlyDiscarded = true;
            ForgetCheckpoint();
        }
    }

    internal bool IsDocumentDirtyOrTransforming()
    {
        lock (_sync)
        {
            if (_engine == 0) return false;
            return InkStoneNative.inkstone_doc_get_info(_engine, out var info) == InkStatus.Ok &&
                   (info.IsDirty != 0 || info.HasFloatingTransform != 0);
        }
    }

    internal ulong GetDocumentRevision()
    {
        lock (_sync)
        {
            if (_engine == 0) return 0;
            return InkStoneNative.inkstone_doc_get_info(_engine, out var info) == InkStatus.Ok ? info.Revision : 0;
        }
    }

    private void ReleaseEngine()
    {
        nint old;
        lock (_engineLifetime) { old = _engine; _engine = 0; }
        InkStoneNative.inkstone_present_detach_panel(old);
        InkStoneNative.inkstone_engine_destroy(old);
    }

    private static void DeleteCheckpoint(string? path)
    {
        RecoveryCatalog.DeleteCheckpointFiles(path);
    }

    private void ForgetCheckpoint()
    {
        _documentGeneration++;
        DeleteCheckpoint(_checkpointPath);
        _checkpointPath = null;
        _checkpointRevision = 0;
        _captureFailed = false;
    }

    private void SetRecoverySource(Func<nint, InkStatus> restore)
    {
        _explicitlyDiscarded = false;
        ForgetCheckpoint();
        _restoreSource = restore;
    }

    /// <summary>
    /// Updates the device-loss restore source after an off-lock two-phase save completes.
    /// Preserves any checkpoint if newer strokes arrived while the save was in flight.
    /// </summary>
    private void UpdateRecoverySourceAfterSaveLocked(ulong savedRevision, Func<nint, InkStatus> restore)
    {
        _explicitlyDiscarded = false;
        _restoreSource = restore;
        if (_engine != 0 &&
            InkStoneNative.inkstone_doc_get_info(_engine, out var info) == InkStatus.Ok &&
            info.Revision == savedRevision)
        {
            ForgetCheckpoint();
        }
    }

    private void SetLibraryRecoverySource(Guid projectId) =>
        SetRecoverySource(eng => WithGalleryIndex(() =>
            InkStoneNative.inkstone_library_open_project(_library, eng, InkUuid.FromGuid(projectId)), InkStatus.ErrInvalidState));

    internal void CaptureCheckpoint(RecoveryCheckpointMetadata? metadata = null)
    {
        string path = Path.Combine(RecoveryCatalog.DefaultRecoveryDirectory, $"{Guid.NewGuid():N}.inkstone");
        nint snapshot;
        ulong revision;
        long generation;
        int docWidth = metadata?.Width ?? 0;
        int docHeight = metadata?.Height ?? 0;
        lock (_sync)
        {
            if (_disposed || _recovering || _engine == 0) return;
            generation = _documentGeneration;
            InkStatus status = InkStoneNative.inkstone_doc_capture_recovery(_engine, _checkpointRevision, out snapshot, out revision);
            if (status != InkStatus.Ok) { ReportCheckpointFailure(); return; }
            if (snapshot == 0) return;
            if ((docWidth <= 0 || docHeight <= 0) &&
                InkStoneNative.inkstone_doc_get_info(_engine, out var info) == InkStatus.Ok)
            {
                docWidth = (int)info.Width;
                docHeight = (int)info.Height;
            }
        }

        // The native snapshot owns only CPU data. Save in the background even if the
        // user opens another painting or the old GPU disappears during compression.
        bool written = InkStoneNative.inkstone_doc_write_recovery(snapshot, path) == InkStatus.Ok;
        if (written && metadata != null)
        {
            try
            {
                RecoveryCatalog.WriteMetadataAtomic(path, metadata with
                {
                    Width = docWidth,
                    Height = docHeight,
                    SavedAtUtc = DateTimeOffset.UtcNow,
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (metadata.WasLocked)
                {
                    // Fail closed: never retain a locked project's checkpoint without its WasLocked sidecar.
                    written = false;
                }
            }
        }
        lock (_sync)
        {
            if (_disposed || generation != _documentGeneration || !written)
            {
                DeleteCheckpoint(path);
                if (!_disposed && generation == _documentGeneration && !written) ReportCheckpointFailure();
                return;
            }
            DeleteCheckpoint(_checkpointPath);
            _checkpointPath = path;
            _checkpointRevision = revision;
            _captureFailed = false;
        }
    }

    internal InkStatus RestoreStartupCheckpoint(string checkpointPath, Guid? libraryProjectId, string? originalFilePath)
    {
        lock (_sync)
        {
            if (_disposed || _engine == 0) return InkStatus.ErrInvalidState;
            InkStatus st = InkStoneNative.inkstone_doc_restore_recovery(_engine, checkpointPath);
            LastError = st == InkStatus.Ok ? null : InkStoneNative.GetLastError();
            if (st == InkStatus.Ok)
            {
                _explicitlyDiscarded = false;
                if (!string.Equals(_checkpointPath, checkpointPath, StringComparison.OrdinalIgnoreCase))
                {
                    DeleteCheckpoint(_checkpointPath);
                }
                _documentGeneration++;
                _checkpointPath = checkpointPath;
                _checkpointRevision = InkStoneNative.inkstone_doc_get_info(_engine, out var restored) == InkStatus.Ok
                    ? restored.Revision
                    : 0;
                _captureFailed = false;
                _restoreSource = libraryProjectId is { } pid
                    ? (eng => WithGalleryIndex(() =>
                        InkStoneNative.inkstone_library_open_project(_library, eng, InkUuid.FromGuid(pid)), InkStatus.ErrInvalidState))
                    : !string.IsNullOrWhiteSpace(originalFilePath)
                        ? (eng => InkStoneNative.inkstone_doc_open(eng, originalFilePath))
                        : (eng => InkStoneNative.inkstone_doc_restore_recovery(eng, checkpointPath));
            }
            DrainNotificationsLocked();
            return st;
        }
    }

    private void ReportCheckpointFailure()
    {
        if (!_captureFailed) NotificationReceived?.Invoke("自动恢复副本未能保存，将稍后重试。");
        _captureFailed = true;
    }

    // Called on the panel's UI thread. Do not publish an empty replacement engine
    // while restoration is pending. Normal save/close operations must see no document.
    internal bool RecoverDevice()
    {
        lock (_sync)
        {
            if (_disposed || (!_recovering && _engine == 0)) return false;
            if (!_recovering)
            {
                if (InkStoneNative.inkstone_engine_check_device(_engine) != InkStatus.ErrGpu) return false;
                var reason = InkStoneNative.GetLastError();
                try
                {
                    Directory.CreateDirectory(GalleryVault.DefaultDataRoot);
                    File.WriteAllText(Path.Combine(GalleryVault.DefaultDataRoot, "last-device-removal.log"),
                        $"{DateTimeOffset.Now:O} {reason}{Environment.NewLine}");
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (TryGetDocumentInfo(out var info) && info.IsDirty == 0 && info.HasFloatingTransform == 0)
                    ForgetCheckpoint(); // Undo may have returned all the way to the saved original.
                _recovering = true;
                ReleaseEngine();
                // A wand gesture owns GPU objects independently of the engine. Cancel it
                // before recreating D3D12's per-adapter singleton, even if creation needs a retry.
                DeviceLost?.Invoke();
                NotificationReceived?.Invoke("显卡连接已重置，正在恢复画稿。");
            }

            nint candidate = InkStoneNative.inkstone_engine_create(1, 1, 144, InkColorSpace.SRgb, 0);
            if (candidate == 0) return false;
            try
            {
                bool usedSourceFallback = false;
                InkStatus status;
                if (_checkpointPath is { } path)
                {
                    status = InkStoneNative.inkstone_doc_restore_recovery(candidate, path);
                    if (status is InkStatus.ErrIo or InkStatus.ErrFormat or InkStatus.ErrNotFound)
                    {
                        status = _restoreSource(candidate);
                        usedSourceFallback = status == InkStatus.Ok;
                    }
                }
                else status = _restoreSource(candidate);
                if (status != InkStatus.Ok) return false;
                if (usedSourceFallback)
                {
                    // Leave the unreadable file at its unique path for diagnosis.
                    _checkpointPath = null;
                    _checkpointRevision = 0;
                }
                _documentGeneration++; // Discard older snapshots still being compressed.
                if (_checkpointPath != null && InkStoneNative.inkstone_doc_get_info(candidate, out var restored) == InkStatus.Ok)
                    _checkpointRevision = restored.Revision;
                if (_backgroundUndo) InkStoneNative.inkstone_engine_background_undo(candidate, 1);
                lock (_engineLifetime) _engine = candidate;
                candidate = 0;
                _recovering = false;
                RecoveryMessage = usedSourceFallback
                    ? "自动恢复副本无法读取，已重新打开上次保存的画稿。"
                    : "显卡已重新连接，画稿已恢复到最近保存的状态。";
                return true;
            }
            finally
            {
                if (candidate != 0) InkStoneNative.inkstone_engine_destroy(candidate);
            }
        }
    }
}
