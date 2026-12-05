using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using InkStone.App.Native;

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

        TryDeleteCheckpoint(checkpointPath);
    }

    internal static void WriteValidatedCopy(string source, string destination)
    {
        string fullDestination = Path.GetFullPath(destination);
        string temporary = Path.Combine(Path.GetDirectoryName(fullDestination)!, $".{Guid.NewGuid():N}.inkstone");
        try
        {
            using (var input = File.OpenRead(source))
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            nint engine = InkStoneNative.inkstone_engine_create(1, 1, 144, InkColorSpace.SRgb, 0);
            if (engine == 0) throw new IOException("无法启动恢复画稿验证。");
            try
            {
                if (InkStoneNative.inkstone_doc_open(engine, temporary) != InkStatus.Ok)
                    throw new IOException("恢复副本无法通过画稿格式验证。");
            }
            finally { InkStoneNative.inkstone_engine_destroy(engine); }
            File.Move(temporary, fullDestination, overwrite: true);
        }
        finally { TryDeleteFile(temporary); }
    }

    public static bool TryDeleteCheckpoint(string path)
    {
        try
        {
            File.Delete(path);
            File.Delete(GetMetadataPath(path));
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    // Windows releases the exclusive claim on process death. Writers keep it from
    // before publication until the checkpoint is retired or the session closes.
    public static FileStream? TryClaim(string path)
    {
        try
        {
            return new FileStream(path + ".claim", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    // null means the gallery could not establish provenance. Even a successful
    // Vault prompt cannot authorize an operation against an unreadable index.
    internal static bool? RequiresVault(DiscoveredRecoveryEntry entry,
        IReadOnlyDictionary<Guid, bool>? projectLocks, Func<string, bool> isManagedPath, Func<bool> vaultPresent)
    {
        if (projectLocks == null) return null;
        var meta = entry.Metadata;
        if (entry.MetadataPath != null)
        {
            if (meta.WasLocked) return true;
            if (Guid.TryParse(meta.ProjectId, out var id) && projectLocks.TryGetValue(id, out bool locked))
                return locked;
            if (meta.ProjectId == null && !string.IsNullOrWhiteSpace(meta.FilePath) &&
                Path.IsPathFullyQualified(meta.FilePath) && !isManagedPath(meta.FilePath)) return false;
        }
        return projectLocks.Values.Any(locked => locked) || vaultPresent();
    }

    public static DiscoveredRecoveryEntry? ReadClaimedEntry(string path)
    {
        var info = new FileInfo(path);
        if (!HasValidInkstoneHeader(path)) return null;
        string metaPath = GetMetadataPath(path);
        RecoveryCheckpointMetadata? metadata = null;
        try
        {
            using var fs = File.OpenRead(metaPath);
            if (fs.Length is > 0 and <= 65536)
            {
                using var json = JsonDocument.Parse(fs);
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("wasLocked", out var flag) &&
                    flag.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    metadata = json.RootElement.Deserialize<RecoveryCheckpointMetadata>(MetadataJsonOptions);
            }
        }
        catch (FileNotFoundException) { }
        catch (JsonException) { }
        var modified = new DateTimeOffset(info.LastWriteTimeUtc);
        var entry = metadata ?? new(null, null, FallbackRecoveryTitle, 0, 0, modified, true);
        if (string.IsNullOrWhiteSpace(entry.Title)) entry = entry with { Title = FallbackRecoveryTitle };
        if (entry.SavedAtUtc == default) entry = entry with { SavedAtUtc = modified };
        return new(path, metadata == null ? null : metaPath, entry, info.Length);
    }

    public static IReadOnlyList<DiscoveredRecoveryEntry> DiscoverAndPrune(
        string recoveryDirectory, DateTimeOffset nowUtc, TimeSpan? maxAge = null,
        int maxRetained = DefaultMaxRetained, bool skipLegacy = false)
    {
        var entries = new List<DiscoveredRecoveryEntry>();
        try
        {
            foreach (var path in Directory.GetFiles(recoveryDirectory, "*" + CheckpointExtension))
            {
                if (skipLegacy && !IsOwnedFormat(path)) continue;
                using var claim = TryClaim(path);
                if (claim == null) continue;
                try
                {
                    var entry = ReadClaimedEntry(path);
                    if (entry == null || nowUtc - entry.Metadata.SavedAtUtc > (maxAge ?? DefaultMaxAge))
                        TryDeleteCheckpoint(path);
                    else entries.Add(entry);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            // Only sidecar writers create this pattern. Acquire the corresponding claim
            // before removing an interrupted write, even if its checkpoint is still absent.
            foreach (var temp in Directory.GetFiles(recoveryDirectory, "*.meta.json.*.tmp"))
            {
                int suffix = temp.LastIndexOf(MetadataSuffix + ".", StringComparison.OrdinalIgnoreCase);
                string path = temp[..suffix] + CheckpointExtension;
                if (skipLegacy && !IsOwnedFormat(path)) continue;
                using var claim = TryClaim(path);
                if (claim != null) TryDeleteFile(temp);
            }

            foreach (var file in Directory.GetFiles(recoveryDirectory, "*" + MetadataSuffix))
            {
                var path = file[..^MetadataSuffix.Length] + CheckpointExtension;
                if (skipLegacy && !IsOwnedFormat(path)) continue;
                using var claim = TryClaim(path);
                if (claim == null) continue;
                try { File.GetAttributes(path); }
                catch (FileNotFoundException) { TryDeleteFile(file); }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        var ordered = entries.OrderByDescending(e => e.Metadata.SavedAtUtc)
            .ThenBy(e => e.CheckpointPath, StringComparer.OrdinalIgnoreCase).ToList();
        int cap = Math.Max(1, maxRetained);
        foreach (var excess in ordered.Skip(cap))
        {
            using var claim = TryClaim(excess.CheckpointPath);
            if (claim != null) TryDeleteCheckpoint(excess.CheckpointPath);
        }
        return ordered.Take(cap).ToList();
    }

    internal static bool IsOwnedFormat(string path) =>
        Path.GetFileName(path).StartsWith("owned-", StringComparison.OrdinalIgnoreCase);

    private static bool HasValidInkstoneHeader(string path)
    {
        Span<byte> header = stackalloc byte[MagicLength];
        using var file = File.OpenRead(path);
        if (file.Length < MagicLength) return false;
        file.ReadExactly(header);
        return header.SequenceEqual(MagicV1) || header.SequenceEqual(MagicV2) || header.SequenceEqual(MagicV3);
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
