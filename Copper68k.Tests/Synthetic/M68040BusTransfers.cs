using Copper68k;

namespace Copper68k.Tests.Synthetic;

internal static class M68040BusTransfers
{
    // MC68040UM 7.3, Figure 7-5 and Table 7-3. Longwords on an odd byte
    // boundary use byte/word/byte. Longwords on an odd word use two words.
    public static (uint Address, int Width)[] Parts(uint address, int width) => (width, address & 3) switch
    {
        (4, 1 or 3) => [(address, 1), (unchecked(address + 1), 2), (unchecked(address + 3), 1)],
        (4, 2) => [(address, 2), (unchecked(address + 2), 2)],
        _ => [(address, width)]
    };

    public static (uint Address, int Width) RejectedPart(uint address, int width, int faultByte)
    {
        uint faultAddress = unchecked(address + (uint)faultByte);
        return Parts(address, width).Single(part => unchecked(faultAddress - part.Address) < part.Width);
    }

    public static IEnumerable<BusAccess> Writes(uint address, uint value, int width)
    {
        foreach (var part in Parts(address, width))
        {
            int offset = (int)unchecked(part.Address - address);
            int remaining = width - offset - part.Width;
            uint mask = part.Width switch { 1 => 0xffu, 2 => 0xffffu, _ => uint.MaxValue };
            yield return new BusAccess(part.Address, part.Width, true,
                (value >> (remaining * 8)) & mask, M68kBusAccessKind.CpuDataWrite);
        }
    }
}
