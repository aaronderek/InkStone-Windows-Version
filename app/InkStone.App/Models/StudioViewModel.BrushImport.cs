using System.Text.Json;
using InkStone.App.Native;

namespace InkStone.App.Models;

internal sealed record BrushImportReport(int Imported, int FailedFiles, int SkippedPresets, string? FirstId, string[] Details);

public sealed partial class StudioViewModel
{
    internal async Task<BrushImportReport> ImportBrushesAsync(string[] paths)
    {
        var report = await Task.Run(() => Session.ImportBrushes(paths));
        if (report.Imported > 0)
        {
            LoadCustomBrushPresets();
            EnsureBrushGroupExpanded(InkBrushPresetGroup.Custom);
            StateSynced?.Invoke();
        }
        return report;
    }
}

public sealed unsafe partial class InkStoneSession
{
    internal BrushImportReport ImportBrushes(string[] paths)
    {
        if (InkStoneNative.inkstone_presets_read_files(JsonSerializer.Serialize(paths), out var batch, out var reportJson) != InkStatus.Ok)
            throw new InvalidDataException(InkStoneNative.GetLastError() ?? "无法读取笔刷文件。");
        try
        {
            var json = InkStoneNative.ConsumeOwnedString(reportJson) ?? throw new InvalidDataException("缺少笔刷导入结果。");
            var report = JsonSerializer.Deserialize<BrushImportReport>(json, JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("无法读取笔刷导入结果。");
            if (report.Imported != 0)
            {
                var status = WithGalleryIndex(() => InkStoneNative.inkstone_presets_commit_import(_library, batch), InkStatus.ErrInvalidState);
                if (status != InkStatus.Ok)
                    throw new IOException(InkStoneNative.GetLastError() ?? "无法将导入结果写入自定义笔刷库。");
            }
            return report;
        }
        finally
        {
            InkStoneNative.inkstone_presets_free_import(batch);
        }
    }
}
