using System.Linq;
using InkStone.App.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InkStone.Tests;

[TestClass]
public sealed class GpuInfoFormatterTests
{
    [TestMethod]
    public void Parse_ValidD3D12Json_ProducesStructuredReadableFieldsAndPrettyClipboard()
    {
        const string json = """
            {"adapterName":"NVIDIA GeForce RTX 5070 Ti Laptop GPU","vendorId":4318,"deviceId":12120,"dedicatedVideoMemory":12524191744,"sharedSystemMemory":16706361344,"typedUavLoadAdditionalFormats":true,"rgba8TypedUavLoad":true,"rgba16fTypedUavLoad":true,"r16fTypedUavLoad":true,"rgba32fTypedUavLoad":true,"coverageFormat":"R16_FLOAT","usingPingPongFallback":false,"recommendedBudgetBytes":11718885376}
            """;

        GpuInfoPresentation result = GpuInfoFormatter.Parse(json);

        Assert.AreEqual("Direct3D 12", result.SummaryBadge);
        Assert.IsNull(result.FallbackText);
        Assert.AreEqual(8, result.Fields.Count);

        Assert.AreEqual("NVIDIA GeForce RTX 5070 Ti Laptop GPU", result.Fields[0].Value);
        Assert.IsTrue(result.Fields[0].IsEmphasized);

        Assert.AreEqual("0x10DE · 0x2F58", result.Fields[1].Value);
        Assert.IsTrue(result.Fields[1].IsMonospace);

        Assert.AreEqual("11.66 GB", result.Fields[2].Value);
        Assert.AreEqual("15.56 GB", result.Fields[3].Value);
        Assert.AreEqual("10.91 GB", result.Fields[4].Value);
        Assert.AreEqual("R16_FLOAT", result.Fields[5].Value);
        Assert.IsTrue(result.Fields[5].IsMonospace);

        Assert.AreEqual("已支持（RGBA8 / RGBA16F / R16F / RGBA32F）", result.Fields[6].Value);
        Assert.AreEqual("Direct3D 12 原生", result.Fields[7].Value);

        StringAssert.Contains(result.ClipboardText, "NVIDIA GeForce RTX 5070 Ti Laptop GPU");
        StringAssert.Contains(result.ClipboardText, "\"adapterName\"");
    }

    [TestMethod]
    public void Parse_FallbackPathAndUnsupportedTypedUav_ReportsAccurately()
    {
        const string json = """
            {"adapterName":"Microsoft Basic Render Driver","vendorId":5140,"deviceId":140,"dedicatedVideoMemory":0,"sharedSystemMemory":536870912,"typedUavLoadAdditionalFormats":false,"rgba8TypedUavLoad":false,"rgba16fTypedUavLoad":false,"r16fTypedUavLoad":false,"rgba32fTypedUavLoad":false,"coverageFormat":"R16_FLOAT","usingPingPongFallback":true,"recommendedBudgetBytes":268435456}
            """;

        GpuInfoPresentation result = GpuInfoFormatter.Parse(json);

        Assert.AreEqual("D3D12 回退", result.SummaryBadge);
        Assert.AreEqual("0 B", result.Fields.Single(f => f.Label == "专用显存").Value);
        Assert.AreEqual("512 MB", result.Fields.Single(f => f.Label == "共享系统内存").Value);
        Assert.AreEqual("256 MB", result.Fields.Single(f => f.Label == "建议显存预算").Value);
        Assert.AreEqual("不支持", result.Fields.Single(f => f.Label == "Typed UAV").Value);
        Assert.AreEqual("Direct3D 12（Ping-Pong 回退）", result.Fields.Single(f => f.Label == "渲染路径").Value);
    }

    [TestMethod]
    public void Parse_NullEmptyOrPlainText_DegradesGracefullyWithoutThrowing()
    {
        GpuInfoPresentation empty = GpuInfoFormatter.Parse(null);
        Assert.AreEqual("Direct3D 12", empty.FallbackText);
        Assert.AreEqual(0, empty.Fields.Count);

        GpuInfoPresentation plain = GpuInfoFormatter.Parse("Direct3D 12");
        Assert.AreEqual("Direct3D 12", plain.FallbackText);
        Assert.AreEqual(0, plain.Fields.Count);

        GpuInfoPresentation broken = GpuInfoFormatter.Parse("{invalid json");
        Assert.AreEqual("{invalid json", broken.FallbackText);
        Assert.AreEqual("{invalid json", broken.ClipboardText);
    }
}
