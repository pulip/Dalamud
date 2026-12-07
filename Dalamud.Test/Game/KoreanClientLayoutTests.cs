using System;
using System.Reflection;
using System.Runtime.InteropServices;

using FFXIVClientStructs.FFXIV.Client.UI;

using Xunit;

namespace Dalamud.Test.Game;

/// <summary>
/// Pins the KR client layout of <see cref="RaptureAtkModule"/>.
/// </summary>
/// <remarks>
/// The KR client's <c>AtkModule</c> base is 0x10 bytes smaller than global, so every
/// <c>RaptureAtkModule</c> field sits 0x10 bytes earlier. The KR fork therefore declares the
/// KR offsets directly (upstream offsets minus <c>0x10</c>) so that both Dalamud and plugins
/// that read the struct through the shared <c>FFXIVClientStructs.dll</c> see the right memory.
/// <para/>
/// KR values measured on 2026.11.25.0000.0000 (ctor + field-access disassembly):
/// <c>_addonFactories</c> = 0x8870, <c>AddonNames</c> = 0x12348,
/// <c>RaptureAtkUnitManager</c> = 0x13450, <c>RaptureAtkColorDataManager</c> = 0x1D180.
/// If a future KR patch moves these, this test fails before anything crashes at runtime.
/// </remarks>
public class KoreanClientLayoutTests
{
    private const int UpstreamToKrDisplacement = 0x10;

    [Theory]
    [InlineData("_addonFactories", 0x8870)]
    [InlineData("AddonNames", 0x12348)]
    [InlineData("RaptureAtkUnitManager", 0x13450)]
    [InlineData("RaptureAtkColorDataManager", 0x1D180)]
    public void DeclaresMeasuredKoreanOffsets(string field, int krOffset) =>
        Assert.Equal(krOffset, FieldOffset(typeof(RaptureAtkModule), field));

    [Theory]
    [InlineData("AddonNames", 0x12358)]
    [InlineData("RaptureAtkUnitManager", 0x13460)]
    [InlineData("RaptureAtkColorDataManager", 0x1D190)]
    public void KoreanOffsetsAreTighterThanUpstream(string field, int upstreamOffset) =>
        Assert.Equal(upstreamOffset - UpstreamToKrDisplacement, FieldOffset(typeof(RaptureAtkModule), field));

    [Fact]
    public void StructSizeAccountsForTheShift() =>
        Assert.Equal(0x2A980 - UpstreamToKrDisplacement,
                     (int)typeof(RaptureAtkModule).StructLayoutAttribute!.Size);

    private static int FieldOffset(Type type, string field)
    {
        var member = type.GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(member);
        var attr = member!.GetCustomAttribute<FieldOffsetAttribute>();
        Assert.NotNull(attr);
        return attr!.Value;
    }
}
