/* Copyright (C) 2026 Ilkka Lehtoranta. SPDX-License-Identifier: MIT */
using Copper68k.Tests.Synthetic;
using FaultBus = Copper68k.Tests.Synthetic.SyntheticM68040AccessDoubleFaultTests.FaultBus;

namespace Copper68k.Tests;

public sealed class M68040M68060AccessErrorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SplitReadFaultRetainsOriginalAddress(bool translationFault)
    {
        var bus = NewBus(0x2010, 0x4e71); // MOVE.L (A0),D0
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = 0x2ffe;
        if (translationFault)
            bus.Initialize(0x440c, 0, 4);
        else
            bus.Arm(0xb000, M68kBusAccessKind.CpuDataRead);
        cpu.ExecuteInstruction();
        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x2ffeu, bus.Peek(frame + 20, 4));
        Assert.Equal(translationFault ? 0x0d05u : 0x0105u, bus.Peek(frame + 12, 2));
    }

    [Fact]
    public void TranslatedPhysicalLongWriteHasWriteback()
    {
        var bus = NewBus(0x2080, 0x4e71); // MOVE.L D0,(A0)
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = 0x2000;
        cpu.State.D[0] = 0x12345678;
        bus.Arm(0x9000, M68kBusAccessKind.CpuDataWrite);
        cpu.ExecuteInstruction();
        Assert.Single(bus.Rejected);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x1002u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x85u, bus.Peek(frame + 18, 2));
        Assert.Equal(0x2000u, bus.Peek(frame + 40, 4));
        Assert.Equal(0x12345678u, bus.Peek(frame + 44, 4));
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040)]
    [InlineData(M68kCpuModel.M68060)]
    public void TranslatedMove16WriteReportsLineTransfer(M68kCpuModel model)
    {
        var bus = NewBus(0xf620, 0x9000); // MOVE16 (A0)+,(A1)+
        uint[] values = [0x89abcdef, 0x10203040, 0xfedcba98, 0x76543210];
        for (uint i = 0; i < values.Length; i++)
            bus.Initialize(0x9000 + i * 4, values[i], 4);
        using var cpu = Create(bus, model, true);
        cpu.State.A[0] = 0x2000;
        cpu.State.A[1] = 0x3000;
        bus.Arm(0xb008, M68kBusAccessKind.CpuDataWrite);
        cpu.ExecuteInstruction();
        Assert.Single(bus.Rejected);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(new uint[] { 0x9000, 0x9004, 0x9008, 0x900c },
            bus.Accesses.Where(a => !a.Write && a.Address is >= 0x9000 and < 0x9010).Select(a => a.Address));
        Assert.Equal(new uint[] { 0xb000, 0xb004 },
            bus.Accesses.Where(a => a.Write && a.Address is >= 0xb000 and < 0xb010).Select(a => a.Address));
        uint frame = cpu.State.A[7];
        if (model == M68kCpuModel.M68040)
        {
            Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
            uint[] payload = [bus.Peek(frame + 44, 4), bus.Peek(frame + 48, 4), bus.Peek(frame + 52, 4), bus.Peek(frame + 56, 4)];
            Assert.Equal(0x68u, bus.Peek(frame + 12, 2) & 0x78);
            Assert.Equal(values, payload);
            Assert.Equal(0x2010u, cpu.State.A[0]);
            Assert.Equal(0x3010u, cpu.State.A[1]);
            Assert.Equal(0x1004u, bus.Peek(frame + 2, 4));
        }
        else
        {
            Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
            uint fslw = bus.Peek(frame + 12, 4);
            Assert.Equal(0x00680010u, fslw & 0x00780030);
            Assert.Equal(0x2000u, cpu.State.A[0]);
            Assert.Equal(0x3000u, cpu.State.A[1]);
            Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Mc68060PhysicalLongwordFailureIsReadOrWriteBusError(bool write, bool paged)
    {
        var bus = NewBus(write ? (ushort)0x2080 : (ushort)0x2010, 0x4e71);
        using var cpu = Create(bus, M68kCpuModel.M68060, paged);
        cpu.State.A[0] = 0x2000;
        cpu.State.D[0] = 0x789abcde;
        bus.Arm(paged ? 0x9000u : 0x2000u, write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead);
        cpu.ExecuteInstruction();
        Assert.Single(bus.Rejected);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(write ? 0x00c50010u : 0x01450020u, bus.Peek(frame + 12, 4));
        if (paged)
            Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, false)]
    [InlineData(M68kCpuModel.M68040, true)]
    [InlineData(M68kCpuModel.M68060, false)]
    [InlineData(M68kCpuModel.M68060, true)]
    public void LockedCasLongChecksProtectionBeforeReadAndSetsLk(M68kCpuModel model, bool mmu)
    {
        var bus = NewBus(0x0ed0, 0x0080); // CAS.L D0,D2,(A0)
        using var cpu = Create(bus, model, mmu);
        cpu.State.A[0] = 0x2000;
        cpu.State.D[0] = 0x12345678;
        cpu.State.D[2] = 0x98765432;
        if (mmu)
        {
            bus.Initialize(0x4408, 0x9005, 4);
            bus.Initialize(0x9000, 0x12345678, 4);
        }
        else
        {
            bus.Arm(0x2000, M68kBusAccessKind.CpuDataRead);
        }
        cpu.ExecuteInstruction();
        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        if (model == M68kCpuModel.M68040)
        {
            Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
            Assert.Equal(mmu ? 0x0605u : 0x0205u, bus.Peek(frame + 12, 2));
        }
        else
        {
            Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
            Assert.Equal(mmu ? 0x03c50100u : 0x03c50020u, bus.Peek(frame + 12, 4));
        }
        Assert.DoesNotContain(bus.Accesses, a => a.Address == (mmu ? 0x9000u : 0x2000u));
        Assert.Equal(mmu ? 0 : 1, bus.Rejected.Count);
    }

    [Fact]
    public void Cas2LongChecksBothOperandsInReadOrder()
    {
        var bus = NewBus(0x0efc, 0x8080); // CAS2.L D0:D1,D2:D3,(A0):(A1)
        bus.Initialize(0x1004, 0x90c14e71, 4);
        bus.Initialize(0x4408, 0x9005, 4);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = 0x2000;
        cpu.State.A[1] = 0x3000;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x0605u, bus.Peek(frame + 12, 2));
        Assert.Equal(0x2000u, bus.Peek(frame + 20, 4));
        Assert.Single(bus.Accesses, a => !a.Write && a.Address == 0xb000);
        Assert.DoesNotContain(bus.Accesses, a => a.Address == 0x9000 || (a.Write && a.Address == 0xb000));
    }

    private static FaultBus NewBus(ushort opcode, ushort following)
    {
        var bus = new FaultBus();
        bus.Initialize(0x1000, (uint)opcode << 16 | following, 4);
        bus.Initialize(0x1004, 0x4e714e71, 4);
        bus.Initialize(8, 0x6000, 4);
        bus.Initialize(0x6000, 0x4e714e71, 4);
        bus.Initialize(0x4000, 0x4202, 4);
        bus.Initialize(0x4200, 0x4402, 4);
        bus.Initialize(0x4400, 1, 4);
        bus.Initialize(0x4408, 0x9001, 4);
        bus.Initialize(0x440c, 0xb001, 4);
        bus.Initialize(0x441c, 0x7001, 4);
        return bus;
    }

    private static IM68kCore Create(FaultBus bus, M68kCpuModel model, bool paged)
    {
        var cpu = M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset(0x1000, 0x8000);
        if (paged)
        {
            cpu.State.M68040Mmu.SupervisorRootPointer = 0x4000;
            cpu.State.M68040Mmu.InstructionTransparentTranslation0 = 0xa000;
            cpu.State.M68040Mmu.TranslationControl = 0x8000;
        }
        bus.Accesses.Clear();
        return cpu;
    }
}
