using Copper68k;
using System.Collections.Generic;
using CopperMod.Amiga;
using CopperMod.Amiga.Bus;
using CopperMod.Amiga.CopperStart;
using CopperMod.Amiga.CopperStart.Graphics;
using CopperMod.Amiga.CopperStart.Graphics.Portable;

namespace CopperMod.Amiga.Tests;

public sealed partial class GraphicsLibraryPortableScaffoldTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void NativeGraphicsRpAttrsRebuildMintermsForEachSetter(int mode)
    {
        using var guest = new RasterGuest();
        var bus = guest.Bus;
        const uint port = RasterGuest.Port, tags = port + 256;
        // A cached utility.library uses NextTagItem rather than Exec.OpenLibrary.
        // For this single-item list advance the cursor by eight and return NULL at TAG_DONE.
        const uint utility = 0x710000;
        bus.WriteLong(guest.Graphics + 0x1A0, utility);
        bus.MapWritableMemory(utility - 48, new byte[]
        {
            0x22, 0x50, 0x20, 0x09, // movea.l (a0),a1; move.l a1,d0
            0x4A, 0x91, 0x67, 0x04, // tst.l (a1); beq.s done
            0x50, 0x90, 0x4E, 0x75, // addq.l #8,(a0); rts
            0x70, 0x00, 0x4E, 0x75  // done: moveq #0,d0; rts
        });
        foreach (uint attr in new uint[] { 2, 3, 4 })
        {
            bus.WriteByte(port + 25, (byte)(attr == 2 ? 0 : 0xBE), 0);
            bus.WriteByte(port + 26, (byte)(attr == 3 ? 0 : 0x5A), 0);
            bus.WriteByte(port + 28, (byte)(attr == 4 ? mode ^ 1 : mode), 0);
            bus.WriteWord(port + 32, 0xC123);
            bus.WriteByte(port + 30, 0, 0);
            for (uint i = 0; i < 8; i++) bus.WriteByte(port + 40 + i, 0x55, 0);
            bus.WriteLong(tags, 0x80000000 + attr);
            bus.WriteLong(tags + 4, attr == 2 ? 0xBEu : attr == 3 ? 0x5Au : (uint)mode);
            guest.Call(GraphicsLvo.SetRPAttrsA, tags);
            Assert.Equal((byte)15, bus.ReadByte(port + 30));
            Assert.Equal((ushort)0x8123, bus.ReadWord(port + 32));
            for (int plane = 0; plane < 8; plane++)
            {
                int fg = ((0xBE >> plane) & 1) * 3;
                int bg = (mode & 1) == 0 ? 2 : ((0x5A >> plane) & 1) * 3;
                int selector = (mode & 4) == 0 ? (fg << 2) | bg : (bg << 2) | fg;
                int expected = mode switch
                {
                    2 => 0x6A, 6 => 0x9A, 3 or 7 => 0x5A,
                    _ => (selector << 4) | 0x0A
                };
                Assert.Equal((byte)expected, bus.ReadByte(port + 40 + (uint)plane));
            }
        }
    }

    private sealed class RasterGuest : IDisposable
    {
        internal const uint Port = 0xD00000, Exec = 0x700000;
        private const uint Stack = 0xC08000, Return = 0xF00000;
        internal readonly AmigaBus Bus = new();
        internal readonly uint Graphics;
        internal readonly List<int> Calls = new();
        private readonly IM68kCore cpu;
        private GraphicsServices? clipProvider;

        internal void PreserveExtendedRegisters(GraphicsLvo vector)
        {
            // The extended ClipBlit and Text bodies borrow nonvolatile registers.
            // Keep them intact at the public call boundary, including the live
            // GfxBase needed by ReadPixelLine8 for its subsequent WaitBlit.
            uint slot = (uint)(Graphics + (int)vector);
            const uint wrapper = 0x720000;
            Assert.Equal((ushort)0x4EF9, Bus.ReadWord(slot));
            Bus.MapWritableMemory(wrapper, new byte[]
            {
                0x48, 0xE7, 0x3F, 0x3E, // movem.l d2-d7/a2-a6,-(sp)
                0x4E, 0xB9, 0, 0, 0, 0, // jsr original entry
                0x4C, 0xDF, 0x7C, 0xFC, // movem.l (sp)+,d2-d7/a2-a6
                0x4E, 0x75
            });
            Bus.WriteLong(wrapper + 6, Bus.ReadLong(slot + 2));
            Bus.WriteLong(slot + 2, wrapper);
        }

        internal void UsePortableClipBlit()
        {
            // The extended native copy bridge only handles aligned origin rows.
            // Route the nested ClipBlit vector through CopperMod's graphics service.
            clipProvider = CreateHostGraphicsServices(new HostGuestMemory(Bus));
            Bus.WriteWord(Graphics - 552, 0x4E75);
        }

        internal RasterGuest(bool standalone = false)
        {
            var code = standalone
                ? NativeGraphicsRasterBodies.BuildStandaloneCode(out var entries, out var fallback, out _)
                : NativeGraphicsRasterBodies.BuildCode(out entries, out fallback);
            var hunk = NativeGraphicsLibraryHunkBuilder.Build(code, entries, fallback);
            uint next = 0x800000;
            var loader = new AmigaHunkProgramLoader(Bus, size =>
            {
                uint address = next;
                next += (uint)size + 256;
                Bus.MapWritableMemory(address, new byte[size]);
                return address;
            });
            Graphics = loader.Load(hunk.Bytes).SegmentBases[0] + (uint)hunk.VectorOffset;
            Bus.MapWritableMemory(Port, new byte[0x2000]);
            Bus.MapWritableMemory(Stack - 0x4000, new byte[0x4100]);
            Bus.MapWritableMemory(0, new byte[8]);
            Bus.WriteLong(4, Exec);
            // Model early boot without utility.library. OpenLibrary returns NULL
            // and the native graphics code walks the guest TagItems itself.
            Bus.MapWritableMemory(Exec - 552, new byte[4]);
            Bus.WriteWord(Exec - 552, 0x7000);
            Bus.WriteWord(Exec - 550, 0x4E75);
            cpu = AmigaM68kCoreFactory.Default.Create(M68kBackendKind.AccurateM68000, Bus);
        }

        internal uint Call(GraphicsLvo vector, uint tags = 0, int x = 0, int y = 0, int rx = 0, int ry = 0,
            uint? a0 = null, uint? a1 = null, uint a2 = 0, uint d4 = 0)
        {
            Calls.Clear();
            Bus.WriteLong(Stack, Return);
            cpu.Reset((uint)(Graphics + (int)vector), Stack);
            var state = cpu.State;
            bool attributes = vector is GraphicsLvo.GetRPAttrsA or GraphicsLvo.SetRPAttrsA;
            state.A[0] = a0 ?? (attributes ? Port : 0);
            state.A[1] = a1 ?? (attributes ? tags : Port);
            state.A[2] = a2;
            state.D[4] = d4;
            state.A[6] = Graphics;
            state.D[0] = unchecked((uint)x);
            state.D[1] = unchecked((uint)y);
            state.D[2] = (uint)rx;
            state.D[3] = (uint)ry;
            var saved = state.D.Skip(2).ToArray();
            var addresses = state.A.Skip(2).ToArray();
            int opens = 0;
            for (int i = 0; i < 500_000 && state.ProgramCounter != Return; i++)
            {
                uint pc = state.ProgramCounter;
                if (pc == Graphics - 552 && clipProvider != null)
                {
                    Assert.Equal(Graphics, state.A[6]);
                    Assert.Equal(0xC0, (byte)state.D[6]);
                    clipProvider.Invoke(state, (int)GraphicsLvo.ClipBlit);
                }
                if (pc == Exec - 684 || pc == Exec - 690 || pc == Exec - 624)
                {
                    Assert.Equal(Exec, state.A[6]);
                    Calls.Add((int)pc - (int)Exec);
                    if (pc == Exec - 624) Assert.Equal(16u, state.D[0]);
                }
                if (pc == Exec - 552)
                {
                    Assert.Equal(Exec, state.A[6]);
                    Assert.Equal(0u, state.D[0]);
                    Assert.Equal("utility.library\0"u8.ToArray(),
                        Enumerable.Range(0, 16).Select(n => Bus.ReadByte(state.A[1] + (uint)n)));
                    opens++;
                }
                if (pc < Graphics && pc >= Graphics - NativeGraphicsLibraryImageBuilder.VectorTableSize)
                    Calls.Add((int)pc - (int)Graphics);
                cpu.ExecuteInstruction();
            }
            Assert.Equal(Return, state.ProgramCounter);
            Assert.Equal(attributes && Bus.ReadLong(Graphics + 0x1A0) == 0 ? 1 : 0, opens);
            addresses[^1] += 4;
            Assert.Equal(addresses, state.A.Skip(2));
            Assert.Equal(saved, state.D.Skip(2));
            return state.D[0];
        }

        public void Dispose()
        {
            clipProvider?.Dispose();
            cpu.Dispose();
        }
    }

    [Theory]
    [InlineData(0, 256)]
    [InlineData(1, 2)]
    [InlineData(7, 8)]
    [InlineData(0x80, 256)]
    [InlineData(0xFF, 256)]
    public void NativeGraphicsRpAttrsRoundTripChainedTags(int mask, int pens)
    {
        using var guest = new RasterGuest();
        var bus = guest.Bus;
        const uint port = RasterGuest.Port, tags = port + 256, more = tags + 128;
        const uint output = more + 128, bitmap = output + 128, user = 0x80000000;
        bus.WriteLong(port + 4, bitmap);
        bus.WriteWord(bitmap, 8);
        bus.WriteWord(bitmap + 2, 32);
        bus.WriteByte(bitmap + 5, 2, 0);
        bus.WriteByte(port + 56, 0xA5, 0);

        void Tag(uint address, uint tag, uint data)
        {
            bus.WriteLong(address, tag);
            bus.WriteLong(address + 4, data);
        }

        Tag(tags, 1, 0); // TAG_IGNORE
        Tag(tags + 8, 3, 1); // TAG_SKIP
        Tag(tags + 16, user + 1, 0);
        Tag(tags + 24, user + 2, 0xCAFE00BE);
        Tag(tags + 32, 2, more); // TAG_MORE
        Tag(tags + 40, user + 2, 0);
        Tag(more, user + 3, 0x5A);
        Tag(more + 8, user + 4, 1);
        Tag(more + 16, user + 5, 0xFE);
        Tag(more + 24, user + 6, (uint)mask);
        Tag(more + 32, user + 1, 7); // V40 ignores RPTAG_SoftStyle.
        Tag(more + 40, 0, 0);
        guest.Call(GraphicsLvo.SetRPAttrsA, tags);
        Assert.Equal(new[] { -1038, -342, -348, -354, -978, -984 }, guest.Calls);
        Assert.Equal((byte)mask, bus.ReadByte(port + 24));
        Assert.Equal((byte)0xBE, bus.ReadByte(port + 25));
        Assert.Equal((byte)0x5A, bus.ReadByte(port + 26));
        Assert.Equal((byte)0xFE, bus.ReadByte(port + 27));
        Assert.Equal((byte)1, bus.ReadByte(port + 28));
        Assert.Equal(8, bus.ReadWord(port + 32) & 8);
        Assert.Equal((byte)0xA5, bus.ReadByte(port + 56));

        for (uint i = 0; i <= 8; i++)
        {
            Tag(tags + 8 * i, user + i, output + 4 * i);
            bus.WriteLong(output + 4 * i, 0xDEADBEEF);
        }
        Tag(tags + 72, 0, 0);
        guest.Call(GraphicsLvo.GetRPAttrsA, tags);
        uint[] expected = [0, 0xDEADBEEF, 0xBE, 0x5A, 1, 0xFE, (uint)mask, (uint)pens, 0, 0x003F001F];
        Assert.Equal(expected, Enumerable.Range(0, expected.Length).Select(i => bus.ReadLong(output + (uint)i * 4)));
        Assert.Equal(new[] { -1044, -858, -864, -870, -876, -960, -960 }, guest.Calls);
        // Extended SetMaxPen(0) leaves the existing mask alone.
        bus.WriteByte(port + 24, 0x55, 0);
        byte expectedMask = mask == 0 ? (byte)0x55 : (byte)(pens - 1);
        Tag(tags, user + 7, (uint)mask);
        Tag(tags + 8, 0, 0);
        guest.Call(GraphicsLvo.SetRPAttrsA, tags);
        Assert.Equal(expectedMask, bus.ReadByte(port + 24));
        guest.Call(GraphicsLvo.SetRPAttrsA);
        guest.Call(GraphicsLvo.GetRPAttrsA);
        Assert.Equal(expectedMask, bus.ReadByte(port + 24));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeGraphicsRpAttrsResolveFontAndCacheMetrics(bool useDefault)
    {
        using var guest = new RasterGuest();
        var bus = guest.Bus;
        const uint port = RasterGuest.Port, tags = port + 256, font = tags + 128;
        bus.WriteLong(guest.Graphics + (uint)GraphicsLayouts.GfxBaseDefaultFont, useDefault ? font : 0);
        bus.WriteWord(font + 20, 11);
        bus.WriteWord(font + 24, 7);
        bus.WriteWord(font + 26, 9);
        bus.WriteByte(port + 56, 0x7F, 0);
        bus.WriteLong(tags, 0x80000000);
        bus.WriteLong(tags + 4, useDefault ? 0 : font);
        guest.Call(GraphicsLvo.SetRPAttrsA, tags);
        Assert.Contains(-66, guest.Calls);
        Assert.Equal(font, bus.ReadLong(port + 52));
        Assert.Equal((byte)0, bus.ReadByte(port + 56));
        Assert.Equal((ushort)11, bus.ReadWord(port + 58));
        Assert.Equal((ushort)7, bus.ReadWord(port + 60));
        Assert.Equal((ushort)9, bus.ReadWord(port + 62));
        bus.WriteLong(tags + 4, tags + 32);
        guest.Call(GraphicsLvo.GetRPAttrsA, tags);
        Assert.Equal(font, bus.ReadLong(tags + 32));
    }

    private static void InitializeCollector(AmigaBus bus, int capacity)
    {
        const uint port = RasterGuest.Port, area = port + 256, vectors = area + 32, flags = vectors + 64;
        bus.WriteLong(port + (uint)GraphicsLayouts.RastPortAreaInfo, area);
        bus.WriteLong(area, vectors);
        bus.WriteLong(area + 4, vectors);
        bus.WriteLong(area + 8, flags);
        bus.WriteLong(area + 12, flags);
        bus.WriteWord(area + 18, (ushort)capacity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeGraphicsAreaCollectsEdgesAndEllipses(bool outline)
    {
        using var guest = new RasterGuest();
        var bus = guest.Bus;
        const uint port = RasterGuest.Port, area = port + 256, vectors = area + 32, flags = vectors + 64;
        InitializeCollector(bus, 6);
        bus.WriteWord(port + 32, (ushort)(outline ? 8 : 0));
        int edge = outline ? 6 : 2;

        void Check(int count)
        {
            Assert.Equal((ushort)count, bus.ReadWord(area + 16));
            Assert.Equal(vectors + (uint)count * 4, bus.ReadLong(area + 4));
            Assert.Equal(flags + (uint)count, bus.ReadLong(area + 12));
        }

        void Point(uint index, int x, int y, int flag)
        {
            Assert.Equal(unchecked((ushort)x), bus.ReadWord(vectors + index * 4));
            Assert.Equal(unchecked((ushort)y), bus.ReadWord(vectors + index * 4 + 2));
            Assert.Equal((byte)flag, bus.ReadByte(flags + index));
        }

        Assert.Equal(0u, guest.Call(GraphicsLvo.AreaMove, x: 1, y: 1));
        Assert.Equal(0u, guest.Call(GraphicsLvo.AreaMove, x: -3, y: 5));
        Check(1);
        Point(0, -3, 5, 0);
        Assert.Equal(0xFFFD0005u, bus.ReadLong(area + 20));
        Assert.Equal(0u, guest.Call(GraphicsLvo.AreaDraw, x: 6, y: 5));
        Assert.Equal(0u, guest.Call(GraphicsLvo.AreaDraw, x: 6, y: 9));
        Check(3);
        Point(1, 6, 5, edge);
        Point(2, 6, 9, edge + 1);
        Assert.Equal(0u, guest.Call(GraphicsLvo.AreaEllipse, x: 10, y: 12, rx: 4, ry: 2));
        Assert.Contains(-258, guest.Calls);
        Check(6);
        Point(3, -3, 5, edge + 1);
        Point(4, 6, 10, 0x81 | edge);
        Point(5, 14, 14, 2);
        foreach (var vector in new[] { GraphicsLvo.AreaDraw, GraphicsLvo.AreaMove, GraphicsLvo.AreaEllipse })
        {
            Assert.Equal(uint.MaxValue, guest.Call(vector, x: 2, y: 3));
            Check(6);
            Assert.Equal(0u, bus.ReadLong(vectors + 24));
            Assert.Equal((byte)0, bus.ReadByte(flags + 6));
        }
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    [InlineData(true, 1)]
    public void NativeGraphicsAreaEllipseChecksCapacityAfterRemovingMove(bool pending, int capacity)
    {
        using var guest = new RasterGuest();
        var bus = guest.Bus;
        const uint port = RasterGuest.Port, area = port + 256, vectors = area + 32, flags = vectors + 64;
        InitializeCollector(bus, capacity);

        if (pending) Assert.Equal(0u, guest.Call(GraphicsLvo.AreaMove, x: 8, y: 9));
        uint result = guest.Call(GraphicsLvo.AreaEllipse, x: 1, y: 2, rx: 3, ry: 4);
        Assert.Equal(capacity == 2 ? 0u : uint.MaxValue, result);
        uint count = capacity == 2 ? 2u : 0u;
        Assert.Equal((ushort)count, bus.ReadWord(area + 16));
        Assert.Equal(vectors + count * 4, bus.ReadLong(area + 4));
        Assert.Equal(flags + count, bus.ReadLong(area + 12));
        Assert.Equal(capacity == 2 ? 0xFFFEFFFEu : 0x00080009u, bus.ReadLong(vectors));
        Assert.Equal(capacity == 2 ? 0x00040006u : 0u, bus.ReadLong(vectors + 4));
        Assert.Equal((ushort)(capacity == 2 ? 0x8302 : 0), bus.ReadWord(flags));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void NativeGraphicsAreaEndClosesAndResetsCollector(int capacity)
    {
        using var guest = new RasterGuest();
        var bus = guest.Bus;
        const uint port = RasterGuest.Port, area = port + 256, vectors = area + 32, flags = vectors + 64;
        InitializeCollector(bus, capacity);
        const uint temporary = flags + 16, raster = temporary + 16;
        bus.WriteLong(port + (uint)GraphicsLayouts.RastPortTmpRas, temporary);
        bus.WriteLong(temporary, raster);
        bus.WriteLong(temporary + 4, 64);
        // Pre-cleared scratch plane and zero write mask. Isolate the blitter endpoints.
        bus.WriteWord(guest.Graphics - 300, 0x4E75);
        bus.WriteWord(guest.Graphics - 312, 0x4E75);
        Assert.Equal(0u, guest.Call(GraphicsLvo.AreaMove, x: 2, y: 2));
        Assert.Equal(0u, guest.Call(GraphicsLvo.AreaDraw, x: 6, y: 2));
        if (capacity == 4) Assert.Equal(0u, guest.Call(GraphicsLvo.AreaDraw, x: 6, y: 6));
        Assert.Equal(capacity == 4 ? 0u : uint.MaxValue, guest.Call(GraphicsLvo.AreaEnd));
        Assert.Contains(-258, guest.Calls);
        Assert.Equal(capacity == 4, guest.Calls.Contains(-300));
        Assert.Equal(capacity == 4, guest.Calls.Contains(-312));
        // Inclusive triangle from (2,2) through (6,2) to (6,6), one word per row.
        ushort[] expected = capacity == 4 ? [0x3E00, 0x1E00, 0x0E00, 0x0600, 0x0200] : new ushort[5];
        Assert.Equal(expected, Enumerable.Range(0, 5).Select(i => bus.ReadWord(raster + (uint)i * 2)));
        Assert.Equal((ushort)0, bus.ReadWord(raster + 10));
        Assert.Equal((ushort)0, bus.ReadWord(area + 16));
        Assert.Equal(vectors, bus.ReadLong(area + 4));
        Assert.Equal(flags, bus.ReadLong(area + 12));
        Assert.Equal((ushort)capacity, bus.ReadWord(area + 18));
        Assert.Equal(0u, guest.Call(GraphicsLvo.AreaEnd));
        Assert.Single(guest.Calls);
    }

    private const uint Screen = RasterGuest.Port + 0x100, Temporary = Screen + 0x100;
    private const uint Scratch = Temporary + 0x100, Pens = Scratch + 0x100;
    private const uint DisplayPlanes = Pens + 0x200, ScratchPlanes = DisplayPlanes + 0x800;

    private static void MapPlanar(RasterGuest guest, uint port, uint bitmap, uint planes,
        ushort stride, ushort rows, byte depth)
    {
        var bus = guest.Bus;
        bus.WriteLong(port + 4, bitmap);
        bus.WriteByte(port + 24, 0xFF, 0);
        bus.WriteWord(bitmap, stride);
        bus.WriteWord(bitmap + 2, rows);
        bus.WriteByte(bitmap + 5, depth, 0);
        for (uint plane = 0; plane < depth; plane++)
            bus.WriteLong(bitmap + 8 + plane * 4, planes + plane * 256);
        // No asynchronous blitter in this fixture. Keep all pixel operations live.
        foreach (uint offset in new uint[] { 456, 228, 462 })
            bus.WriteWord(guest.Graphics - offset, 0x4E75);
    }

    public static IEnumerable<object[]> PixelTransferCases()
    {
        foreach (bool standalone in new[] { false, true })
        foreach (int height in new[] { 1, 2 })
        foreach (int width in new[] { 1, 8, 16, 17, 32, 64, 128 })
            yield return new object[] { width, height, standalone };
    }

    [Theory, MemberData(nameof(PixelTransferCases))]
    public void NativeGraphicsPixelTransferPreservesPaddingAndAdjacentRows(int width, int height, bool standalone)
    {
        using var guest = new RasterGuest(standalone);
        var bus = guest.Bus;
        ushort rowBytes = (ushort)Math.Max(4, ((width + 15) / 16) * 2);
        MapPlanar(guest, RasterGuest.Port, Screen, DisplayPlanes, rowBytes, 4, 2);
        if (!standalone) guest.UsePortableClipBlit();
        MapPlanar(guest, Temporary, Scratch, ScratchPlanes, rowBytes, 1, 2);
        int stride = (width + 15) & ~15;
        int length = stride * height;
        var source = Enumerable.Range(0, length).Select(i => (byte)(0xA0 | ((i + i / stride + 1) & 3))).ToArray();
        for (int i = 0; i < length; i++) bus.WriteByte(Pens + (uint)i, source[i], 0);
        bus.WriteByte(Pens - 1, 0x5A, 0);
        bus.WriteByte(Pens + (uint)length, 0xA5, 0);

        uint Transfer(bool write)
        {
            var vector = height == 1
                ? (write ? GraphicsLvo.WritePixelLine8 : GraphicsLvo.ReadPixelLine8)
                : (write ? GraphicsLvo.WritePixelArray8 : GraphicsLvo.ReadPixelArray8);
            return guest.Call(vector, y: 1, rx: height == 1 ? width : width - 1, ry: height,
                a0: RasterGuest.Port, a1: Temporary, a2: Pens);
        }

        Assert.Equal((uint)(width * height), Transfer(true));
        Assert.Equal(height, guest.Calls.Count(v => v == -552));
        for (int i = 0; i < length; i++)
            Assert.Equal((byte)(source[i] >> 2), bus.ReadByte(Pens + (uint)i));
        for (uint plane = 0; plane < 2; plane++)
        {
            var expected = new byte[rowBytes * 4];
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                if ((source[y * stride + x] & (1 << (int)plane)) != 0)
                    expected[(y + 1) * rowBytes + x / 8] |= (byte)(0x80 >> (x & 7));
            uint start = DisplayPlanes + plane * 256;
            Assert.Equal(expected, Enumerable.Range(0, expected.Length).Select(i => bus.ReadByte(start + (uint)i)));
            for (uint i = 0; i < rowBytes; i++) bus.WriteByte(ScratchPlanes + plane * 256 + i, 0, 0);
        }
        Assert.Equal((uint)(width * height), Transfer(false));
        Assert.Equal(height, guest.Calls.Count(v => v == -552));
        for (int i = 0; i < length; i++)
            Assert.Equal((byte)(i % stride < width ? source[i] & 3 : 0), bus.ReadByte(Pens + (uint)i));
        Assert.Equal((byte)0x5A, bus.ReadByte(Pens - 1));
        Assert.Equal((byte)0xA5, bus.ReadByte(Pens + (uint)length));
    }

    [Theory]
    [InlineData(0, 1, false)]
    [InlineData(0, 16, false)]
    [InlineData(0, 32, false)]
    [InlineData(0, 64, false)]
    [InlineData(0, 128, false)]
    [InlineData(0, 128, true)]
    [InlineData(3, 17, false)]
    [InlineData(3, 17, true)]
    [InlineData(7, 115, true)]
    public void NativeGraphicsBltPatternUsesStencilAndPerPlaneMinterms(int left, int width, bool patterned)
    {
        using var guest = new RasterGuest();
        var bus = guest.Bus;
        const uint port = RasterGuest.Port;
        MapPlanar(guest, port, Screen, DisplayPlanes, 16, 4, 3);
        bus.WriteByte(port + 24, 3, 0);
        bus.WriteByte(port + 40, 0xEA, 0); // JAM1 set
        bus.WriteByte(port + 41, 0xBA, 0); // Inverse JAM1 set
        bus.WriteByte(port + 42, 0xFA, 0); // Masked plane
        if (patterned)
        {
            bus.WriteLong(port + 8, Scratch);
            bus.WriteByte(port + 29, 1, 0);
            bus.WriteWord(Scratch, 0xAAAA);
            bus.WriteWord(Scratch + 2, 0x5555);
        }
        for (uint i = 0; i < 16; i++)
        {
            bus.WriteByte(Pens + i, 0xF0, 0);
            bus.WriteByte(Pens + 20 + i, 0x0F, 0);
        }
        guest.Call(GraphicsLvo.BltPattern, x: left, y: 1, rx: left + width - 1, ry: 2,
            a0: patterned ? Pens : 0, d4: 20);
        Assert.Equal(new[] { -312, -456, -228, -462 }, guest.Calls);
        for (uint plane = 0; plane < 3; plane++)
        {
            var expected = new byte[64];
            for (int y = 1; y <= 2; y++)
            for (int x = left; x < left + width; x++)
            {
                bool stencil = !patterned || ((x - left) % 8 < 4) == (y == 1);
                bool foreground = !patterned || (x + y) % 2 == 0;
                if (stencil && plane == (foreground ? 0 : 1))
                    expected[y * 16 + x / 8] |= (byte)(0x80 >> (x & 7));
            }
            uint start = DisplayPlanes + plane * 256;
            Assert.Equal(expected, Enumerable.Range(0, 64).Select(i => bus.ReadByte(start + (uint)i)));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NativeGraphicsPixelTransferChunkyUsesStrideAndReleasesBuffers(bool rowAllocated, bool bitmapAllocated)
    {
        using var guest = new RasterGuest();
        var bus = guest.Bus;
        const uint row = Pens + 0x80, exec = RasterGuest.Exec;
        MapPlanar(guest, RasterGuest.Port, Screen, DisplayPlanes, 2, 4, 8);
        guest.UsePortableClipBlit();
        MapPlanar(guest, Temporary, Scratch, ScratchPlanes, 2, 1, 8);
        // Return known guest allocations. The caller must release only successful allocations.
        void ReturnPointer(uint slot, uint pointer)
        {
            bus.WriteWord(slot, 0x203C); // move.l #pointer,d0
            bus.WriteLong(slot + 2, pointer);
            bus.WriteWord(slot + 6, 0x4E75);
        }
        bus.MapWritableMemory(exec - 690, new byte[80]);
        ReturnPointer(exec - 684, rowAllocated ? row : 0);
        // Use the six-byte AllocBitMap slot as a JMP to the fixture allocator.
        bus.WriteWord(guest.Graphics - 918, 0x4EF9);
        bus.WriteLong(guest.Graphics - 916, row + 32);
        ReturnPointer(row + 32, bitmapAllocated ? Scratch : 0);
        bus.WriteWord(guest.Graphics - 924, 0x4E75);
        bus.WriteWord(exec - 690, 0x4E75);
        for (uint i = 0; i < 8; i += 2)
            bus.WriteWord(exec - 624 + i, 0x22D8); // move.l (a0)+,(a1)+
        bus.WriteWord(exec - 616, 0x4E75);
        var source = Enumerable.Range(0, 40).Select(i => (byte)(i * 13 + 3)).ToArray();
        for (int i = 0; i < source.Length; i++) bus.WriteByte(Pens + (uint)i, source[i], 0);
        guest.Call(GraphicsLvo.WriteChunkyPixels, y: 1, rx: 15, ry: 2,
            a0: RasterGuest.Port, a1: 0, a2: Pens, d4: 20);
        Assert.Equal(rowAllocated, guest.Calls.Contains(-918));
        Assert.Equal(bitmapAllocated, guest.Calls.Contains(-924));
        Assert.Equal(rowAllocated, guest.Calls.Contains(-690));
        Assert.Equal(bitmapAllocated ? 2 : 0, guest.Calls.Count(v => v == -624));
        Assert.Equal(bitmapAllocated ? 2 : 0, guest.Calls.Count(v => v == -774));
        Assert.Equal(source, Enumerable.Range(0, source.Length).Select(i => bus.ReadByte(Pens + (uint)i)));
        for (int plane = 0; plane < 8; plane++)
        {
            var expected = new byte[8];
            if (bitmapAllocated)
                for (int y = 0; y < 2; y++)
                for (int x = 0; x < 16; x++)
                    if ((source[y * 20 + x] & (1 << plane)) != 0)
                        expected[2 * (y + 1) + x / 8] |= (byte)(0x80 >> (x & 7));
            uint start = DisplayPlanes + (uint)plane * 256;
            Assert.Equal(expected, Enumerable.Range(0, 8).Select(i => bus.ReadByte(start + (uint)i)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeGraphicsPixelTransferNativeRoundTripAtOrigin(bool standalone)
    {
        using var guest = new RasterGuest(standalone);
        var bus = guest.Bus;
        MapPlanar(guest, RasterGuest.Port, Screen, DisplayPlanes, 2, 1, 1);
        MapPlanar(guest, Temporary, Scratch, ScratchPlanes, 2, 1, 1);
        bus.WriteByte(RasterGuest.Port + 24, 1, 0);
        bus.WriteByte(Temporary + 24, 1, 0);
        bus.WriteWord(DisplayPlanes, 0x005A);
        for (uint i = 0; i < 16; i++) bus.WriteByte(Pens + i, (byte)(i % 2), 0);
        Assert.Equal(8u, guest.Call(GraphicsLvo.WritePixelLine8, rx: 8,
            a0: RasterGuest.Port, a1: Temporary, a2: Pens));
        Assert.Contains(-552, guest.Calls);
        Assert.Equal((ushort)0x555A, bus.ReadWord(DisplayPlanes));
        if (!standalone) guest.PreserveExtendedRegisters(GraphicsLvo.ClipBlit);
        bus.WriteWord(ScratchPlanes, 0);
        Assert.Equal(8u, guest.Call(GraphicsLvo.ReadPixelLine8, rx: 8,
            a0: RasterGuest.Port, a1: Temporary, a2: Pens));
        Assert.Contains(-552, guest.Calls);
        Assert.Contains(-228, guest.Calls);
        if (standalone) Assert.Contains(-30, guest.Calls);
        for (uint i = 0; i < 16; i++)
            Assert.Equal((byte)(i < 8 ? i % 2 : 0), bus.ReadByte(Pens + i));
    }
}
