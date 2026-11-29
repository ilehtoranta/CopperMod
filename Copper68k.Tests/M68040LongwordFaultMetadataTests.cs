using Copper68k.Tests.Synthetic;

namespace Copper68k.Tests;

public sealed class M68040LongwordFaultMetadataTests
{
    [Theory]
    [InlineData(M68kCpuModel.M68040, false, false)]
    [InlineData(M68kCpuModel.M68040, true, false)]
    [InlineData(M68kCpuModel.M68060, false, false)]
    [InlineData(M68kCpuModel.M68060, true, false)]
    [InlineData(M68kCpuModel.M68040, false, true)]
    [InlineData(M68kCpuModel.M68060, true, true)]
    public void SplitPageFaultPreservesLongOperandMetadata(M68kCpuModel model, bool write, bool firstPage)
    {
        var bus = new Copper68kTestBus(0x10000);
        bus.WriteWords(0x1000, write ? (ushort)0x2080 : (ushort)0x2010, 0x4e71);
        bus.WriteWord(0x3000, 0x4e71);
        bus.WriteLong(8, 0x3000);
        bus.WriteLong(0x4000, 0x4202);
        bus.WriteLong(0x4200, 0x4402);
        bus.WriteLong(0x4400, 1);
        bus.WriteLong(0x441c, 0x7001);
        bus.WriteLong(0x4408, firstPage ? 0u : 0x5001u);

        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset(0x1000, 0x8000);
        cpu.State.A[0] = 0x2ffe;
        cpu.State.D[0] = 0x12345678;
        cpu.State.M68040Mmu.SupervisorRootPointer = 0x4000;
        cpu.State.M68040Mmu.InstructionTransparentTranslation0 = 0xa000;
        cpu.State.M68040Mmu.TranslationControl = 0x8000;
        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x3000u, cpu.State.ProgramCounter);
        uint frame = cpu.State.A[7];
        int format = bus.ReadWord(frame + 6);
        if (model == M68kCpuModel.M68040)
        {
            Assert.Equal(0x7008, format);
            int ssw = bus.ReadWord(frame + 12);
            Assert.Equal(firstPage ? 0 : 0x0800, ssw & 0x0860);
            Assert.Equal(firstPage ? 0x2ffeu : 0x3000u, bus.ReadLong(frame + 20));
        }
        else
        {
            Assert.Equal(0x4008, format);
            uint status = bus.ReadLong(frame + 12);
            uint faultAddress = bus.ReadLong(frame + 8);
            Assert.Equal(firstPage ? 0x00400000u : 0x08400000u, status & 0x08600000);
            Assert.Equal(0x2ffeu, faultAddress);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PhysicalBusFaultBehindValidPageDoesNotSetAtcBit(bool write)
    {
        var bus = new HoleBus();
        bus.Initialize(0x1000, write ? 0x20804e71u : 0x20104e71u, 4);
        bus.Initialize(0x3000, 0x4e71, 2);
        bus.Initialize(8, 0x3000, 4);
        bus.Initialize(0x4000, 0x4202, 4);
        bus.Initialize(0x4200, 0x4402, 4);
        bus.Initialize(0x4400, 1, 4);
        bus.Initialize(0x441c, 0x7001, 4);
        bus.Initialize(0x4408, 0x9001, 4);

        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68040, bus);
        cpu.Reset(0x1000, 0x8000);
        cpu.State.A[0] = 0x2000;
        cpu.State.M68040Mmu.SupervisorRootPointer = 0x4000;
        cpu.State.M68040Mmu.InstructionTransparentTranslation0 = 0xa000;
        cpu.State.M68040Mmu.TranslationControl = 0x8000;
        cpu.ExecuteInstruction();

        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        uint ssw = bus.Peek(frame + 12, 2);
        Assert.True((ssw & 0x0400) == 0, $"SSW={ssw:X4}");
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, false)]
    [InlineData(M68kCpuModel.M68040, true)]
    [InlineData(M68kCpuModel.M68060, false)]
    [InlineData(M68kCpuModel.M68060, true)]
    public void MovesFaultFrameReportsTheSelectedUserFunctionCode(M68kCpuModel model, bool write)
    {
        var bus = new Copper68kTestBus(0x10000);
        bus.WriteWords(0x1000, 0x0e90, write ? (ushort)0x0800 : (ushort)0x0000, 0x4e71);
        bus.WriteWord(0x3000, 0x4e71);
        bus.WriteLong(8, 0x3000);
        bus.WriteLong(0x4000, 0x4202);
        bus.WriteLong(0x4200, 0x4402);
        bus.WriteLong(0x4400, 1);
        bus.WriteLong(0x441c, 0x7001);
        bus.WriteLong(0x4408, 0x5001); // Supervisor page works.
        bus.WriteLong(0x6000, 0x6202);
        bus.WriteLong(0x6200, 0x6402); // User page invalid.

        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset(0x1000, 0x8000);
        cpu.State.A[0] = 0x2000;
        cpu.State.SourceFunctionCode = cpu.State.DestinationFunctionCode = 1;
        cpu.State.M68040Mmu.SupervisorRootPointer = 0x4000;
        cpu.State.M68040Mmu.UserRootPointer = 0x6000;
        cpu.State.M68040Mmu.InstructionTransparentTranslation0 = 0xa000;
        cpu.State.M68040Mmu.TranslationControl = 0x8000;
        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        var frame = cpu.State.A[7];
        var functionCode = model == M68kCpuModel.M68040
            ? bus.ReadWord(frame + 12) & 7
            : (int)(bus.ReadLong(frame + 12) >> 16) & 7;
        Assert.Equal(1, functionCode);
    }

    private sealed class HoleBus : SparseRecordingBus, IM68kPhysicalAddressMap
    {
        public bool IsCpuPhysicalAddressMapped(uint address, int byteCount, M68kBusAccessKind accessKind)
            => address < 0x9000 || address >= 0xa000;
    }
}
