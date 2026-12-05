using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using InkStone.App.Models;
using InkStone.App.Native;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InkStone.Tests;

[TestClass]
public sealed unsafe class LayerActionNotificationTests
{
    private const string ExpectedPassThroughRejectionMessage =
        "单独合并会改变穿透效果的像素。请保留此图层组，或使用“合并可见图层”将背景一起合并。";

    // ── Pure Policy Unit Tests ───────────────────────────────────────────────

    [TestMethod]
    public void SelectErrorNotification_ReturnsNullOnOkStatus()
    {
        Assert.IsNull(LayerActionNotificationPolicy.SelectErrorNotification(
            InkStatus.Ok,
            nativeError: "不支持的操作: should be ignored",
            drainedNotifications: null,
            fallbackMessage: "合并组失败"));
    }

    [TestMethod]
    public void SelectErrorNotification_StripsUnsupportedPrefixForCleanToast()
    {
        string raw = $"不支持的操作: {ExpectedPassThroughRejectionMessage}";
        Assert.AreEqual(
            ExpectedPassThroughRejectionMessage,
            LayerActionNotificationPolicy.SelectErrorNotification(
                InkStatus.ErrUnsupported,
                raw,
                drainedNotifications: null,
                fallbackMessage: "合并组失败"));

        string rawFullWidth = $"不支持的操作：{ExpectedPassThroughRejectionMessage}";
        Assert.AreEqual(
            ExpectedPassThroughRejectionMessage,
            LayerActionNotificationPolicy.SelectErrorNotification(
                InkStatus.ErrUnsupported,
                rawFullWidth,
                drainedNotifications: null,
                fallbackMessage: "合并组失败"));

        // Prefix without trailing detail keeps the trimmed message rather than dropping it
        Assert.AreEqual(
            "不支持的操作:",
            LayerActionNotificationPolicy.SelectErrorNotification(
                InkStatus.ErrUnsupported,
                "不支持的操作:   ",
                drainedNotifications: null,
                fallbackMessage: "合并组失败"));
    }

    [TestMethod]
    public void SelectErrorNotification_DeduplicatesWhenEngineAlreadyQueuedSameMessage()
    {
        string raw = $"不支持的操作: {ExpectedPassThroughRejectionMessage}";

        // Deduplicates against formatted text
        Assert.IsNull(LayerActionNotificationPolicy.SelectErrorNotification(
            InkStatus.ErrUnsupported,
            raw,
            drainedNotifications: [ExpectedPassThroughRejectionMessage],
            fallbackMessage: "合并组失败"));

        // Deduplicates against raw text
        Assert.IsNull(LayerActionNotificationPolicy.SelectErrorNotification(
            InkStatus.ErrUnsupported,
            raw,
            drainedNotifications: [raw],
            fallbackMessage: "合并组失败"));

        // Preserves error when an unrelated notification was drained
        Assert.AreEqual(
            ExpectedPassThroughRejectionMessage,
            LayerActionNotificationPolicy.SelectErrorNotification(
                InkStatus.ErrUnsupported,
                raw,
                drainedNotifications: ["其他提示"],
                fallbackMessage: "合并组失败"));
    }

    [TestMethod]
    public void SelectErrorNotification_PreservesNonUnsupportedErrorAndUsesFallbackOnlyWhenEmpty()
    {
        Assert.AreEqual(
            "GPU 错误: 设备丢失",
            LayerActionNotificationPolicy.SelectErrorNotification(
                InkStatus.ErrGpu,
                "GPU 错误: 设备丢失",
                drainedNotifications: null,
                fallbackMessage: "向下合并失败"));

        Assert.AreEqual(
            "向下合并失败",
            LayerActionNotificationPolicy.SelectErrorNotification(
                InkStatus.ErrGpu,
                nativeError: null,
                drainedNotifications: null,
                fallbackMessage: "向下合并失败"));

        // If native already emitted a notification and GetLastError is empty, do not emit fallback
        Assert.IsNull(LayerActionNotificationPolicy.SelectErrorNotification(
            InkStatus.ErrGpu,
            nativeError: "   ",
            drainedNotifications: ["已有通知"],
            fallbackMessage: "向下合并失败"));
    }

    // ── Live FFI Regression Tests (inkstone_core.dll) ────────────────────────

    [TestMethod]
    public void PassThroughFlattenRejection_MergeGroup_ApplyMask_MergeDown_SurfaceChineseErrorViaFfi()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"inkstone_pt_notify_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string psdPath = Path.Combine(tempDir, "passthrough.psd");

        try
        {
            File.WriteAllBytes(psdPath, BuildMinimalPassThroughPsd());

            nint eng = InkStoneNative.inkstone_engine_create(16, 16, 300, InkColorSpace.SRgb, withPaper: 0);
            Assert.AreNotEqual((nint)0, eng, $"Failed to create InkEngine: {InkStoneNative.GetLastError()}");
            try
            {
                AssertOk(InkStoneNative.inkstone_doc_import_file(eng, psdPath));
                DrainNotifications(eng); // discard any import notices

                var layers = ListLayers(eng);
                var bg = layers.Single(l => l.GetName() == "Bg");
                var group = layers.Single(l => l.GetName() == "PassGroup");
                var child = layers.Single(l => l.GetName() == "Child");

                Assert.AreEqual(InkLayerKind.Group, group.Kind);
                Assert.AreEqual(group.Id, child.ParentId);

                // Configure translucent backdrop + pass-through group opacity where the nested
                // alpha mix lands between single-RGBA8 representable values (margins >= 0.16 LSB):
                //   tile.a = 0.67 * 4/255 = 2.68/255 -> 3/255
                //   group_over_bg.a = 4 + 110 * (251/255) = 112.275/255 -> 112/255
                //   appearance.a = 110 + 0.67 * (112 - 110) = 111.34/255 -> 111/255
                //   flattened.a = 3 + 110 * (252/255) = 111.706/255 -> 112/255
                AssertOk(InkStoneNative.inkstone_layer_set_active(eng, bg.Id, editMask: 0));
                AssertOk(InkStoneNative.inkstone_pixels_fill(eng, new InkColor(1f, 0f, 0f, 1f)));
                AssertOk(InkStoneNative.inkstone_layer_set_opacity(eng, bg.Id, 110f / 255f, recordUndo: 1));

                AssertOk(InkStoneNative.inkstone_layer_set_active(eng, child.Id, editMask: 0));
                float gray = 128f / 255f;
                AssertOk(InkStoneNative.inkstone_pixels_fill(eng, new InkColor(gray, gray, gray, 1f)));
                AssertOk(InkStoneNative.inkstone_layer_set_blend(eng, child.Id, InkBlendMode.Multiply));
                AssertOk(InkStoneNative.inkstone_layer_set_opacity(eng, child.Id, 4f / 255f, recordUndo: 1));

                AssertOk(InkStoneNative.inkstone_layer_set_opacity(eng, group.Id, 0.67f, recordUndo: 1));

                // 1. Merge Group -> ErrUnsupported + Chinese UTF-8 GetLastError + no queued notification
                AssertOk(InkStoneNative.inkstone_layer_set_active(eng, group.Id, editMask: 0));
                ulong revBeforeGroup = GetRevision(eng);
                InkStoneNative.inkstone_clear_error();

                InkStatus mergeGroupStatus = InkStoneNative.inkstone_layer_merge_group(eng);
                string? mergeGroupErr = InkStoneNative.GetLastError();
                var mergeGroupDrained = DrainNotifications(eng);

                Assert.AreEqual(InkStatus.ErrUnsupported, mergeGroupStatus);
                Assert.IsFalse(string.IsNullOrWhiteSpace(mergeGroupErr));
                StringAssert.Contains(mergeGroupErr, ExpectedPassThroughRejectionMessage);
                Assert.AreEqual(0, mergeGroupDrained.Count, "Engine rejects via ErrUnsupported rather than notification queue.");
                Assert.AreEqual(
                    ExpectedPassThroughRejectionMessage,
                    LayerActionNotificationPolicy.SelectErrorNotification(
                        mergeGroupStatus, mergeGroupErr, mergeGroupDrained, "合并组失败"));
                Assert.AreEqual(revBeforeGroup, GetRevision(eng), "Rejected merge_group must not mutate document.");
                Assert.AreEqual(InkLayerKind.Group, ListLayers(eng).Single(l => l.Id == group.Id).Kind);

                // 2. Apply Layer Mask (inkstone_mask_remove(applyToLayer: 1)) -> ErrUnsupported + Chinese error
                AssertOk(InkStoneNative.inkstone_mask_create(eng, InkLayerMaskSource.White));
                AssertOk(InkStoneNative.inkstone_layer_set_active(eng, group.Id, editMask: 1));
                ulong revBeforeMask = GetRevision(eng);
                InkStoneNative.inkstone_clear_error();

                InkStatus applyMaskStatus = InkStoneNative.inkstone_mask_remove(eng, applyToLayer: 1);
                string? applyMaskErr = InkStoneNative.GetLastError();
                var applyMaskDrained = DrainNotifications(eng);

                Assert.AreEqual(InkStatus.ErrUnsupported, applyMaskStatus);
                Assert.IsFalse(string.IsNullOrWhiteSpace(applyMaskErr));
                StringAssert.Contains(applyMaskErr, ExpectedPassThroughRejectionMessage);
                Assert.AreEqual(0, applyMaskDrained.Count);
                Assert.AreEqual(
                    ExpectedPassThroughRejectionMessage,
                    LayerActionNotificationPolicy.SelectErrorNotification(
                        applyMaskStatus, applyMaskErr, applyMaskDrained, "应用图层蒙版失败"));
                Assert.AreEqual(revBeforeMask, GetRevision(eng), "Rejected mask apply must not mutate document.");
                var groupAfterMask = ListLayers(eng).Single(l => l.Id == group.Id);
                Assert.AreEqual(InkLayerKind.Group, groupAfterMask.Kind);
                Assert.AreNotEqual((byte)0, groupAfterMask.HasMask, "Rejected mask apply must keep group mask intact.");

                // Discard mask cleanly so we can test Merge Down against an intermediate layer
                AssertOk(InkStoneNative.inkstone_mask_remove(eng, applyToLayer: 0));

                // 3. Merge Down (PassGroup onto an empty Paint layer sitting above Bg) -> ErrUnsupported + Chinese error
                AssertOk(InkStoneNative.inkstone_layer_set_active(eng, bg.Id, editMask: 0));
                AssertOk(InkStoneNative.inkstone_layer_add(eng, InkLayerKind.Paint, out InkUuid baseLayerId));
                AssertOk(InkStoneNative.inkstone_layer_move(eng, baseLayerId, InkUuid.Zero, 1));
                AssertOk(InkStoneNative.inkstone_layer_set_active(eng, group.Id, editMask: 0));
                ulong revBeforeDown = GetRevision(eng);
                InkStoneNative.inkstone_clear_error();

                InkStatus mergeDownStatus = InkStoneNative.inkstone_layer_merge_down(eng);
                string? mergeDownErr = InkStoneNative.GetLastError();
                var mergeDownDrained = DrainNotifications(eng);

                Assert.AreEqual(InkStatus.ErrUnsupported, mergeDownStatus);
                Assert.IsFalse(string.IsNullOrWhiteSpace(mergeDownErr));
                StringAssert.Contains(mergeDownErr, ExpectedPassThroughRejectionMessage);
                Assert.AreEqual(0, mergeDownDrained.Count);
                Assert.AreEqual(
                    ExpectedPassThroughRejectionMessage,
                    LayerActionNotificationPolicy.SelectErrorNotification(
                        mergeDownStatus, mergeDownErr, mergeDownDrained, "向下合并失败"));
                Assert.AreEqual(revBeforeDown, GetRevision(eng), "Rejected merge_down must not mutate document.");
                Assert.AreEqual(InkLayerKind.Group, ListLayers(eng).Single(l => l.Id == group.Id).Kind);

                // 4. Following the rejection hint ("合并可见图层") succeeds cleanly
                AssertOk(InkStoneNative.inkstone_layer_merge_visible(eng));

                // 5. Normal Ok-path engine notification (merge_group on a Paint layer) yields
                //    a single queued notification and no duplicate error toast.
                InkStoneNative.inkstone_clear_error();
                InkStatus nonGroupStatus = InkStoneNative.inkstone_layer_merge_group(eng);
                var nonGroupDrained = DrainNotifications(eng);
                Assert.AreEqual(InkStatus.Ok, nonGroupStatus);
                Assert.AreEqual(1, nonGroupDrained.Count);
                Assert.AreEqual("请选择要合并的图层组", nonGroupDrained[0]);
                Assert.IsNull(LayerActionNotificationPolicy.SelectErrorNotification(
                    nonGroupStatus, InkStoneNative.GetLastError(), nonGroupDrained, "合并组失败"));
            }
            finally
            {
                InkStoneNative.inkstone_engine_destroy(eng);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static void AssertOk(InkStatus status) =>
        Assert.AreEqual(InkStatus.Ok, status, $"Native call failed: {status} ({InkStoneNative.GetLastError()})");

    private static ulong GetRevision(nint eng)
    {
        AssertOk(InkStoneNative.inkstone_doc_get_info(eng, out var info));
        return info.Revision;
    }

    private static InkLayerDesc[] ListLayers(nint eng)
    {
        AssertOk(InkStoneNative.inkstone_layers_list(eng, null, 0, out nuint count));
        var buffer = new InkLayerDesc[(int)count];
        fixed (InkLayerDesc* ptr = buffer)
        {
            AssertOk(InkStoneNative.inkstone_layers_list(eng, ptr, count, out _));
        }
        return buffer;
    }

    private static List<string> DrainNotifications(nint eng)
    {
        var messages = new List<string>();
        while (InkStoneNative.inkstone_engine_take_notification(eng, out nint ptr) == InkStatus.Ok && ptr != 0)
        {
            string? msg = InkStoneNative.ConsumeOwnedString(ptr);
            if (!string.IsNullOrEmpty(msg))
            {
                messages.Add(msg);
            }
        }
        return messages;
    }

    /// <summary>
    /// Builds a minimal valid 16x16 8-bit RGB PSD containing a bottom Paint layer ("Bg")
    /// and a top Pass-Through group ("PassGroup", lsct blend "pass") with one Multiply child ("Child").
    /// </summary>
    private static byte[] BuildMinimalPassThroughPsd()
    {
        var layerInfo = new List<byte>();
        WriteI16Be(layerInfo, 4);

        // Record 0: Bg (root Paint layer)
        WriteEmptyLayerRecord(layerInfo, "norm", "Bg", additionalBlock: null);

        // Record 1: </Layer group> (section divider type 3)
        var dividerEnd = new List<byte>();
        WriteAscii(dividerEnd, "8BIMlsct");
        WriteU32Be(dividerEnd, 4);
        WriteU32Be(dividerEnd, 3);
        WriteEmptyLayerRecord(layerInfo, "norm", "</Layer group>", dividerEnd);

        // Record 2: Child (Multiply Paint layer inside PassGroup)
        WriteEmptyLayerRecord(layerInfo, "mul ", "Child", additionalBlock: null);

        // Record 3: PassGroup (outer "norm", lsct divider type 1 with blend "pass")
        var dividerStart = new List<byte>();
        WriteAscii(dividerStart, "8BIMlsct");
        WriteU32Be(dividerStart, 12);
        WriteU32Be(dividerStart, 1);
        WriteAscii(dividerStart, "8BIMpass");
        WriteEmptyLayerRecord(layerInfo, "norm", "PassGroup", dividerStart);

        if ((layerInfo.Count & 1) != 0)
        {
            layerInfo.Add(0);
        }

        var lm = new List<byte>();
        WriteU32Be(lm, (uint)layerInfo.Count);
        lm.AddRange(layerInfo);

        var psd = new List<byte>();
        WriteAscii(psd, "8BPS");
        WriteU16Be(psd, 1);               // version
        psd.AddRange(new byte[6]);        // reserved
        WriteU16Be(psd, 3);               // channels (RGB)
        WriteU32Be(psd, 16);              // height
        WriteU32Be(psd, 16);              // width
        WriteU16Be(psd, 8);               // depth
        WriteU16Be(psd, 3);               // RGB color mode
        WriteU32Be(psd, 0);               // color mode data length
        WriteU32Be(psd, 0);               // image resources length
        WriteU32Be(psd, (uint)lm.Count);  // layer & mask info length
        psd.AddRange(lm);
        WriteU16Be(psd, 0);               // composite image compression (raw)
        return psd.ToArray();
    }

    private static void WriteEmptyLayerRecord(List<byte> dst, string blendKey, string name, List<byte>? additionalBlock)
    {
        dst.AddRange(new byte[16]); // top, left, bottom, right = 0
        WriteU16Be(dst, 0);         // channel count = 0
        WriteAscii(dst, "8BIM");
        WriteAscii(dst, blendKey);
        dst.Add(255);               // opacity
        dst.Add(0);                 // clipping
        dst.Add(0);                 // flags
        dst.Add(0);                 // filler

        var extra = new List<byte>();
        WriteU32Be(extra, 0);       // layer mask data len
        WriteU32Be(extra, 0);       // blending ranges len
        WritePascal4Pad(extra, name);
        if (additionalBlock != null)
        {
            extra.AddRange(additionalBlock);
        }

        WriteU32Be(dst, (uint)extra.Count);
        dst.AddRange(extra);
    }

    private static void WritePascal4Pad(List<byte> dst, string text)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        dst.Add((byte)bytes.Length);
        dst.AddRange(bytes);
        int total = 1 + bytes.Length;
        int pad = (4 - (total % 4)) % 4;
        for (int i = 0; i < pad; i++)
        {
            dst.Add(0);
        }
    }

    private static void WriteAscii(List<byte> dst, string s) => dst.AddRange(Encoding.ASCII.GetBytes(s));
    private static void WriteI16Be(List<byte> dst, short v) => WriteU16Be(dst, unchecked((ushort)v));

    private static void WriteU16Be(List<byte> dst, ushort v)
    {
        dst.Add((byte)(v >> 8));
        dst.Add((byte)(v & 0xFF));
    }

    private static void WriteU32Be(List<byte> dst, uint v)
    {
        dst.Add((byte)(v >> 24));
        dst.Add((byte)((v >> 16) & 0xFF));
        dst.Add((byte)((v >> 8) & 0xFF));
        dst.Add((byte)(v & 0xFF));
    }
}
