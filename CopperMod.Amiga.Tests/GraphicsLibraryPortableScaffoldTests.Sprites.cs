using CopperMod.Amiga.CopperStart.Graphics.Portable;

namespace CopperMod.Amiga.Tests;

public sealed partial class GraphicsLibraryPortableScaffoldTests
{
    private const uint Gels = RasterGuest.Port + 0x100;
    private const uint Head = Gels + 0x100, Tail = Head + 0x80, Handlers = Tail + 0x80;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeGraphicsSpriteSentinelsAndCollisionSlots(bool withHandlers)
    {
        using var guest = new RasterGuest();
        var bus = guest.Bus;
        bus.WriteLong(Gels + 18, withHandlers ? Handlers : 0);
        for (uint slot = 0; slot < 16; slot++)
            bus.WriteLong(Handlers + slot * 4, 0xA00000 + slot * 2);
        bus.WriteLong(Head + 4, 0xDEADBEEF);
        bus.WriteLong(Tail, 0xDEADBEEF);
        guest.Call(GraphicsLvo.InitGels, a0: Head, a1: Tail, a2: Gels);
        Assert.Equal(Head, bus.ReadLong(Gels + 2));
        Assert.Equal(Tail, bus.ReadLong(Gels + 6));
        Assert.Equal(Tail, bus.ReadLong(Head));
        Assert.Equal(Tail, bus.ReadLong(Head + 12));
        Assert.Equal(0u, bus.ReadLong(Head + 4));
        Assert.Equal(0u, bus.ReadLong(Tail));
        Assert.Equal(Head, bus.ReadLong(Tail + 4));
        foreach (uint offset in new uint[] { 16, 22 })
        {
            Assert.Equal(0x80018001u, bus.ReadLong(Head + offset));
            Assert.Equal(0x7FFF7FFFu, bus.ReadLong(Tail + offset));
        }
        Assert.Equal(withHandlers ? 0u : 0xA00000u, bus.ReadLong(Handlers));
        if (withHandlers)
            guest.Call(GraphicsLvo.SetCollision, x: 15, a0: 0xAB1200, a1: Gels);
        for (uint slot = 1; slot < 16; slot++)
            Assert.Equal(withHandlers && slot == 15 ? 0xAB1200u : 0xA00000 + slot * 2,
                bus.ReadLong(Handlers + slot * 4));
    }

    [Fact]
    public void NativeGraphicsSpriteListOrdersTiesAndRelinksBothNeighbors()
    {
        using var guest = new RasterGuest();
        var bus = guest.Bus;
        bus.WriteLong(RasterGuest.Port + 20, Gels);
        guest.Call(GraphicsLvo.InitGels, a0: Head, a1: Tail, a2: Gels);
        const uint a = Handlers + 128, b = a + 128, c = b + 128, d = c + 128, e = d + 128;
        void Add(uint sprite, uint position)
        {
            bus.WriteWord(sprite + 20, 0xFF41);
            bus.WriteLong(sprite + 22, position);
            guest.Call(GraphicsLvo.AddVSprite, a0: sprite);
            Assert.Equal((ushort)0x41, bus.ReadWord(sprite + 20));
            Assert.Equal(position, bus.ReadLong(sprite + 16));
        }
        void Check(params uint[] order)
        {
            for (int i = 1; i < order.Length; i++)
            {
                Assert.Equal(order[i], bus.ReadLong(order[i - 1]));
                Assert.Equal(order[i - 1], bus.ReadLong(order[i] + 4));
            }
        }

        Add(a, 0x00010002);
        Add(b, 0xFFFF0001);
        Add(c, 0x00010002);
        Add(d, 0x0001FFFF);
        Add(e, 0x00020000);
        Check(Head, b, c, a, d, e, Tail);
        // Insert before ties, then stable-sort using the signed packed Y,X value.
        bus.WriteLong(b + 22, 0x00030000);
        bus.WriteLong(e + 22, 0xFFFE0000);
        guest.Call(GraphicsLvo.SortGList);
        Check(Head, e, c, a, d, b, Tail);
        Assert.Equal(0x00020000u, bus.ReadLong(e + 16));
        guest.Call(GraphicsLvo.RemVSprite, a0: a);
        Check(Head, e, c, d, b, Tail);
        Assert.Equal(c, bus.ReadLong(a + 4));
        Assert.Equal(d, bus.ReadLong(a));
        guest.Call(GraphicsLvo.RemVSprite, a0: e);
        guest.Call(GraphicsLvo.RemVSprite, a0: b);
        Check(Head, c, d, Tail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeGraphicsSpriteMasksCombinePlanarAndInterleavedWords(bool hardware)
    {
        using var guest = new RasterGuest();
        var bus = guest.Bus;
        const uint image = Head + 128, border = image + 128, mask = border + 128;
        bus.WriteWord(Head + 20, (ushort)(hardware ? 1 : 0));
        bus.WriteWord(Head + 26, 2);
        bus.WriteWord(Head + 28, (ushort)(hardware ? 1 : 2));
        bus.WriteWord(Head + 30, 2);
        bus.WriteLong(Head + 36, image);
        bus.WriteLong(Head + 40, border);
        bus.WriteLong(Head + 44, mask);
        ushort[] words = [1, 2, 4, 8, 16, 32, 64, 128];
        for (int i = 0; i < words.Length; i++) bus.WriteWord(image + (uint)i * 2, words[i]);
        ushort[] borders = hardware ? [3] : [5, 10];
        ushort[] masks = hardware ? [3, 12] : [17, 34, 68, 136];
        bus.WriteWord(border + (uint)borders.Length * 2, 0xCAFE);
        bus.WriteWord(mask + (uint)masks.Length * 2, 0xBEEF);
        guest.Call(GraphicsLvo.InitMasks, a0: Head);
        Assert.Equal(borders, Enumerable.Range(0, borders.Length).Select(i => bus.ReadWord(border + (uint)i * 2)));
        Assert.Equal(masks, Enumerable.Range(0, masks.Length).Select(i => bus.ReadWord(mask + (uint)i * 2)));
        Assert.Equal((ushort)0xCAFE, bus.ReadWord(border + (uint)borders.Length * 2));
        Assert.Equal((ushort)0xBEEF, bus.ReadWord(mask + (uint)masks.Length * 2));
    }
}
