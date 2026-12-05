using System.Runtime.InteropServices;
using InkStone.App.Native;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InkStone.Tests;

[TestClass]
public sealed unsafe class FfiContractTests
{
    [TestMethod]
    public void NativeAbiVersion_MatchesRecoveryImportContract()
    {
        uint actual = InkStoneNative.inkstone_abi_version();
        Assert.AreEqual(5u, actual);
        Assert.AreEqual(InkStoneNative.ExpectedAbiVersion, actual);
    }

    [TestMethod]
    public void StructSizes_MatchRustReprCLayoutOnX64()
    {
        Assert.AreEqual(8, sizeof(nint), "FfiContractTests targets x64 ABI.");

        Assert.AreEqual(16, Marshal.SizeOf<InkUuid>());
        Assert.AreEqual(16, Marshal.SizeOf<InkByteBuffer>());
        Assert.AreEqual(32, Marshal.SizeOf<InkImageBuffer>());
        Assert.AreEqual(8, Marshal.SizeOf<InkPoint>());
        Assert.AreEqual(16, Marshal.SizeOf<InkRect>());
        Assert.AreEqual(24, Marshal.SizeOf<InkAffineTransform>());
        Assert.AreEqual(16, Marshal.SizeOf<InkColor>());
        Assert.AreEqual(12, Marshal.SizeOf<InkHsvColor>());
        Assert.AreEqual(12, Marshal.SizeOf<InkHslColor>());
        Assert.AreEqual(12, Marshal.SizeOf<InkLabColor>());
        Assert.AreEqual(40, Marshal.SizeOf<InkPenSample>());
        Assert.AreEqual(60, Marshal.SizeOf<InkBrushProfile>());
        Assert.AreEqual(100, Marshal.SizeOf<InkBrushSettings>());
        Assert.AreEqual(16, Marshal.SizeOf<InkEraserSettings>());
        Assert.AreEqual(16, Marshal.SizeOf<InkWandOptions>());
        Assert.AreEqual(20, Marshal.SizeOf<InkGradientStop>());
        Assert.AreEqual(48, Marshal.SizeOf<InkViewport>());
        Assert.AreEqual(56, Marshal.SizeOf<InkDocumentInfo>());
        Assert.AreEqual(204, Marshal.SizeOf<InkLayerDesc>());
    }
}
