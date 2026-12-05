using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace InkStone.App.WhatsNew;

/// <summary>
/// Immutable persisted snapshot of What's New state so writing any field always persists
/// the complete snapshot and a transient read error can never wipe a sibling field.
/// </summary>
public sealed record WhatsNewPersistedState(
    string? LastSeenVersion,
    bool AutoPresentDisabled);

/// <summary>
/// Storage abstraction for What's New version gating and auto-present preference
/// (supports atomic file persistence and isolated unit tests).
/// </summary>
public interface IWhatsNewStateStore
{
    string? ReadLastSeenVersion();
    void WriteLastSeenVersion(string version);
    void Reset();

    WhatsNewPersistedState ReadState() => new(ReadLastSeenVersion(), false);

    WhatsNewPersistedState UpdateState(WhatsNewPersistedState cached, Func<WhatsNewPersistedState, WhatsNewPersistedState> update)
    {
        var updated = update(cached);
        WriteState(updated);
        return updated;
    }

    void WriteState(WhatsNewPersistedState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!string.IsNullOrWhiteSpace(state.LastSeenVersion))
        {
            WriteLastSeenVersion(state.LastSeenVersion);
        }
    }
}

/// <summary>
/// In-memory store for headless unit tests and read-only disk fallback.
/// </summary>
public sealed class InMemoryWhatsNewStateStore : IWhatsNewStateStore
{
    private string? _lastSeenVersion;
    private bool _autoPresentDisabled;

    public InMemoryWhatsNewStateStore(string? initialVersion = null, bool autoPresentDisabled = false)
    {
        _lastSeenVersion = string.IsNullOrWhiteSpace(initialVersion) ? null : initialVersion.Trim();
        _autoPresentDisabled = autoPresentDisabled;
    }

    public string? ReadLastSeenVersion() => _lastSeenVersion;

    public void WriteLastSeenVersion(string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        _lastSeenVersion = version.Trim();
    }

    public WhatsNewPersistedState ReadState() => new(_lastSeenVersion, _autoPresentDisabled);

    public void WriteState(WhatsNewPersistedState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _lastSeenVersion = string.IsNullOrWhiteSpace(state.LastSeenVersion) ? null : state.LastSeenVersion.Trim();
        _autoPresentDisabled = state.AutoPresentDisabled;
    }

    public void Reset()
    {
        _lastSeenVersion = null;
        _autoPresentDisabled = false;
    }
}

/// <summary>
/// Unpackaged Windows local-data persistence for What's New state at
/// <c>%LOCALAPPDATA%\InkStone\whats_new_state.json</c> using atomic temp-file flush + move.
/// </summary>
public sealed class FileWhatsNewStateStore : IWhatsNewStateStore
{
    public const string FileName = "whats_new_state.json";

    private readonly string _directory;
    private readonly string _mutexName;

    public string FilePath { get; }

    /// <summary>
    /// Mirrors <c>GalleryVault.DefaultDataRoot</c> without depending on WinRT/WinUI assemblies so
    /// this class compiles cleanly into headless <c>net10.0</c> test projects.
    /// </summary>
    public static string DefaultDataRoot
    {
        get
        {
            string? local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrEmpty(local)) local = Environment.GetEnvironmentVariable("APPDATA");
            if (string.IsNullOrEmpty(local)) local = Path.GetTempPath();
            return Path.GetFullPath(Path.Combine(local, "InkStone"));
        }
    }

    public FileWhatsNewStateStore(string? dataRoot = null)
    {
        _directory = Path.GetFullPath(string.IsNullOrWhiteSpace(dataRoot) ? DefaultDataRoot : dataRoot);
        FilePath = Path.Combine(_directory, FileName);
        _mutexName = @"Local\InkStone.WhatsNew." +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FilePath.ToUpperInvariant())));
    }

    public string? ReadLastSeenVersion() => ReadState().LastSeenVersion;

    public WhatsNewPersistedState ReadState()
    {
        try
        {
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is 0 or > 16 * 1024) return new(null, false);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return new(null, false);

            string? version = null;
            if (doc.RootElement.TryGetProperty(WhatsNewState.StorageKeyName, out var prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                string? value = prop.GetString();
                version = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }

            bool autoPresentDisabled =
                doc.RootElement.TryGetProperty(WhatsNewState.AutoPresentDisabledKeyName, out var flag) &&
                flag.ValueKind == JsonValueKind.True;

            return new(version, autoPresentDisabled);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return new(null, false);
        }
    }

    public void WriteLastSeenVersion(string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        UpdateFile(current => current with { LastSeenVersion = version.Trim() });
    }

    public WhatsNewPersistedState UpdateState(WhatsNewPersistedState cached, Func<WhatsNewPersistedState, WhatsNewPersistedState> update) =>
        UpdateFile(update);

    private WhatsNewPersistedState UpdateFile(Func<WhatsNewPersistedState, WhatsNewPersistedState> update) =>
        WithWriteLock(() =>
        {
            var updated = update(ReadState());
            WriteAtomic(updated);
            return updated;
        });

    public void WriteState(WhatsNewPersistedState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        WithWriteLock(() => { WriteAtomic(state); return true; });
    }

    private T WithWriteLock<T>(Func<T> action)
    {
        using var mutex = new Mutex(false, _mutexName);
        try { mutex.WaitOne(); }
        catch (AbandonedMutexException) { }
        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }

    private void WriteAtomic(WhatsNewPersistedState state)
    {
        Directory.CreateDirectory(_directory);

        string? normalizedVersion = string.IsNullOrWhiteSpace(state.LastSeenVersion)
            ? null
            : state.LastSeenVersion.Trim();

        string tempPath = Path.Combine(_directory, $"whats_new_state.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    if (normalizedVersion is not null)
                    {
                        writer.WriteString(WhatsNewState.StorageKeyName, normalizedVersion);
                    }
                    if (state.AutoPresentDisabled)
                    {
                        writer.WriteBoolean(WhatsNewState.AutoPresentDisabledKeyName, true);
                    }
                    writer.WriteEndObject();
                    writer.Flush();
                }
                output.Flush(flushToDisk: true);
            }
            File.Move(tempPath, FilePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public void Reset()
    {
        try
        {
            WithWriteLock(() => { File.Delete(FilePath); return true; });
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
