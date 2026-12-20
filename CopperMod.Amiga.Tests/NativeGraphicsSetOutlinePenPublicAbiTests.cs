using CopperMod.Amiga.CopperStart.Graphics;
using CopperMod.Amiga.CopperStart.Graphics.Portable;

namespace CopperMod.Amiga.Tests;

public sealed class NativeGraphicsSetOutlinePenPublicAbiTests
{
    public static IEnumerable<object[]> PublicAbiCases()
    {
        foreach (var relocated in new[] { false, true })
        foreach (var autoInitEntry in new[] { false, true })
        foreach (var scenario in new[] { "ordinary", "zero-pen", "old-zero", "old-ff", "already-outlined", "last-prefix", "null", "odd", "prefix-wrap" })
            yield return new object[] { relocated, autoInitEntry, scenario };
    }

    [Theory]
    [MemberData(nameof(PublicAbiCases))]
    public void SetOutlinePenUsesA0AndLowD0AndReturnsTheUnsignedPreviousPen(
        bool relocated, bool autoInitEntry, string scenario)
    {
        var pointer = scenario switch
        {
            "ordinary" or "zero-pen" or "old-zero" or "old-ff" or "already-outlined" => NativeRastPortAbiFixture.RastPort,
            "last-prefix" => 0xFFFF_FFDEu,
            "null" => 0u,
            "odd" => NativeRastPortAbiFixture.RastPort + 1u,
            "prefix-wrap" => 0xFFFF_FFE0u,
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        var oldPen = scenario switch { "old-zero" => (byte)0, "old-ff" => (byte)0xFF, _ => (byte)0x83 };
        var newPen = scenario == "zero-pen" ? (byte)0 : (byte)0xE1;
        var argument = 0xCAFE_BA00u | newPen;
        ushort flags = scenario switch
        {
            "already-outlined" => 0xE6DD,
            "old-ff" => 0x8100,
            "zero-pen" => 0,
            _ => 0xE6D5
        };
        if (scenario == "last-prefix")
            Assert.Equal((ulong)uint.MaxValue, (ulong)pointer + 0x21u);
        if (scenario == "prefix-wrap")
            Assert.True((ulong)pointer + 0x21u > uint.MaxValue);
        using var fixture = new NativeRastPortAbiFixture(GraphicsLvo.SetOutlinePen, -978, 162, relocated, autoInitEntry);
        fixture.SeedField(pointer, 0x1B, oldPen);
        fixture.SeedField(pointer, 0x20, (byte)(flags >> 8));
        fixture.SeedField(pointer, 0x21, (byte)flags);
        var expected = fixture.CaptureMemory();

        // The native setter accesses two bytes, even when the low Flags byte
        // wraps into low memory. All other bits, including NO_PENS, must survive.
        expected.ExpectByte(pointer, 0x1B, newPen);
        expected.ExpectByte(pointer, 0x21, (byte)(flags | 0x08));
        fixture.AssertCall(pointer, argument, oldPen, expected);
    }
}
