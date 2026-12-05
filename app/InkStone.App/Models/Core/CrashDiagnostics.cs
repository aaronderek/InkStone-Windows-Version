using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace InkStone.App.Models;

/// <summary>
/// Release-safe, privacy-scrubbed, rotating crash log writer for UI-thread, AppDomain,
/// and unobserved task exceptions (Issue #30). Pure WinUI-free core for headless unit testing.
/// </summary>
public static class CrashDiagnostics
{
    public const int MaxCrashLogFiles = 10;
    public const int MaxLogEntryBytes = 64 * 1024;
    private const int MaxExceptionDepth = 16;
    private const string TruncationMarker = "\n... [truncated to 64 KiB]\n";

    private static readonly object WriteLock = new();
    private static int _fileSequence;

    [ThreadStatic]
    private static bool _writingOnCurrentThread;

    /// <summary>
    /// Resolves <c>%LOCALAPPDATA%\InkStone</c> without WinRT dependencies.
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

    /// <summary>
    /// Durable crash diagnostic directory: <c>%LOCALAPPDATA%\InkStone\Logs</c>.
    /// </summary>
    public static string LogsDirectoryPath => Path.Combine(DefaultDataRoot, "Logs");

    /// <summary>
    /// Replaces occurrences of the current Windows user profile path (both backslash and
    /// forward-slash forms, case-insensitively) with <c>%USERPROFILE%</c> so crash logs
    /// can be shared safely in issue reports.
    /// </summary>
    public static string ScrubUserProfilePath(string text, string? userProfilePath = null)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        string? profile = userProfilePath;
        if (string.IsNullOrWhiteSpace(profile))
            profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(profile))
            profile = Environment.GetEnvironmentVariable("USERPROFILE");
        if (string.IsNullOrWhiteSpace(profile))
            return text;

        string trimmed = profile.TrimEnd('\\', '/');
        if (trimmed.Length == 0)
            return text;

        string scrubbed = text.Replace(trimmed, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        string slashVariant = trimmed.Replace('\\', '/');
        if (!string.Equals(slashVariant, trimmed, StringComparison.Ordinal))
        {
            scrubbed = scrubbed.Replace(slashVariant, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        }
        return scrubbed;
    }

    /// <summary>
    /// Formats a bounded, privacy-scrubbed diagnostic crash report.
    /// </summary>
    public static string FormatCrashReport(
        string source,
        Exception? exception,
        string? message,
        bool isTerminating,
        string? nativeLastError,
        string appVersion,
        DateTimeOffset? timestampUtc = null,
        string? userProfilePath = null)
    {
        DateTimeOffset now = timestampUtc ?? DateTimeOffset.UtcNow;
        var sb = new StringBuilder(2048);

        sb.AppendLine("=== InkStone Crash Diagnostic Report ===");
        sb.AppendLine($"TimestampUtc : {now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"AppVersion   : {(string.IsNullOrWhiteSpace(appVersion) ? "unknown" : appVersion.Trim())}");
        sb.AppendLine($"OS           : {Environment.OSVersion.VersionString} ({RuntimeInformation.OSDescription})");
        sb.AppendLine($"Architecture : {RuntimeInformation.ProcessArchitecture}");
        sb.AppendLine($"Runtime      : {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"ProcessId    : {Environment.ProcessId}");
        sb.AppendLine($"Source       : {(string.IsNullOrWhiteSpace(source) ? "Unknown" : source.Trim())}");
        sb.AppendLine($"IsTerminating: {isTerminating}");

        if (exception != null)
        {
            sb.AppendLine($"HResult      : 0x{exception.HResult:X8}");
        }

        if (!string.IsNullOrWhiteSpace(message))
        {
            sb.AppendLine($"Message      : {ScrubUserProfilePath(message.Trim(), userProfilePath)}");
        }

        if (!string.IsNullOrWhiteSpace(nativeLastError))
        {
            sb.AppendLine($"NativeError  : {ScrubUserProfilePath(nativeLastError.Trim(), userProfilePath)}");
        }

        if (exception != null)
        {
            sb.AppendLine();
            sb.AppendLine("--- Exception Details ---");
            AppendExceptionRecursive(sb, exception, depth: 0, visited: new HashSet<Exception>(ReferenceEqualityComparer.Instance), userProfilePath);
        }

        return TruncateToUtf8ByteBudget(sb.ToString(), MaxLogEntryBytes);
    }

    /// <summary>
    /// Writes a crash diagnostic file under <c>%LOCALAPPDATA%\InkStone\Logs</c> (or
    /// <paramref name="logsDirectoryOverride"/>) and rotates old files beyond <see cref="MaxCrashLogFiles"/>.
    /// Completely guarded against exceptions and re-entrancy so calling from fatal handlers never throws.
    /// </summary>
    public static string? WriteCrashLog(
        string source,
        Exception? exception,
        string? message,
        bool isTerminating,
        string? nativeLastError,
        string appVersion,
        string? logsDirectoryOverride = null)
    {
        if (_writingOnCurrentThread)
            return null;

        _writingOnCurrentThread = true;
        try
        {
            string logsDir = string.IsNullOrWhiteSpace(logsDirectoryOverride)
                ? LogsDirectoryPath
                : Path.GetFullPath(logsDirectoryOverride);

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            string report = FormatCrashReport(
                source,
                exception,
                message,
                isTerminating,
                nativeLastError,
                appVersion,
                nowUtc);

            lock (WriteLock)
            {
                Directory.CreateDirectory(logsDir);

                string baseName = $"crash-{nowUtc.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)}-{Environment.ProcessId}";
                string filePath = Path.Combine(logsDir, baseName + ".log");
                if (File.Exists(filePath))
                {
                    int seq = Interlocked.Increment(ref _fileSequence);
                    filePath = Path.Combine(logsDir, $"{baseName}-{seq:D4}.log");
                }

                byte[] bytes = Encoding.UTF8.GetBytes(report);
                using (var fs = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }

                RotateLogsLocked(logsDir, MaxCrashLogFiles);
                return filePath;
            }
        }
        catch
        {
            // Never throw or recurse from a fatal diagnostic handler.
            return null;
        }
        finally
        {
            _writingOnCurrentThread = false;
        }
    }

    private static void AppendExceptionRecursive(
        StringBuilder sb,
        Exception ex,
        int depth,
        HashSet<Exception> visited,
        string? userProfilePath)
    {
        if (depth > MaxExceptionDepth)
        {
            sb.AppendLine($"[Depth limit ({MaxExceptionDepth}) reached]");
            return;
        }

        if (!visited.Add(ex))
        {
            sb.AppendLine($"[Cyclic exception reference: {ex.GetType().FullName}]");
            return;
        }

        string indent = depth == 0 ? string.Empty : new string(' ', depth * 2);
        sb.Append(indent)
          .Append(ex.GetType().FullName)
          .Append($" (HResult=0x{ex.HResult:X8}): ")
          .AppendLine(ScrubUserProfilePath(ex.Message ?? string.Empty, userProfilePath));

        if (!string.IsNullOrWhiteSpace(ex.StackTrace))
        {
            string scrubbedStack = ScrubUserProfilePath(ex.StackTrace, userProfilePath);
            foreach (string line in scrubbedStack.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                sb.Append(indent).Append("  ").AppendLine(line);
            }
        }

        if (ex is AggregateException agg && agg.InnerExceptions.Count > 0)
        {
            for (int i = 0; i < agg.InnerExceptions.Count; i++)
            {
                sb.Append(indent).AppendLine($"--> InnerException[{i}]:");
                AppendExceptionRecursive(sb, agg.InnerExceptions[i], depth + 1, visited, userProfilePath);
            }
        }
        else if (ex.InnerException != null)
        {
            sb.Append(indent).AppendLine("--> InnerException:");
            AppendExceptionRecursive(sb, ex.InnerException, depth + 1, visited, userProfilePath);
        }
    }

    private static string TruncateToUtf8ByteBudget(string content, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(content) <= maxBytes)
            return content;

        int markerBytes = Encoding.UTF8.GetByteCount(TruncationMarker);
        int contentBudget = Math.Max(0, maxBytes - markerBytes);

        // Trim by UTF-16 code units without splitting surrogate pairs.
        int lo = 0;
        int hi = content.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo + 1) / 2);
            if (Encoding.UTF8.GetByteCount(content.AsSpan(0, mid)) <= contentBudget)
                lo = mid;
            else
                hi = mid - 1;
        }

        if (lo > 0 && char.IsHighSurrogate(content[lo - 1]))
            lo--;

        return string.Concat(content.AsSpan(0, lo), TruncationMarker);
    }

    private static void RotateLogsLocked(string logsDir, int maxFiles)
    {
        try
        {
            var files = new DirectoryInfo(logsDir)
                .EnumerateFiles("crash-*.log", SearchOption.TopDirectoryOnly)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ThenByDescending(f => f.Name, StringComparer.Ordinal)
                .ToList();

            for (int i = maxFiles; i < files.Count; i++)
            {
                try
                {
                    files[i].Delete();
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
