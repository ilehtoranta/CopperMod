using CopperMod.Amiga.CopperStart.Graphics;
using CopperMod.Amiga.CopperStart.Graphics.Portable;

namespace CopperMod.Amiga.Tests;

public sealed class NativeGraphicsRastPortBytePublicAbiTests
{
    public static IEnumerable<object[]> PublicAbiCases()
    {
        foreach (var vector in new[] { "GetAPen", "GetBPen", "GetDrMd", "GetOutlinePen", "SetWriteMask" })
        foreach (var relocated in new[] { false, true })
        foreach (var autoInitEntry in new[] { false, true })
        foreach (var scenario in new[] { "ordinary", "zero", "last-byte", "null", "odd", "field-wrap" })
            yield return new object[] { vector, relocated, autoInitEntry, scenario };
    }

    [Theory]
    [MemberData(nameof(PublicAbiCases))]
    public void BytePublicEntriesUseA0AndPreserveCalleeSavedRegisters(
        string vector, bool relocated, bool autoInitEntry, string scenario)
    {
        var spec = GetVector(vector);

        var pointer = scenario switch
        {
            "ordinary" or "zero" => NativeRastPortAbiFixture.RastPort,
            "last-byte" => spec.LastValidPort,
            "null" => 0u,
            "odd" => NativeRastPortAbiFixture.RastPort + 1u,
            "field-wrap" => spec.FirstWrappedPort,
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        var value = scenario == "zero" ? (byte)0 : (byte)0xE1;
        // Give getters a different low byte so returning the input cannot pass.
        var argument = spec.Write ? 0xCAFE_BA00u | value : 0xCAFE_BA42u;
        if (scenario == "last-byte")
            Assert.True((ulong)pointer + (uint)spec.Offset <= uint.MaxValue);
        if (scenario == "field-wrap")
            Assert.True((ulong)pointer + (uint)spec.Offset > uint.MaxValue);
        using var fixture = new NativeRastPortAbiFixture(spec.Key, spec.Lvo, spec.Ordinal, relocated, autoInitEntry);
        fixture.SeedField(pointer, spec.Offset, spec.Write ? (byte)0x5A : value);
        var expected = fixture.CaptureMemory();

        // AppendGetByte guards malformed addresses. The compiled GetOutlinePen
        // and SetWriteMask kernels directly access the backed byte instead.
        var guarded = spec.Key is GraphicsLvo.GetAPen or GraphicsLvo.GetBPen or GraphicsLvo.GetDrMd;
        var fallback = guarded && scenario is ("null" or "odd" or "field-wrap");
        if (spec.Write)
            expected.ExpectByte(pointer, spec.Offset, value);

        uint expectedD0 = fallback ? argument : spec.Write ? uint.MaxValue : value;
        fixture.AssertCall(pointer, argument, expectedD0, expected, fallback);
    }

    private sealed record VectorSpec(GraphicsLvo Key, int Lvo, int Ordinal,
        int Offset, uint LastValidPort, uint FirstWrappedPort, bool Write);

    private static VectorSpec GetVector(string vector) => vector switch
    {
        // Literal public offsets and last aligned field-owning pointers. A
        // complete 100-byte RastPort would wrap here; only this byte is owned.
        "GetAPen" => new(GraphicsLvo.GetAPen, -858, 142, 0x19, 0xFFFF_FFE6, 0xFFFF_FFE8, false),
        "GetBPen" => new(GraphicsLvo.GetBPen, -864, 143, 0x1A, 0xFFFF_FFE4, 0xFFFF_FFE6, false),
        "GetDrMd" => new(GraphicsLvo.GetDrMd, -870, 144, 0x1C, 0xFFFF_FFE2, 0xFFFF_FFE4, false),
        "GetOutlinePen" => new(GraphicsLvo.GetOutlinePen, -876, 145, 0x1B, 0xFFFF_FFE4, 0xFFFF_FFE6, false),
        "SetWriteMask" => new(GraphicsLvo.SetWriteMask, -984, 163, 0x18, 0xFFFF_FFE6, 0xFFFF_FFE8, true),
        _ => throw new ArgumentOutOfRangeException(nameof(vector))
    };
}
