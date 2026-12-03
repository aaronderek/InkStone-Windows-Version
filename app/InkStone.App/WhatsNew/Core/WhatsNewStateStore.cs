using System;
using System.IO;
using System.Text.Json;

namespace InkStone.App.WhatsNew;

/// <summary>
/// Storage abstraction for What's New version gating (supports atomic file persistence and isolated unit tests).
/// </summary>
public interface IWhatsNewStateStore
{
    string? ReadLastSeenVersion();
    void WriteLastSeenVersion(string version);
    void Reset();

    /// <summary>
    /// True when the user ticked "don't show What's New automatically again". Manual replay from
    /// the Help menu is never affected.
    /// </summary>
    bool ReadAutoPresentDisabled() => false;

    void WriteAutoPresentDisabled(bool disabled) { }
}

/// <summary>
/// In-memory store for headless unit tests and read-only disk fallback.
/// </summary>
public sealed class InMemoryWhatsNewStateStore : IWhatsNewStateStore
{
    private string? _lastSeenVersion;
    private bool _autoPresentDisabled;

    public InMemoryWhatsNewStateStore(string? initialVersion = null)
    {
        _lastSeenVersion = initialVersion;
    }

    public string? ReadLastSeenVersion() => _lastSeenVersion;

    public void WriteLastSeenVersion(string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        _lastSeenVersion = version;
    }

    public void Reset()
    {
        _lastSeenVersion = null;
        _autoPresentDisabled = false;
    }

    public bool ReadAutoPresentDisabled() => _autoPresentDisabled;

    public void WriteAutoPresentDisabled(bool disabled) => _autoPresentDisabled = disabled;
}

/// <summary>
/// Unpackaged Windows local-data persistence for What's New state at
/// <c>%LOCALAPPDATA%\InkStone\whats_new_state.json</c> using atomic temp-file flush + move.
/// </summary>
public sealed class FileWhatsNewStateStore : IWhatsNewStateStore
{
    public const string FileName = "whats_new_state.json";

    private readonly string _directory;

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
    }

    public string? ReadLastSeenVersion() => ReadFields().LastSeenVersion;

    public bool ReadAutoPresentDisabled() => ReadFields().AutoPresentDisabled;

    public void WriteLastSeenVersion(string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        var current = ReadFields();
        WriteFields(version.Trim(), current.AutoPresentDisabled);
    }

    public void WriteAutoPresentDisabled(bool disabled)
    {
        var current = ReadFields();
        WriteFields(current.LastSeenVersion, disabled);
    }

    private (string? LastSeenVersion, bool AutoPresentDisabled) ReadFields()
    {
        try
        {
            if (!File.Exists(FilePath)) return (null, false);
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is 0 or > 16 * 1024) return (null, false);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, false);

            string? version = null;
            if (doc.RootElement.TryGetProperty(WhatsNewState.StorageKeyName, out var prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                string? value = prop.GetString();
                version = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }

            bool disabled = doc.RootElement.TryGetProperty(WhatsNewState.AutoPresentDisabledKeyName, out var flag) &&
                flag.ValueKind == JsonValueKind.True;
            return (version, disabled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return (null, false);
        }
    }

    private void WriteFields(string? version, bool autoPresentDisabled)
    {
        Directory.CreateDirectory(_directory);

        string tempPath = Path.Combine(_directory, $"whats_new_state.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    if (version is not null)
                    {
                        writer.WriteString(WhatsNewState.StorageKeyName, version);
                    }
                    if (autoPresentDisabled)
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
            if (File.Exists(FilePath)) File.Delete(FilePath);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
