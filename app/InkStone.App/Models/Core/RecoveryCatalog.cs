using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InkStone.App.Models;

/// <summary>
/// Sidecar metadata written atomically beside each <c>Library\Recovery\&lt;guid&gt;.inkstone</c>
/// checkpoint so startup recovery can display project title, dimensions, timestamp, and
/// Gallery Vault lock status without parsing full document tile payloads (Issue #54).
/// </summary>
public sealed record RecoveryCheckpointMetadata(
    string? ProjectId,
    string? FilePath,
    string Title,
    int Width,
    int Height,
    DateTimeOffset SavedAtUtc,
    bool WasLocked);

/// <summary>
/// A validated recovery checkpoint discovered on startup in <c>Library\Recovery\</c>.
/// </summary>
public sealed record DiscoveredRecoveryEntry(
    string CheckpointPath,
    string? MetadataPath,
    RecoveryCheckpointMetadata Metadata,
    long FileSizeBytes);

/// <summary>
/// Pure WinUI-free catalog managing crash recovery sidecar persistence, startup discovery,
/// corruption/orphan cleanup, age expiry, and bounded retention.
/// </summary>
public static class RecoveryCatalog
{
    public const int DefaultMaxRetained = 5;
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromDays(14);
    public const string FallbackRecoveryTitle = "未命名恢复画稿";

    private const string CheckpointExtension = ".inkstone";
    private const string MetadataSuffix = ".meta.json";
    private const int MagicLength = 11;

    private static readonly byte[] MagicV1 = "INKSTONE01\n"u8.ToArray();
    private static readonly byte[] MagicV2 = "INKSTONE02\n"u8.ToArray();
    private static readonly byte[] MagicV3 = "INKSTONE03\n"u8.ToArray();

    private static readonly JsonSerializerOptions MetadataJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string DefaultRecoveryDirectory =>
        Path.Combine(CrashDiagnostics.DefaultDataRoot, "Library", "Recovery");

    /// <summary>
    /// Computes the sidecar metadata path (<c>&lt;stem&gt;.meta.json</c>) for a recovery checkpoint path.
    /// </summary>
    public static string GetMetadataPath(string checkpointPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpointPath);
        if (checkpointPath.EndsWith(CheckpointExtension, StringComparison.OrdinalIgnoreCase))
        {
            return checkpointPath[..^CheckpointExtension.Length] + MetadataSuffix;
        }
        return checkpointPath + MetadataSuffix;
    }

    /// <summary>
    /// Atomically writes <paramref name="metadata"/> to the sibling <c>.meta.json</c> file
    /// using temp file + flush-to-disk + overwrite move.
    /// </summary>
    public static void WriteMetadataAtomic(string checkpointPath, RecoveryCheckpointMetadata metadata)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpointPath);
        ArgumentNullException.ThrowIfNull(metadata);

        string metaPath = GetMetadataPath(checkpointPath);
        string? dir = Path.GetDirectoryName(metaPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tempPath = $"{metaPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            string json = JsonSerializer.Serialize(metadata, MetadataJsonOptions);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tempPath, metaPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    /// <summary>
    /// Best-effort deletion of both the <c>.inkstone</c> checkpoint and its <c>.meta.json</c> sidecar.
    /// </summary>
    public static void DeleteCheckpointFiles(string? checkpointPath)
    {
        if (string.IsNullOrWhiteSpace(checkpointPath))
            return;

        TryDeleteFile(checkpointPath);
        TryDeleteFile(GetMetadataPath(checkpointPath));
    }

    /// <summary>
    /// Scans <paramref name="recoveryDirectory"/> for valid <c>.inkstone</c> checkpoints,
    /// cleans up zero-byte / invalid-header files, orphaned <c>.meta.json</c> sidecars, stale
    /// temp files, checkpoints older than <paramref name="maxAge"/>, and excess checkpoints beyond
    /// <paramref name="maxRetained"/>. Returns surviving valid entries sorted newest-first.
    /// </summary>
    public static IReadOnlyList<DiscoveredRecoveryEntry> DiscoverAndPrune(
        string recoveryDirectory,
        DateTimeOffset nowUtc,
        TimeSpan? maxAge = null,
        int maxRetained = DefaultMaxRetained)
    {
        if (string.IsNullOrWhiteSpace(recoveryDirectory) || !Directory.Exists(recoveryDirectory))
            return [];

        TimeSpan effectiveMaxAge = maxAge ?? DefaultMaxAge;
        int effectiveMaxRetained = Math.Max(1, maxRetained);

        var validEntries = new List<(DiscoveredRecoveryEntry Entry, DateTime FileMtimeUtc)>();
        var survivingMetaPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string[] checkpointFiles;
        try
        {
            checkpointFiles = Directory.GetFiles(recoveryDirectory, "*" + CheckpointExtension, SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        foreach (string checkpointPath in checkpointFiles)
        {
            string metaPath = GetMetadataPath(checkpointPath);
            FileInfo info;
            try
            {
                info = new FileInfo(checkpointPath);
                if (!info.Exists)
                    continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (info.Length < MagicLength || !HasValidInkstoneHeader(checkpointPath))
            {
                DeleteCheckpointFiles(checkpointPath);
                continue;
            }

            DateTime mtimeUtc = info.LastWriteTimeUtc;
            DateTimeOffset mtimeOffset = new(DateTime.SpecifyKind(mtimeUtc, DateTimeKind.Utc));

            string? resolvedMetaPath = null;
            RecoveryCheckpointMetadata? metadata = null;
            if (File.Exists(metaPath))
            {
                metadata = TryReadMetadata(metaPath);
                if (metadata != null)
                {
                    resolvedMetaPath = metaPath;
                }
                else
                {
                    TryDeleteFile(metaPath);
                }
            }

            if (metadata == null)
            {
                // Legacy v1.2.0 checkpoint without sidecar metadata.
                metadata = new RecoveryCheckpointMetadata(
                    ProjectId: null,
                    FilePath: null,
                    Title: FallbackRecoveryTitle,
                    Width: 0,
                    Height: 0,
                    SavedAtUtc: mtimeOffset,
                    WasLocked: false);
            }
            else if (metadata.SavedAtUtc == default)
            {
                metadata = metadata with { SavedAtUtc = mtimeOffset };
            }

            if (string.IsNullOrWhiteSpace(metadata.Title))
            {
                metadata = metadata with { Title = FallbackRecoveryTitle };
            }

            if (nowUtc - metadata.SavedAtUtc > effectiveMaxAge)
            {
                DeleteCheckpointFiles(checkpointPath);
                continue;
            }

            validEntries.Add((
                new DiscoveredRecoveryEntry(
                    CheckpointPath: checkpointPath,
                    MetadataPath: resolvedMetaPath,
                    Metadata: metadata,
                    FileSizeBytes: info.Length),
                mtimeUtc));

            if (resolvedMetaPath != null)
            {
                survivingMetaPaths.Add(Path.GetFullPath(resolvedMetaPath));
            }
        }

        // Sort newest-first before applying retention cap.
        validEntries.Sort((a, b) =>
        {
            int cmp = b.Entry.Metadata.SavedAtUtc.CompareTo(a.Entry.Metadata.SavedAtUtc);
            if (cmp != 0) return cmp;
            cmp = b.FileMtimeUtc.CompareTo(a.FileMtimeUtc);
            if (cmp != 0) return cmp;
            return string.Compare(b.Entry.CheckpointPath, a.Entry.CheckpointPath, StringComparison.OrdinalIgnoreCase);
        });

        var retained = new List<DiscoveredRecoveryEntry>(Math.Min(effectiveMaxRetained, validEntries.Count));
        for (int i = 0; i < validEntries.Count; i++)
        {
            var entry = validEntries[i].Entry;
            if (i < effectiveMaxRetained)
            {
                retained.Add(entry);
            }
            else
            {
                if (entry.MetadataPath != null)
                    survivingMetaPaths.Remove(Path.GetFullPath(entry.MetadataPath));
                DeleteCheckpointFiles(entry.CheckpointPath);
            }
        }

        // Remove orphaned .meta.json files and leftover temp files.
        CleanupOrphans(recoveryDirectory, survivingMetaPaths);

        return retained;
    }

    internal static bool HasValidInkstoneHeader(string path)
    {
        try
        {
            Span<byte> header = stackalloc byte[MagicLength];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int totalRead = 0;
            while (totalRead < MagicLength)
            {
                int read = fs.Read(header[totalRead..]);
                if (read == 0)
                    return false;
                totalRead += read;
            }
            return header.SequenceEqual(MagicV1) ||
                   header.SequenceEqual(MagicV2) ||
                   header.SequenceEqual(MagicV3);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static RecoveryCheckpointMetadata? TryReadMetadata(string metaPath)
    {
        try
        {
            using var fs = new FileStream(metaPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (fs.Length is 0 or > 64 * 1024)
                return null;
            return JsonSerializer.Deserialize<RecoveryCheckpointMetadata>(fs, MetadataJsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void CleanupOrphans(string recoveryDirectory, HashSet<string> survivingMetaPaths)
    {
        try
        {
            foreach (string metaFile in Directory.GetFiles(recoveryDirectory, "*" + MetadataSuffix, SearchOption.TopDirectoryOnly))
            {
                if (!survivingMetaPaths.Contains(Path.GetFullPath(metaFile)))
                {
                    TryDeleteFile(metaFile);
                }
            }

            foreach (string tmpFile in Directory.GetFiles(recoveryDirectory, "*.tmp", SearchOption.TopDirectoryOnly))
            {
                TryDeleteFile(tmpFile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
