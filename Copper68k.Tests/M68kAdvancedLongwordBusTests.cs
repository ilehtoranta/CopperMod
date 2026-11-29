using Copper68k.Tests.Synthetic;

namespace Copper68k.Tests;

public sealed class M68kAdvancedLongwordBusTests
{
    [Theory]
    [InlineData(M68kCpuModel.M68EC020, true)]
    [InlineData(M68kCpuModel.M68020, true)]
    [InlineData(M68kCpuModel.M68030, true)]
    [InlineData(M68kCpuModel.M68040, true)]
    [InlineData(M68kCpuModel.M68040, false)]
    public void Cas2LongWritesTheSecondOperandBeforeTheFirst(M68kCpuModel model, bool matches)
    {
        const uint code = 0x1000, first = 0x5100, second = 0x5200;
        const uint memory1 = 0x11223344, memory2 = 0xcafebabe;
        const uint update1 = 0x01020304, update2 = 0x50607080;
        var bus = new SparseRecordingBus();
        bus.Initialize(code, 0x0efc8080, 4);     // CAS2.L D0:D1,D2:D3,(A0):(A1)
        bus.Initialize(code + 4, 0x90c14e71, 4);
        bus.Initialize(first, memory1, 4);
        bus.Initialize(second, memory2, 4);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset(code, 0x8000);
        cpu.State.A[0] = first;
        cpu.State.A[1] = second;
        cpu.State.D[0] = matches ? memory1 : 0;
        cpu.State.D[1] = memory2;
        cpu.State.D[2] = update1;
        cpu.State.D[3] = update2;
        bus.Accesses.Clear();

        cpu.ExecuteInstruction();

        // The 040 writes back its second fetched value on failure. Motorola
        // identifies that value as destination 1, which the 060 ISP also reads last.
        uint[] readOrder = model == M68kCpuModel.M68040 ? [second, first] : [first, second];
        var expected = readOrder.Select(a => new BusAccess(a, 4, false,
            a == first ? memory1 : memory2, M68kBusAccessKind.CpuDataRead)).ToList();
        if (matches)
        {
            expected.Add(new(second, 4, true, update2, M68kBusAccessKind.CpuDataWrite));
            expected.Add(new(first, 4, true, update1, M68kBusAccessKind.CpuDataWrite));
        }
        else
        {
            expected.Add(new(first, 4, true, memory1, M68kBusAccessKind.CpuDataWrite));
        }

        Assert.Equal(expected, bus.Accesses.Where(a => a.Address == first || a.Address == second));
        Assert.Equal(matches ? update1 : memory1, bus.Peek(first, 4));
        Assert.Equal(matches ? update2 : memory2, bus.Peek(second, 4));
        Assert.Equal(matches, (cpu.State.StatusRegister & M68kCpuState.Zero) != 0);
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, 0x2ffdu, false, false)]
    [InlineData(M68kCpuModel.M68040, 0x2ffeu, false, false)]
    [InlineData(M68kCpuModel.M68040, 0x2fffu, false, false)]
    [InlineData(M68kCpuModel.M68040, 0x2ffdu, true, false)]
    [InlineData(M68kCpuModel.M68040, 0x2ffeu, true, false)]
    [InlineData(M68kCpuModel.M68040, 0x2fffu, true, false)]
    [InlineData(M68kCpuModel.M68040, 0x2ffdu, false, true)]
    [InlineData(M68kCpuModel.M68040, 0x2fffu, true, true)]
    [InlineData(M68kCpuModel.M68060, 0x2ffdu, false, false)]
    [InlineData(M68kCpuModel.M68060, 0x2ffeu, true, false)]
    public void TranslatedLongwordRepeatsTheFirstPageOnlyOn68040(
        M68kCpuModel model, uint logicalAddress, bool write, bool moves)
    {
        const uint code = 0x1000, operand = 0x12345678;
        var bus = new SparseRecordingBus();
        bus.Initialize(code, moves ? 0x0e90u : write ? 0x2080u : 0x2010u, 2);
        bus.Initialize(code + 2, moves ? write ? 0x0800u : 0u : 0x4e71u, 2);
        bus.Initialize(code + 4, 0x4e71, 2);
        bus.Initialize(0x4000, 0x4202, 4);
        bus.Initialize(0x4200, 0x4402, 4);
        bus.Initialize(0x4408, 0x5041, 4);
        bus.Initialize(0x440c, 0x6041, 4);
        uint physicalAddress = logicalAddress + 0x3000;
        bus.Initialize(physicalAddress, write ? 0 : operand, 4);

        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset(code, 0x8000);
        cpu.State.A[0] = logicalAddress;
        cpu.State.D[0] = write ? operand : 0;
        cpu.State.SourceFunctionCode = cpu.State.DestinationFunctionCode = 5;
        cpu.State.M68040Mmu.SupervisorRootPointer = 0x4000;
        cpu.State.M68040Mmu.InstructionTransparentTranslation0 = 0xa000;
        cpu.State.M68040Mmu.TranslationControl = 0x8000;
        bus.Accesses.Clear();

        cpu.ExecuteInstruction();

        var kind = write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead;
        BusAccess[] fragments = (physicalAddress & 3) == 2
            ? [new(physicalAddress, 2, write, 0x1234, kind), new(physicalAddress + 2, 2, write, 0x5678, kind)]
            : [new(physicalAddress, 1, write, 0x12, kind), new(physicalAddress + 1, 2, write, 0x3456, kind),
               new(physicalAddress + 3, 1, write, 0x78, kind)];
        int firstPageCount = (physicalAddress & 3) == 1 ? 2 : 1;
        var expected = model == M68kCpuModel.M68040
            ? fragments.Take(firstPageCount).Concat(fragments)
            : fragments;
        Assert.Equal(expected, bus.Accesses.Where(a => a.Address >= physicalAddress && a.Address < physicalAddress + 4));
        Assert.Equal(operand, write ? bus.Peek(physicalAddress, 4) : cpu.State.D[0]);
    }
}
