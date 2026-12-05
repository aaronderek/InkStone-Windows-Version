using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace InkStone.App.Models;

public sealed record GpuInfoField(
    string Label,
    string Value,
    bool IsEmphasized = false,
    bool IsMonospace = false);

public sealed record GpuInfoPresentation(
    string SummaryBadge,
    IReadOnlyList<GpuInfoField> Fields,
    string? FallbackText,
    string ClipboardText);

/// <summary>
/// Parses the native D3D12 GPU diagnostic JSON returned by <c>inkstone_engine_get_gpu_info</c>
/// into structured, human-readable rows for the About dialog while preserving a clean clipboard payload.
/// </summary>
public static class GpuInfoFormatter
{
    private const double KiB = 1024.0;
    private const double MiB = KiB * 1024.0;
    private const double GiB = MiB * 1024.0;

    public static GpuInfoPresentation Parse(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new GpuInfoPresentation(
                SummaryBadge: "Direct3D 12",
                Fields: [],
                FallbackText: "Direct3D 12",
                ClipboardText: "Direct3D 12");
        }

        string trimmed = rawJson.Trim();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return CreateFallback(trimmed);
            }

            JsonElement root = doc.RootElement;
            var fields = new List<GpuInfoField>(8);

            string? adapterName = TryGetString(root, "adapterName");
            if (!string.IsNullOrWhiteSpace(adapterName))
            {
                fields.Add(new GpuInfoField("图形处理器", adapterName.Trim(), IsEmphasized: true));
            }

            uint? vendorId = TryGetUInt32(root, "vendorId");
            uint? deviceId = TryGetUInt32(root, "deviceId");
            if (vendorId.HasValue || deviceId.HasValue)
            {
                string idValue = vendorId.HasValue && deviceId.HasValue
                    ? $"0x{vendorId.Value:X4} · 0x{deviceId.Value:X4}"
                    : vendorId.HasValue
                        ? $"0x{vendorId.Value:X4}"
                        : $"0x{deviceId!.Value:X4}";
                fields.Add(new GpuInfoField("设备标识", idValue, IsMonospace: true));
            }

            if (TryGetUInt64(root, "dedicatedVideoMemory") is { } dedicatedBytes)
            {
                fields.Add(new GpuInfoField("专用显存", FormatByteSize(dedicatedBytes)));
            }

            if (TryGetUInt64(root, "sharedSystemMemory") is { } sharedBytes)
            {
                fields.Add(new GpuInfoField("共享系统内存", FormatByteSize(sharedBytes)));
            }

            if (TryGetUInt64(root, "recommendedBudgetBytes") is { } budgetBytes)
            {
                fields.Add(new GpuInfoField("建议显存预算", FormatByteSize(budgetBytes)));
            }

            string? coverageFormat = TryGetString(root, "coverageFormat");
            if (!string.IsNullOrWhiteSpace(coverageFormat))
            {
                fields.Add(new GpuInfoField("覆盖率格式", coverageFormat.Trim(), IsMonospace: true));
            }

            bool? typedUavAdditional = TryGetBoolean(root, "typedUavLoadAdditionalFormats");
            string? typedUavSummary = BuildTypedUavSummary(root, typedUavAdditional);
            if (typedUavSummary != null)
            {
                fields.Add(new GpuInfoField("Typed UAV", typedUavSummary));
            }

            bool? pingPongFallback = TryGetBoolean(root, "usingPingPongFallback");
            if (pingPongFallback.HasValue)
            {
                fields.Add(new GpuInfoField(
                    "渲染路径",
                    pingPongFallback.Value ? "Direct3D 12（Ping-Pong 回退）" : "Direct3D 12 原生"));
            }

            if (fields.Count == 0)
            {
                return CreateFallback(trimmed);
            }

            string prettyJson = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
            string clipboardText = BuildClipboardText(fields, prettyJson);
            string summaryBadge = pingPongFallback == true ? "D3D12 回退" : "Direct3D 12";

            return new GpuInfoPresentation(
                SummaryBadge: summaryBadge,
                Fields: fields,
                FallbackText: null,
                ClipboardText: clipboardText);
        }
        catch (JsonException)
        {
            return CreateFallback(trimmed);
        }
    }

    public static string FormatByteSize(ulong bytes)
    {
        if (bytes >= (ulong)GiB)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / GiB:0.##} GB");
        }
        if (bytes >= (ulong)MiB)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / MiB:0.#} MB");
        }
        if (bytes >= (ulong)KiB)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / KiB:0.#} KB");
        }
        return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
    }

    private static GpuInfoPresentation CreateFallback(string raw) =>
        new(
            SummaryBadge: "Direct3D 12",
            Fields: [],
            FallbackText: raw,
            ClipboardText: raw);

    private static string? BuildTypedUavSummary(JsonElement root, bool? additionalSupported)
    {
        var formats = new List<string>(4);
        if (TryGetBoolean(root, "rgba8TypedUavLoad") == true) formats.Add("RGBA8");
        if (TryGetBoolean(root, "rgba16fTypedUavLoad") == true) formats.Add("RGBA16F");
        if (TryGetBoolean(root, "r16fTypedUavLoad") == true) formats.Add("R16F");
        if (TryGetBoolean(root, "rgba32fTypedUavLoad") == true) formats.Add("RGBA32F");

        if (additionalSupported == false && formats.Count == 0)
        {
            return "不支持";
        }
        if (formats.Count > 0)
        {
            string prefix = additionalSupported == false ? "部分支持" : "已支持";
            return $"{prefix}（{string.Join(" / ", formats)}）";
        }
        if (additionalSupported == true)
        {
            return "已支持";
        }
        return null;
    }

    private static string BuildClipboardText(IReadOnlyList<GpuInfoField> fields, string prettyJson)
    {
        var sb = new StringBuilder();
        foreach (GpuInfoField field in fields)
        {
            sb.Append(field.Label).Append(": ").AppendLine(field.Value);
        }
        sb.AppendLine();
        sb.Append(prettyJson);
        return sb.ToString();
    }

    private static string? TryGetString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static bool? TryGetBoolean(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement el) &&
        (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False)
            ? el.GetBoolean()
            : null;

    private static uint? TryGetUInt32(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement el) &&
        el.ValueKind == JsonValueKind.Number &&
        el.TryGetUInt32(out uint value)
            ? value
            : null;

    private static ulong? TryGetUInt64(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement el) &&
        el.ValueKind == JsonValueKind.Number &&
        el.TryGetUInt64(out ulong value)
            ? value
            : null;
}
