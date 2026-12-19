using System.Buffers.Binary;
using CopperMod.Amiga.CopperStart.Graphics;
using CopperMod.Amiga.CopperStart.Graphics.Portable;

namespace CopperMod.Amiga.Tests;

public sealed class NativeGraphicsFontTests
{
    private const uint Port = 0xD10000, Font = 0xD10100, Text = 0xD10200;
    private const uint Locations = 0xD10300, Spaces = 0xD10400, Kerns = 0xD10500;
    private const uint Constraint = 0xD10600, Output = 0xD10710;
    private const ushort Height = 9, Baseline = 6;
    private static readonly Lazy<NativeImage> Image = new(() =>
    {
        var code = NativeGraphicsRasterBodies.BuildCode(out var entries, out var fallback);
        return new NativeImage(code, entries, fallback);
    });
    private static readonly Lazy<NativeGraphicsLibraryHunkImage> Hunk = new(() =>
        NativeGraphicsLibraryHunkBuilder.Build(Image.Value.Code, Image.Value.Entries, Image.Value.Fallback));

    private sealed record NativeImage(byte[] Code, IReadOnlyDictionary<GraphicsLvo, int> Entries, int Fallback);
    private sealed class Fixture : IDisposable
    {
        private const uint FixedCodeAddress = 0x0040_0000;
        private const uint FixedGraphicsBase = 0x0070_0000;
        private const uint FixedResidentAddress = 0x0072_0000;
        private const uint HunkSegmentAddress = 0x0080_0000;
        private const uint HunkResidentAddress = 0x00A8_0000;
        private const uint CallerAddress = 0x00B8_0000;
        private const uint StackAddress = 0x00C7_0000;
        internal const uint StackPointer = StackAddress + 0x300;
        private static readonly uint[] DataCanaries =
        {
            0xD2D2_0202, 0xD3D3_0303, 0xD4D4_0404,
            0xD5D5_0505, 0xD6D6_0606, 0xD7D7_0707
        };
        private static readonly uint[] AddressCanaries =
        {
            0xA2A2_0202, 0xA3A3_0303, 0xA4A4_0404, 0xA5A5_0505
        };
        internal AmigaBus Bus { get; } = new();
        private readonly IM68kCore _cpu;
        private readonly bool _autoInitEntry;
        private readonly GraphicsLvo _vector;
        private readonly uint _nativeCodeAddress;
        private readonly uint _entry;
        private readonly uint _vectorSlot;
        private readonly uint _functionEntry;
        private readonly uint _residentAddress;
        private readonly int _residentByteCount;

        internal Fixture(bool relocated, bool autoInitEntry, GraphicsLvo vector, int lvo)
        {
            Assert.Equal(lvo, (int)vector);
            _autoInitEntry = autoInitEntry;
            _vector = vector;
            var ordinal = (uint)(-lvo / 6 - 1);
            if (relocated)
            {
                var residentByteCount = 0;
                var addresses = new Queue<uint>(new[] { HunkSegmentAddress, HunkResidentAddress });
                var loader = new AmigaHunkProgramLoader(Bus, size =>
                {
                    var address = addresses.Dequeue();
                    var limit = address == HunkSegmentAddress ? HunkResidentAddress : CallerAddress;
                    Assert.True((ulong)address + (uint)size <= limit, "HUNK fixture segments overlap.");
                    Bus.MapWritableMemory(address, new byte[size]);
                    if (address == HunkResidentAddress) residentByteCount = size;
                    return address;
                });
                var program = loader.Load(Hunk.Value.Bytes);
                Assert.Empty(addresses);
                Assert.True(residentByteCount > 0);
                GraphicsBase = program.SegmentBases[0] + (uint)Hunk.Value.VectorOffset;
                _nativeCodeAddress = program.SegmentBases[0] + (uint)Hunk.Value.NativeCodeOffset;
                _residentAddress = program.SegmentBases[1];
                _residentByteCount = residentByteCount;
            }
            else
            {
                var entries = Image.Value.Entries.ToDictionary(item => item.Key,
                    item => FixedCodeAddress + (uint)item.Value);
                var fallback = FixedCodeAddress + (uint)Image.Value.Fallback;
                var library = NativeGraphicsLibraryImageBuilder.Build(
                    FixedGraphicsBase, FixedResidentAddress, fallback, entries, fallback);
                Assert.True((ulong)FixedCodeAddress + (uint)Image.Value.Code.Length <= library.VectorBase);
                Bus.MapWritableMemory(FixedCodeAddress, Image.Value.Code);
                Bus.MapWritableMemory(library.VectorBase, library.VectorBytes);
                Bus.MapWritableMemory(library.LibraryBase, library.PositiveBytes);
                Bus.MapWritableMemory(library.ResidentAddress, library.ResidentBytes);
                GraphicsBase = library.LibraryBase;
                _nativeCodeAddress = FixedCodeAddress;
                _residentAddress = library.ResidentAddress;
                _residentByteCount = library.ResidentBytes.Length;
            }

            _entry = _nativeCodeAddress + (uint)Image.Value.Entries[vector];
            _vectorSlot = checked((uint)((long)GraphicsBase + lvo));
            Assert.Equal((ushort)0x4EF9, Bus.ReadWord(_vectorSlot));
            Assert.Equal(_entry, Bus.ReadLong(_vectorSlot + 2));
            Assert.Equal((ushort)0x4AFC, Bus.ReadWord(_residentAddress));
            var functionArray = Bus.ReadLong(Bus.ReadLong(_residentAddress + 0x16) + 4);
            _functionEntry = Bus.ReadLong(functionArray + ordinal * 4u);
            Assert.Equal(_entry, _functionEntry);

            Bus.MapWritableMemory(Port, new byte[0x700]);
            Bus.MapWritableMemory(Output - 0x10, Enumerable.Repeat((byte)0xCC, 48).ToArray());
            Bus.MapWritableMemory(StackAddress, Enumerable.Repeat((byte)0x5A, 0x600).ToArray());
            Bus.MapWritableMemory(CallerAddress, Enumerable.Repeat((byte)0x91, 8).ToArray());
            ReturnAddress = CallerAddress + (autoInitEntry ? 2u : 4u);
            if (autoInitEntry)
                Bus.WriteWord(CallerAddress, 0x4E94); // JSR(A4), preserving public A0/A1.
            else
            {
                Bus.WriteWord(CallerAddress, 0x4EAE); // Real negative-vector JSR d16(A6).
                Bus.WriteWord(CallerAddress + 2, unchecked((ushort)lvo));
            }
            Bus.WriteWord(ReturnAddress, 0x4E71);
            _cpu = AmigaM68kCoreFactory.Default.Create(M68kBackendKind.AccurateM68000, Bus);
        }

        private uint GraphicsBase { get; }
        private uint ReturnAddress { get; }

        private byte[] Read(uint address, int size) =>
            Enumerable.Range(0, size).Select(i => Bus.ReadByte(address + (uint)i)).ToArray();

        internal uint Call(uint a0, uint a1, byte[] output, uint count = 0xCAFE_BABE,
            int direction = 1, uint width = 64, uint height = Height, uint constraint = 0,
            uint enable = 0, byte? expectedStyle = null)
        {
            var inputs = Read(Port, 0x700);
            if (expectedStyle.HasValue) inputs[56] = expectedStyle.Value;
            var expected = Read(Output - 16, 48);
            output.CopyTo(expected, 16);
            var library = GraphicsBase - (uint)NativeGraphicsLibraryImageBuilder.VectorTableSize;
            var image = Read(library, NativeGraphicsLibraryImageBuilder.VectorTableSize +
                NativeGraphicsLibraryImageBuilder.PositiveImageSize);
            var resident = Read(_residentAddress, _residentByteCount);
            var caller = Read(CallerAddress, 8);
            var guard = Read(StackAddress, 0x200);
            _cpu.Reset(CallerAddress, StackPointer);
            var state = _cpu.State;
            for (int i = 2; i < 8; i++) state.D[i] = DataCanaries[i - 2];
            for (int i = 2; i < 6; i++) state.A[i] = AddressCanaries[i - 2];
            state.A[0] = a0;
            state.A[1] = a1;
            state.A[6] = GraphicsBase;
            if (_autoInitEntry) state.A[4] = _functionEntry;
            state.D[0] = count;
            state.D[1] = enable;
            if (_vector == GraphicsLvo.TextFit)
            {
                state.A[2] = Output;
                state.A[3] = constraint;
                state.D[1] = unchecked((uint)direction);
                state.D[2] = width;
                state.D[3] = height;
            }
            // D0/D1 and A0/A1 are scratch. AskFont and FontExtent return through memory.
            var data = state.D.Skip(2).ToArray();
            var addresses = state.A.Skip(2).ToArray();
            _cpu.ExecuteInstruction();
            Assert.Equal(_autoInitEntry ? _entry : _vectorSlot, state.ProgramCounter);
            Assert.Equal(ReturnAddress, Bus.ReadLong(StackPointer - 4));
            if (!_autoInitEntry) _cpu.ExecuteInstruction();
            Assert.Equal(_entry, state.ProgramCounter);
            var querySlot = checked((uint)((long)GraphicsBase + (int)GraphicsLvo.AskSoftStyle));
            int queries = 0;
            for (int i = 0; i < 10000 && state.ProgramCounter != ReturnAddress; i++)
            {
                if (_vector == GraphicsLvo.SetSoftStyle && state.ProgramCounter == querySlot)
                {
                    Assert.Equal(a1, state.A[1]);
                    Assert.Equal(enable, state.D[1]);
                    _cpu.ExecuteInstruction();
                    Assert.Equal(_nativeCodeAddress + (uint)Image.Value.Entries[GraphicsLvo.AskSoftStyle],
                        state.ProgramCounter);
                    queries++;
                }
                Assert.InRange(state.ProgramCounter, _nativeCodeAddress,
                    _nativeCodeAddress + (uint)Image.Value.Code.Length - 1);
                Assert.NotEqual(_nativeCodeAddress + (uint)Image.Value.Fallback, state.ProgramCounter);
                _cpu.ExecuteInstruction();
            }
            Assert.Equal(ReturnAddress, state.ProgramCounter);
            if (_vector == GraphicsLvo.SetSoftStyle)
                Assert.Equal(Bus.ReadLong((a1 + 52) & 0x00FF_FFFF) == 0 ? 0 : 1, queries);
            Assert.Equal(StackPointer, state.A[7]);
            Assert.Equal(data, state.D.Skip(2));
            Assert.Equal(addresses, state.A.Skip(2));
            Assert.Equal(expected, Read(Output - 16, 48));
            Assert.Equal(inputs, Read(Port, 0x700));
            Assert.Equal(image, Read(library, image.Length));
            Assert.Equal(resident, Read(_residentAddress, _residentByteCount));
            Assert.Equal(caller, Read(CallerAddress, 8));
            Assert.Equal(guard, Read(StackAddress, guard.Length));
            Assert.All(Read(StackPointer, 0x300), b => Assert.Equal((byte)0x5A, b));
            return state.D[0];
        }

        public void Dispose() => _cpu.Dispose();
    }

    private static byte[] Words(params int[] values)
    {
        var bytes = new byte[values.Length * 2];
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i * 2), unchecked((ushort)values[i]));
        return bytes;
    }

    public static IEnumerable<object[]> Routes()
    {
        foreach (bool relocated in new[] { false, true })
        foreach (bool autoInit in new[] { false, true })
            yield return new object[] { relocated, autoInit };
    }

    public static IEnumerable<object[]> AttributeCases()
    {
        foreach (var route in Routes())
        foreach (int height in new[] { 1, 9, 0x3456 })
        foreach (int style in new[] { 0, 3, 0x5A })
        foreach (int flags in new[] { 0, 0x20, 0xA5 })
            yield return new object[] { route[0], route[1], height, style, flags };
    }

    [Theory, MemberData(nameof(AttributeCases))]
    public void AskFontCopiesIntrinsicAttributes(bool relocated, bool autoInit, int height, int style, int flags)
    {
        using var fixture = new Fixture(relocated, autoInit, GraphicsLvo.AskFont, -474);
        var bus = fixture.Bus;
        bus.WriteLong(Port + 52, Font);
        bus.WriteByte(Port + 56, 7, 0); // Algorithmic style is not intrinsic.
        bus.WriteLong(Font + 10, Text);
        bus.WriteWord(Font + 20, (ushort)height);
        bus.WriteByte(Font + 22, (byte)style, 0);
        bus.WriteByte(Font + 23, (byte)flags, 0);
        fixture.Call(Output, Port, Words((int)(Text >> 16), (int)Text, height, style << 8 | flags));
    }

    private static void SeedFont(AmigaBus bus, bool proportional, bool reverse)
    {
        byte flags = (byte)((proportional ? 32 : 0) | (reverse ? 4 : 0));
        bus.WriteLong(Port + 52, Font);
        bus.WriteByte(Port + 57, flags, 0);
        bus.WriteWord(Port + 58, Height);
        bus.WriteWord(Port + 60, 7);
        bus.WriteWord(Port + 62, Baseline);
        bus.WriteWord(Font + 20, Height);
        bus.WriteByte(Font + 23, flags, 0);
        bus.WriteWord(Font + 24, 7);
        bus.WriteWord(Font + 26, Baseline);
        bus.WriteByte(Font + 32, 65, 0);
        bus.WriteByte(Font + 33, 66, 0);
        bus.WriteLong(Font + 40, Locations);
        bus.WriteLong(Locations, 5);
        bus.WriteLong(Locations + 4, 5 << 16 | 6);
        bus.WriteLong(Locations + 8, 11 << 16 | 24); // Default glyph outside A..B.
        if (!proportional) return;
        bus.WriteLong(Font + 44, Spaces);
        bus.WriteLong(Font + 48, Kerns);
        bus.WriteWord(Spaces, reverse ? unchecked((ushort)-7) : (ushort)7);
        bus.WriteWord(Spaces + 2, 9);
        bus.WriteWord(Spaces + 4, 24);
    }

    // The font APIs require valid caller-owned structures. Keep the 24-bit
    // bus alias visible to the guest while checking the actual backing bytes.
    [Theory, MemberData(nameof(Routes))]
    public void FontCallsAcceptAliasedGuestAddresses(bool relocated, bool autoInit)
    {
        const uint alias = 0xFF00_0000;
        using var ask = new Fixture(relocated, autoInit, GraphicsLvo.AskFont, -474);
        SeedFont(ask.Bus, false, false);
        ask.Bus.WriteLong(Port + 52, Font | alias);
        ask.Bus.WriteLong(Font + 10, Text | alias);
        ask.Call(Output | alias, Port | alias, Words(0xFFD1, 0x0200, Height, 0));

        using var extent = new Fixture(relocated, autoInit, GraphicsLvo.FontExtent, -762);
        SeedFont(extent.Bus, false, false);
        extent.Call(Font | alias, Output | alias, Words(7, Height, 0, -6, 5, 2));
    }

    [Theory, MemberData(nameof(Routes))]
    public void TextFitScansUnequalGlyphsInBothDirections(bool relocated, bool autoInit)
    {
        foreach (var direction in new[] { 1, -1 })
        {
            using var fixture = new Fixture(relocated, autoInit, GraphicsLvo.TextFit, -696);
            SeedFont(fixture.Bus, true, false);
            fixture.Bus.WriteByte(Text, 65, 0);
            fixture.Bus.WriteByte(Text + 1, 66, 0);
            // The first glyph advances by 7 or 9. Both together exceed 10.
            int advance = direction == 1 ? 7 : 9;
            var expected = Words(advance, Height, 0, -6, advance - 1, 2);
            Assert.Equal(1u, fixture.Call(direction == 1 ? Text : Text + 1, Port,
                expected, 2, direction, 10));
        }
    }

    public static IEnumerable<object[]> ExtentCases()
    {
        foreach (var route in Routes())
        foreach (int mode in new[] { 0, 1, 2 })
        foreach (int kern in new[] { -2, 0, 1 })
        foreach (int baseline in new[] { 0, 6, 8 })
            yield return new object[] { route[0], route[1], mode, kern, baseline };
    }

    [Theory, MemberData(nameof(ExtentCases))]
    public void FontExtentSeparatesInkAndAdvance(bool relocated, bool autoInit, int mode, int kern, int baseline)
    {
        using var fixture = new Fixture(relocated, autoInit, GraphicsLvo.FontExtent, -762);
        var bus = fixture.Bus;
        SeedFont(bus, mode != 0, mode == 2);
        bus.WriteWord(Font + 26, (ushort)baseline);
        if (mode == 0)
            bus.WriteWord(Font + 24, (ushort)(7 + kern));
        else
            bus.WriteWord(Kerns, unchecked((ushort)kern));
        int width = mode switch { 0 => 7 + kern, 1 => 9, _ => -7 + kern };
        int left = mode == 0 ? 0 : Math.Min(0, kern);
        fixture.Call(Font, Output, Words(width, Height, left, -baseline, 5, Height - baseline - 1));
    }

    public static IEnumerable<object[]> FitCases()
    {
        foreach (var route in Routes())
        foreach (int mode in new[] { 0, 1, 2 })
        foreach (var sample in new (int Count, int Width, int Height, int Limit, int Fits)[]
        {
            (0, 64, 9, 0, 0), (1, 64, 8, 0, 0), (1, 6, 9, 0, 0),
            // Prepending a proportional glyph requires the shifted right edge
            // to be strictly inside the bitmap (CopperStart TextFit, backwards path).
            (1, 7, 9, 0, mode == 2 ? 0 : 1), (1, 8, 9, 0, 1),
            (2, 13, 9, 0, 1), (2, 15, 9, 0, 2),
            (3, 20, 9, 0, 2), (3, 64, 9, 0, 3), (3, 64, 9, 7, 1),
            (3, 64, 9, 14, 2), (3, 64, 9, 21, 3)
        })
            yield return new object[] { route[0], route[1], mode, sample.Count, sample.Width,
                sample.Height, sample.Limit, sample.Fits };
    }

    [Theory, MemberData(nameof(FitCases))]
    public void TextFitHonorsCountBitmapAndExtent(bool relocated, bool autoInit, int mode,
        int count, int width, int height, int limit, int fits)
    {
        using var fixture = new Fixture(relocated, autoInit, GraphicsLvo.TextFit, -696);
        var bus = fixture.Bus;
        SeedFont(bus, mode != 0, false);
        for (uint i = 0; i < 3; i++) bus.WriteByte(Text + i, 65, 0);
        bus.WriteWord(Constraint, (ushort)limit);
        bus.WriteWord(Constraint + 6, unchecked((ushort)-6));
        bus.WriteWord(Constraint + 8, 64);
        bus.WriteWord(Constraint + 10, 2);
        var expected = count == 0 || height < Height
            ? Words(0, 0, 0, 0, -1, -1)
            : Words(7 * fits, Height, 0, -6, 7 * fits - 1, 2);
        uint result = fixture.Call(mode == 2 ? Text + 2 : Text, Port, expected,
            (uint)count, mode == 2 ? -1 : 1, (uint)width, (uint)height, limit == 0 ? 0 : Constraint);
        Assert.Equal((uint)fits, result);
    }

    // V40 reference cases from CopperStart NativeTextStyleInstructionTests.
    // AskSoftStyle uses bits 8..15 of D1 for underline eligibility.
    [Theory, MemberData(nameof(Routes))]
    public void SoftStyleAcceptsLastFontAndRastPortSlots(bool relocated, bool autoInit)
    {
        const uint physical = 0x00FF_FFC6;
        foreach (bool lastFont in new[] { false, true })
        foreach (bool set in new[] { false, true })
        {
            using var fixture = new Fixture(relocated, autoInit,
                set ? GraphicsLvo.SetSoftStyle : GraphicsLvo.AskSoftStyle, set ? -90 : -84);
            var bus = fixture.Bus;
            bus.MapWritableMemory(physical, new byte[58]);
            uint port = lastFont ? Port : physical;
            uint font = lastFont ? physical + 6 : Font;
            bus.WriteLong(port + 52, font | 0xFF00_0000);
            bus.WriteByte(port + 56, 0x22, 0);
            bus.WriteWord(font + 20, 8);
            bus.WriteByte(font + 22, 5, 0);
            bus.WriteWord(font + 26, 6);
            byte algorithm = set ? (byte)0x2A : (byte)0x22;
            uint result = fixture.Call(Text, port | 0xFF00_0000, [], 0xCAFE000B,
                enable: 0xD00D000F, expectedStyle: lastFont ? algorithm : null);
            Assert.Equal(set ? 0x2Fu : 0xFFFF_FFFAu, result);
            Assert.Equal(algorithm, bus.ReadByte(port + 56));
            Assert.Equal((byte)0, bus.ReadByte(port + 57));
            Assert.Equal(font | 0xFF00_0000, bus.ReadLong(port + 52));
        }
    }

    public static IEnumerable<object[]> StyleCases()
    {
        (byte Intrinsic, ushort Height, ushort Baseline, byte Old, uint Style, uint Enable,
            uint Ask, uint Result, byte Algorithm, bool NoFont)[] cases =
        [
            (0, 8, 6, 0, 0, 7, 0xFFFFFFFF, 0, 0, false),
            (0, 8, 6, 0, 7, 7, 0xFFFFFFFF, 7, 7, false),
            (0, 8, 6, 7, 0, 2, 0xFFFFFFFF, 5, 5, false),
            (2, 8, 6, 0, 7, 7, 0xFFFFFFFD, 7, 5, false),
            (1, 8, 6, 0, 7, 7, 0xFFFFFFFE, 7, 6, false),
            (4, 8, 6, 1, 2, 2, 0xFFFFFFFB, 7, 3, false),
            (7, 8, 6, 0, 7, 7, 0xFFFFFFF8, 7, 0, false),
            (0, 1, 0, 0, 7, 7, 0xFFFFFFFE, 6, 6, false),
            (0, 8, 7, 0, 7, 7, 0xFFFFFFFF, 7, 7, false),
            (0, 8, 6, 4, 1, 1, 0xFFFFFFFF, 5, 5, false),
            (0, 8, 6, 7, 0, 0, 0xFFFFFFFF, 7, 7, false),
            (0, 8, 6, 1, 0, 7, 0xFFFFFFFF, 0, 0, false),
            (2, 8, 6, 0, 0, 7, 0xFFFFFFFD, 2, 0, false),
            (3, 8, 6, 4, 7, 7, 0xFFFFFFFC, 7, 4, false),
            (0, 8, 6, 2, 1, 0xFFFFFFFF, 0xFFFFFFFF, 1, 1, false),
            (0, 1, 0, 0, 1, 0xFFFFFFFF, 0xFFFFFFFF, 1, 1, false),
            (0, 8, 6, 7, 0, 7, 0, 0, 7, true),
            (0, 8, 6, 0, 7, 0x100, 0xFFFFFFFE, 0, 0, false),
            (0xE7, 8, 6, 0x81, 0xCAFE0018, 0xFFFFFFFF, 0xFFFFFF18, 0xFF, 0x99, false),
            (2, 8, 6, 0xA5, 0xCAFE0058, 0xD00D003C, 0xFFFFFFFD, 0x9B, 0x99, false),
        ];
        foreach (var route in Routes())
        foreach (var c in cases)
        foreach (bool set in new[] { false, true })
            yield return new object[] { route[0], route[1], set, c.Intrinsic, c.Height, c.Baseline,
                c.Old, c.Style, c.Enable, set ? c.Result : c.Ask, set ? c.Algorithm : c.Old, c.NoFont };
    }

    [Theory, MemberData(nameof(StyleCases))]
    public void SoftStyleUsesLiveFontAndEnableMask(bool relocated, bool autoInit, bool set,
        byte intrinsic, ushort height, ushort baseline, byte old, uint style, uint enable,
        uint expected, byte algorithm, bool noFont)
    {
        using var fixture = new Fixture(relocated, autoInit,
            set ? GraphicsLvo.SetSoftStyle : GraphicsLvo.AskSoftStyle, set ? -90 : -84);
        var bus = fixture.Bus;
        if (!noFont) SeedFont(bus, false, false);
        bus.WriteWord(Font + 20, height);
        bus.WriteWord(Font + 26, baseline);
        bus.WriteByte(Font + 22, intrinsic, 0);
        bus.WriteByte(Port + 56, old, 0);
        Assert.Equal(expected, fixture.Call(Text, Port, [], style, enable: enable, expectedStyle: algorithm));
    }
}
