using System;
using System.IO;
using System.Linq;
using System.Text;
using InkStone.App.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InkStone.Tests;

[TestClass]
public sealed class CrashDiagnosticsTests
{
    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"InkStone-CrashDiagTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [TestMethod]
    public void ScrubUserProfilePath_ReplacesBackslashAndForwardSlashCaseInsensitively()
    {
        const string fakeProfile = @"C:\Users\AliceArtist";
        string input = @"Failed opening C:\Users\AliceArtist\AppData\Local\InkStone\file.log and c:/users/aliceartist/docs/a.txt";
        string scrubbed = CrashDiagnostics.ScrubUserProfilePath(input, fakeProfile);

        Assert.IsFalse(scrubbed.Contains("AliceArtist", StringComparison.OrdinalIgnoreCase));
        StringAssert.Contains(scrubbed, @"%USERPROFILE%\AppData\Local\InkStone\file.log");
        StringAssert.Contains(scrubbed, "%USERPROFILE%/docs/a.txt");
    }

    [TestMethod]
    public void FormatCrashReport_IncludesMetadata_RecursiveAggregateException_AndTruncatesAt64KiB()
    {
        const string fakeProfile = @"C:\Users\SecretPainter";
        var innerA = new IOException(@"Disk full at C:\Users\SecretPainter\AppData\Local\InkStone\x.bin");
        var innerB = new InvalidOperationException("Nested inner failure", new UnauthorizedAccessException(@"Denied C:\Users\SecretPainter\doc"));
        var agg = new AggregateException("Multiple background failures", innerA, innerB);

        string report = CrashDiagnostics.FormatCrashReport(
            source: "TaskScheduler.UnobservedTaskException",
            exception: agg,
            message: @"Top message referencing C:\Users\SecretPainter\test",
            isTerminating: false,
            nativeLastError: "D3D12 device removed",
            appVersion: "1.2.1",
            timestampUtc: new DateTimeOffset(2026, 12, 5, 8, 30, 0, TimeSpan.Zero),
            userProfilePath: fakeProfile);

        StringAssert.Contains(report, "AppVersion   : 1.2.1");
        StringAssert.Contains(report, "Source       : TaskScheduler.UnobservedTaskException");
        StringAssert.Contains(report, "IsTerminating: False");
        StringAssert.Contains(report, "NativeError  : D3D12 device removed");
        StringAssert.Contains(report, "InnerException[0]:");
        StringAssert.Contains(report, "InnerException[1]:");
        StringAssert.Contains(report, "System.UnauthorizedAccessException");
        Assert.IsFalse(report.Contains("SecretPainter", StringComparison.OrdinalIgnoreCase), "User profile name must be scrubbed everywhere.");

        // 64 KiB truncation ceiling check (including multi-byte UTF-8 CJK characters).
        string hugeMessage = string.Concat(Enumerable.Repeat("画布异常堆栈日志测试数据_", 6000));
        string truncated = CrashDiagnostics.FormatCrashReport(
            source: "Application.UnhandledException",
            exception: new InvalidOperationException(hugeMessage),
            message: hugeMessage,
            isTerminating: true,
            nativeLastError: null,
            appVersion: "1.2.1");

        int byteCount = Encoding.UTF8.GetByteCount(truncated);
        Assert.IsTrue(byteCount <= CrashDiagnostics.MaxLogEntryBytes, $"Expected <= {CrashDiagnostics.MaxLogEntryBytes} bytes, got {byteCount}.");
        StringAssert.Contains(truncated, "[truncated to 64 KiB]");
    }

    [TestMethod]
    public void WriteCrashLog_WritesToDisk_RotatesToMax10Files_AndNeverThrowsOnInvalidDir()
    {
        string tempDir = CreateTempDir();
        try
        {
            string? lastPath = null;
            for (int i = 0; i < 14; i++)
            {
                lastPath = CrashDiagnostics.WriteCrashLog(
                    source: "Application.UnhandledException",
                    exception: new InvalidOperationException($"Simulated crash #{i}"),
                    message: $"Msg #{i}",
                    isTerminating: true,
                    nativeLastError: null,
                    appVersion: "1.2.1",
                    logsDirectoryOverride: tempDir);
                Assert.IsNotNull(lastPath);
                Assert.IsTrue(File.Exists(lastPath));
            }

            var logs = Directory.GetFiles(tempDir, "crash-*.log");
            Assert.AreEqual(CrashDiagnostics.MaxCrashLogFiles, logs.Length, "Log rotation must retain at most 10 crash files.");

            string content = File.ReadAllText(lastPath!);
            StringAssert.Contains(content, "Simulated crash #13");
            Assert.IsTrue(new FileInfo(lastPath!).Length <= CrashDiagnostics.MaxLogEntryBytes);

            // Unwritable directory (file sitting where directory belongs) must return null without throwing!
            string blockingFile = Path.Combine(tempDir, "not-a-directory");
            File.WriteAllText(blockingFile, "block");
            string? failedWrite = CrashDiagnostics.WriteCrashLog(
                source: "AppDomain.UnhandledException",
                exception: new Exception("boom"),
                message: null,
                isTerminating: true,
                nativeLastError: null,
                appVersion: "1.2.1",
                logsDirectoryOverride: blockingFile);
            Assert.IsNull(failedWrite, "Crash log writer must never throw when disk path is unwritable.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
