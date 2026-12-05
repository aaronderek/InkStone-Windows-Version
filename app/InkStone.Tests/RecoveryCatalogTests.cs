using System;
using System.IO;
using System.Text;
using InkStone.App.Models;
using InkStone.App.Native;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InkStone.Tests;

[TestClass]
public sealed class RecoveryCatalogTests
{
    private static readonly byte[] ValidInkstonePayload = Encoding.ASCII.GetBytes("INKSTONE03\n{\"dummy\":true}");

    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"InkStone-RecoveryTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string WriteValidCheckpoint(string dir, string name, DateTimeOffset savedAtUtc, RecoveryCheckpointMetadata? meta = null)
    {
        string path = Path.Combine(dir, name);
        File.WriteAllBytes(path, ValidInkstonePayload);
        File.SetLastWriteTimeUtc(path, savedAtUtc.UtcDateTime);
        if (meta != null)
        {
            RecoveryCatalog.WriteMetadataAtomic(path, meta);
        }
        return path;
    }

    [TestMethod]
    public void DiscoverAndPrune_PreservesBusyCheckpointAndMetadata()
    {
        string dir = CreateTempDir();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var meta = new RecoveryCheckpointMetadata(null, null, "private", 1, 1, now, true);
            string path = WriteValidCheckpoint(dir, "owned-a.inkstone", now, meta);
            string sidecar = RecoveryCatalog.GetMetadataPath(path);
            using (var claim = RecoveryCatalog.TryClaim(path))
            {
                Assert.IsNotNull(claim);
                Assert.IsNull(RecoveryCatalog.TryClaim(path));
                Assert.AreEqual(0, RecoveryCatalog.DiscoverAndPrune(dir, now).Count);
            }
            foreach (string busy in new[] { path, sidecar })
            {
                using var held = new FileStream(busy, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                Assert.AreEqual(0, RecoveryCatalog.DiscoverAndPrune(dir, now).Count);
                Assert.IsTrue(File.Exists(path));
                Assert.IsTrue(File.Exists(sidecar));
            }
            Assert.AreEqual(meta, RecoveryCatalog.DiscoverAndPrune(dir, now).Single().Metadata);

            var legacy = WriteValidCheckpoint(dir, "legacy.inkstone", now.AddDays(-30), meta);
            Assert.AreEqual(1, RecoveryCatalog.DiscoverAndPrune(dir, now, skipLegacy: true).Count);
            Assert.IsTrue(File.Exists(legacy));
            Assert.IsTrue(File.Exists(RecoveryCatalog.GetMetadataPath(legacy)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [TestMethod]
    public void RecoveryProtection_UsesCurrentProjectAndFailsClosedForMissingProvenance()
    {
        Guid id = Guid.NewGuid();
        var locks = new Dictionary<Guid, bool> { [id] = false };
        var metadata = new RecoveryCheckpointMetadata(id.ToString(), null, "art", 1, 1, DateTimeOffset.UtcNow, false);
        var entry = new DiscoveredRecoveryEntry("source.inkstone", "source.meta.json", metadata, 200);
        bool? Assess(DiscoveredRecoveryEntry e, bool vault) =>
            RecoveryCatalog.RequiresVault(e, locks, _ => true, () => vault);

        Assert.AreEqual(false, Assess(entry, true));
        locks[id] = true;
        Assert.AreEqual(true, Assess(entry, true));
        Assert.AreEqual(true, Assess(entry with { MetadataPath = null }, false));
        locks.Clear();
        Assert.AreEqual(true, Assess(entry, true));
        Assert.AreEqual(false, Assess(entry with { MetadataPath = null }, false));
        Assert.AreEqual(true, Assess(entry with { Metadata = metadata with { WasLocked = true } }, false));
        Assert.IsNull(RecoveryCatalog.RequiresVault(entry, null, _ => false, () => false));
    }

    [TestMethod]
    public void ValidatedCopy_PreservesExistingDestinationAndSourceOnFailure()
    {
        string dir = CreateTempDir();
        try
        {
            string source = WriteValidCheckpoint(dir, "source.inkstone", DateTimeOffset.UtcNow);
            string destination = Path.Combine(dir, "destination.inkstone");
            File.WriteAllText(destination, "existing artwork");
            Assert.ThrowsExactly<IOException>(() => RecoveryCatalog.WriteValidatedCopy(source, destination));
            Assert.AreEqual("existing artwork", File.ReadAllText(destination));
            CollectionAssert.AreEqual(ValidInkstonePayload, File.ReadAllBytes(source));
            Assert.AreEqual(2, Directory.GetFiles(dir).Length);
            nint engine = InkStoneNative.inkstone_engine_create(16, 16, 144, InkColorSpace.SRgb, 0);
            Assert.AreNotEqual((nint)0, engine);
            try { Assert.AreEqual(InkStatus.Ok, InkStoneNative.inkstone_doc_save(engine, source)); }
            finally { InkStoneNative.inkstone_engine_destroy(engine); }
            RecoveryCatalog.WriteValidatedCopy(source, destination);
            CollectionAssert.AreEqual(File.ReadAllBytes(source), File.ReadAllBytes(destination));
        }
        finally { Directory.Delete(dir, true); }
    }

    [TestMethod]
    public void WriteMetadataAtomic_RoundTripsAllFieldsIncludingWasLocked_AndDeletesTogether()
    {
        string dir = CreateTempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
            var expected = new RecoveryCheckpointMetadata(
                ProjectId: Guid.NewGuid().ToString("D"),
                FilePath: @"C:\Art\secret.inkstone",
                Title: "私密线稿",
                Width: 3000,
                Height: 4000,
                SavedAtUtc: now.AddMinutes(-2),
                WasLocked: true);

            string checkpoint = WriteValidCheckpoint(dir, "locked.inkstone", now.AddMinutes(-2), expected);
            string metaPath = RecoveryCatalog.GetMetadataPath(checkpoint);
            Assert.IsTrue(File.Exists(metaPath));
            StringAssert.EndsWith(metaPath, "locked.meta.json");

            var discovered = RecoveryCatalog.DiscoverAndPrune(dir, now);
            Assert.AreEqual(1, discovered.Count);
            Assert.AreEqual(checkpoint, discovered[0].CheckpointPath);
            Assert.AreEqual(metaPath, discovered[0].MetadataPath);
            Assert.AreEqual(expected, discovered[0].Metadata);
            Assert.IsTrue(discovered[0].Metadata.WasLocked);
            Assert.AreEqual(ValidInkstonePayload.Length, discovered[0].FileSizeBytes);

            RecoveryCatalog.DeleteCheckpointFiles(checkpoint);
            Assert.IsFalse(File.Exists(checkpoint));
            Assert.IsFalse(File.Exists(metaPath));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void DiscoverAndPrune_SupportsLegacyCheckpointWithoutSidecar_AndPrunesZeroByteCorruptOrphanStaleAndExcess()
    {
        string dir = CreateTempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

            // 1. Zero-byte & invalid-header checkpoints -> deleted along with any sidecars.
            string zeroPath = Path.Combine(dir, "zero.inkstone");
            File.WriteAllBytes(zeroPath, []);
            RecoveryCatalog.WriteMetadataAtomic(zeroPath, new RecoveryCheckpointMetadata(null, null, "Zero", 100, 100, now, false));

            string corruptPath = Path.Combine(dir, "corrupt.inkstone");
            File.WriteAllBytes(corruptPath, Encoding.ASCII.GetBytes("NOT_INKSTONE_DATA_12345"));

            // 2. Orphaned .meta.json (no matching .inkstone) & leftover .tmp -> deleted.
            string orphanMeta = Path.Combine(dir, "orphan.meta.json");
            File.WriteAllText(orphanMeta, "{}");
            string leftoverTmp = Path.Combine(dir, "orphan.meta.json.1234.tmp");
            File.WriteAllText(leftoverTmp, "tmp");

            // 3. Stale checkpoint (> 14 days old) -> deleted.
            string stalePath = WriteValidCheckpoint(
                dir,
                "stale.inkstone",
                now.AddDays(-15),
                new RecoveryCheckpointMetadata(null, null, "Old", 500, 500, now.AddDays(-15), false));

            // 4. Legacy v1.2.0 checkpoint without .meta.json (newest - 3 minutes) -> preserved with synthesized fallback metadata!
            string legacyPath = WriteValidCheckpoint(dir, "legacy.inkstone", now.AddMinutes(-3), meta: null);

            // 5. Six more valid checkpoints -> total 7 valid, retention cap = 5 -> 2 oldest deleted, 5 newest returned newest-first!
            string[] created = new string[6];
            for (int i = 0; i < 6; i++)
            {
                var ts = now.AddMinutes(-(i + 1) * 10); // -10, -20, -30, -40, -50, -60 min
                created[i] = WriteValidCheckpoint(
                    dir,
                    $"snap-{i}.inkstone",
                    ts,
                    new RecoveryCheckpointMetadata(null, null, $"Snap {i}", 1024, 768, ts, false));
            }

            var surviving = RecoveryCatalog.DiscoverAndPrune(dir, now, maxAge: TimeSpan.FromDays(14), maxRetained: 5);

            Assert.AreEqual(5, surviving.Count, "At most maxRetained (5) newest checkpoints should survive.");

            // Newest should be legacy (-3m), then snap-0 (-10m), snap-1 (-20m), snap-2 (-30m), snap-3 (-40m).
            Assert.AreEqual(legacyPath, surviving[0].CheckpointPath);
            Assert.IsNull(surviving[0].MetadataPath);
            Assert.AreEqual(RecoveryCatalog.FallbackRecoveryTitle, surviving[0].Metadata.Title);
            Assert.IsTrue(surviving[0].Metadata.WasLocked);

            Assert.AreEqual("Snap 0", surviving[1].Metadata.Title);
            Assert.AreEqual("Snap 1", surviving[2].Metadata.Title);
            Assert.AreEqual("Snap 2", surviving[3].Metadata.Title);
            Assert.AreEqual("Snap 3", surviving[4].Metadata.Title);

            // Verify all invalid, orphan, stale, and excess files were physically deleted from disk.
            Assert.IsFalse(File.Exists(zeroPath));
            Assert.IsFalse(File.Exists(RecoveryCatalog.GetMetadataPath(zeroPath)));
            Assert.IsFalse(File.Exists(corruptPath));
            Assert.IsFalse(File.Exists(orphanMeta));
            Assert.IsFalse(File.Exists(leftoverTmp));
            Assert.IsFalse(File.Exists(stalePath));
            Assert.IsFalse(File.Exists(RecoveryCatalog.GetMetadataPath(stalePath)));
            Assert.IsFalse(File.Exists(created[4]), "6th oldest checkpoint must be pruned.");
            Assert.IsFalse(File.Exists(created[5]), "7th oldest checkpoint must be pruned.");
            Assert.IsFalse(File.Exists(RecoveryCatalog.GetMetadataPath(created[4])));
            Assert.IsFalse(File.Exists(RecoveryCatalog.GetMetadataPath(created[5])));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
