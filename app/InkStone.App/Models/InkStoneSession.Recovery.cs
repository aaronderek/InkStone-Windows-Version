using InkStone.App.Native;

namespace InkStone.App.Models;

public sealed unsafe partial class InkStoneSession
{
    // Dirty polling never waits on compression, thumbnail rendering or tile readback.
    private readonly object _engineLifetime = new();
    private Func<nint, InkStatus> _restoreSource;
    private string? _checkpointPath;
    private FileStream? _checkpointClaim;
    private ulong _checkpointRevision;
    private long _documentGeneration;
    private bool _recovering;
    private bool _explicitlyDiscarded;
    internal bool IsRecovering { get { lock (_sync) return _recovering; } }
    internal bool HasPendingRecoveryCheckpoint { get { lock (_sync) return _checkpointPath != null; } }
    internal long DocumentGeneration { get { lock (_sync) return _documentGeneration; } }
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
        _checkpointClaim?.Dispose();
        _checkpointClaim = null;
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

    internal void CaptureCheckpoint(RecoveryCheckpointMetadata metadata, long generation)
    {
        string path = Path.Combine(RecoveryCatalog.DefaultRecoveryDirectory, $"owned-{Guid.NewGuid():N}.inkstone");
        nint snapshot;
        ulong revision;
        int docWidth = metadata.Width;
        int docHeight = metadata.Height;
        lock (_sync)
        {
            if (_disposed || _recovering || _engine == 0 || generation != _documentGeneration) return;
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
        FileStream? claim = null;
        try
        {
            Directory.CreateDirectory(RecoveryCatalog.DefaultRecoveryDirectory);
            claim = RecoveryCatalog.TryClaim(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        if (claim == null)
        {
            InkStoneNative.inkstone_doc_snapshot_free(snapshot);
            lock (_sync) ReportCheckpointFailure();
            return;
        }
        bool written;
        try
        {
            // Publish provenance first. A crash after the native writer commits can
            // never leave a private painting with its protection information missing.
            RecoveryCatalog.WriteMetadataAtomic(path, metadata with
            {
                Width = docWidth,
                Height = docHeight,
                SavedAtUtc = DateTimeOffset.UtcNow,
            });
            written = InkStoneNative.inkstone_doc_write_recovery(snapshot, path) == InkStatus.Ok;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            InkStoneNative.inkstone_doc_snapshot_free(snapshot);
            written = false;
        }
        lock (_sync)
        {
            if (_disposed || generation != _documentGeneration || !written)
            {
                DeleteCheckpoint(path);
                claim.Dispose();
                if (!_disposed && generation == _documentGeneration && !written) ReportCheckpointFailure();
                return;
            }
            DeleteCheckpoint(_checkpointPath);
            _checkpointClaim?.Dispose();
            _checkpointClaim = claim;
            _checkpointPath = path;
            _checkpointRevision = revision;
            _captureFailed = false;
        }
    }

    internal T WithFreshRecoveryCatalog<T>(Func<T> action, T failure)
    {
        lock (_sync)
        {
            _libraryVersion = null;
            return WithGalleryIndex(action, failure);
        }
    }

    internal Guid ImportRecoveryProject(string path, string title, bool locked) =>
        WithGalleryIndex(() =>
        {
            if (_engine == 0 || HasPendingRecoveryCheckpoint || IsDocumentDirtyOrTransforming()) return Guid.Empty;
            InkStatus status = InkStoneNative.inkstone_library_import_recovery(
                _library, _engine, path, title, locked ? (byte)1 : (byte)0, out var id);
            LastError = status == InkStatus.Ok ? null : InkStoneNative.GetLastError();
            if (status == InkStatus.Ok) SetLibraryRecoverySource(id.ToGuid());
            DrainNotificationsLocked();
            return status == InkStatus.Ok ? id.ToGuid() : Guid.Empty;
        }, Guid.Empty);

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
                    _checkpointClaim?.Dispose();
                    _checkpointClaim = null;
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
