/* Copyright (C) 2026 Ilkka Lehtoranta. SPDX-License-Identifier: MIT */
using Copper68k.Tests.Synthetic;
using CopperFloat;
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

    [Theory]
    [InlineData(0x4ffdu, false, false)]
    [InlineData(0x4ffeu, false, false)]
    [InlineData(0x4fffu, false, false)]
    [InlineData(0x4ffdu, true, false)]
    [InlineData(0x4ffeu, true, false)]
    [InlineData(0x4fffu, true, false)]
    [InlineData(0x4ffeu, false, true)]
    [InlineData(0x4ffdu, true, true)]
    public void TransparentSplitReadFaultRetainsTheWholeOperand(uint address, bool firstPage, bool moves)
    {
        const uint value = 0x12345678;
        ushort opcode = moves ? (ushort)0x0e98 : (ushort)0x2018; // MOVES.L or MOVE.L (A0)+,D0
        uint nextPc = moves ? 0x1004u : 0x1002u;
        var bus = NewBus(opcode, moves ? (ushort)0 : (ushort)0x4e71);
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        bus.Initialize(address, value, 4);
        bus.Arm(firstPage ? 0x4fffu : 0x5000u, M68kBusAccessKind.CpuDataRead);
        using var cpu = Create(bus, M68kCpuModel.M68040, false);
        cpu.State.M68040Mmu.DataTransparentTranslation0 = 0x0000c000;
        cpu.State.SourceFunctionCode = 1; // MOVES uses user data even in supervisor mode.
        cpu.State.A[0] = address;
        cpu.State.D[0] = 0xfedcba98;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Equal(address, cpu.State.A[0]);
        Assert.Equal(0xfedcba98u, cpu.State.D[0]);
        var rejected = Assert.Single(bus.Rejected);
        Assert.InRange(rejected.Address, address, address + 3);
        Assert.InRange(rejected.Width, 1, 2);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(address, bus.Peek(frame + 20, 4));
        Assert.Equal(moves ? 0x0101u : 0x0105u, bus.Peek(frame + 12, 2));

        cpu.ExecuteInstruction(); // RTE retries the original operand.
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(nextPc, cpu.State.ProgramCounter);
        Assert.Equal(address + 4, cpu.State.A[0]);
        Assert.Equal(value, cpu.State.D[0]);
    }

    [Fact]
    public void TransparentSplitRtePcFaultRetainsTheWholeValidationRead()
    {
        const uint stack = 0x4ffc;
        const uint resume = 0x6100;
        var bus = NewBus(0x4e73, 0x4e71); // RTE
        bus.Initialize(0x6000, 0x4e73, 2);
        bus.Initialize(resume, 0x4e71, 2);
        bus.Initialize(stack, 0x2000, 2);
        bus.Initialize(stack + 2, resume, 4);
        bus.Initialize(stack + 6, 0, 2);
        bus.Arm(0x5000, M68kBusAccessKind.CpuDataRead);
        using var cpu = Create(bus, M68kCpuModel.M68040, false);
        cpu.State.M68040Mmu.DataTransparentTranslation0 = 0x0000c000;
        cpu.State.SetActiveStackPointer(stack);

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        var rejected = Assert.Single(bus.Rejected);
        Assert.Equal((0x5000u, 2), (rejected.Address, rejected.Width));
        uint frame = cpu.State.A[7];
        Assert.Equal(stack - 60, frame);
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x0105u, bus.Peek(frame + 12, 2));
        Assert.Equal(stack + 2, bus.Peek(frame + 20, 4));
        Assert.Equal(0x2000u, bus.Peek(stack, 2));
        Assert.Equal(resume, bus.Peek(stack + 2, 4));

        cpu.ExecuteInstruction(); // Return to RTE without consuming its original frame.
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(stack, cpu.State.A[7]);
        cpu.ExecuteInstruction();
        Assert.Equal(resume, cpu.State.ProgramCounter);
        Assert.Equal(stack + 8, cpu.State.A[7]);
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
    [InlineData(0x2ffdu, 0x78123456u, false)]
    [InlineData(0x2ffeu, 0x56781234u, false)]
    [InlineData(0x2fffu, 0x34567812u, false)]
    [InlineData(0x2ffdu, 0x78123456u, true)]
    [InlineData(0x2ffeu, 0x56781234u, true)]
    [InlineData(0x2fffu, 0x34567812u, true)]
    public void SplitMoveLongBusFaultRetainsTheWholeWriteback(uint address, uint alignedData, bool firstPage)
    {
        var bus = NewBus(0x20c0, 0x4e71); // MOVE.L D0,(A0)+
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = address;
        cpu.State.D[0] = 0x12345678;
        uint firstPhysical = 0x9000 + (address & 0xfff);
        bus.Arm(firstPage ? firstPhysical : 0xb000u, M68kBusAccessKind.CpuDataWrite);
        cpu.State.StatusRegister |= 0x1f;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Single(bus.Rejected);
        int firstPageBytes = (int)(0x3000 - address);
        Assert.Equal(firstPage ? 0u : 0x12345678u >> ((4 - firstPageBytes) * 8),
            bus.Peek(firstPhysical, firstPageBytes));
        Assert.Equal(0u, bus.Peek(0xb000, 4));
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(address, bus.Peek(frame + 20, 4));
        uint wb1s = bus.Peek(frame + 18, 2);
        uint wb1a = bus.Peek(frame + 40, 4);
        uint wb1d = bus.Peek(frame + 44, 4);
        Assert.True(wb1s == 0x85 && wb1a == address && wb1d == alignedData,
            $"WB1S={wb1s:X4} WB1A={wb1a:X8} WB1D={wb1d:X8}");
        Assert.Equal(0x1002u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x10u, bus.Peek(frame, 2) & 0x1f);
        Assert.Equal(0x0005u, bus.Peek(frame + 12, 2));
        Assert.Equal(address + 4, cpu.State.A[0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SplitAddLongBusFaultRetainsCompletedFlagsAndFullWriteback(bool firstPage)
    {
        var bus = NewBus(0xd198, 0x4e71); // ADD.L D0,(A0)+
        bus.Initialize(0x9ffe, 0x7fff, 2);
        bus.Initialize(0xb000, 0xffff, 2);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.D[0] = 1;
        cpu.State.A[0] = 0x2ffe;
        bus.Arm(firstPage ? 0x9ffeu : 0xb000u, M68kBusAccessKind.CpuDataWrite);

        cpu.ExecuteInstruction();

        Assert.Single(bus.Rejected);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(firstPage ? 0x7fffu : 0x8000u, bus.Peek(0x9ffe, 2));
        Assert.Equal(0xffffu, bus.Peek(0xb000, 2));
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x1002u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x0au, bus.Peek(frame, 2) & 0x1f);
        Assert.Equal(0x0005u, bus.Peek(frame + 12, 2));
        Assert.Equal(0x85u, bus.Peek(frame + 18, 2));
        Assert.Equal(0x2ffeu, bus.Peek(frame + 20, 4));
        Assert.Equal(0x2ffeu, bus.Peek(frame + 40, 4));
        Assert.Equal(0x00008000u, bus.Peek(frame + 44, 4));
        Assert.Equal(0x3002u, cpu.State.A[0]);
    }

    [Theory]
    [InlineData(0x3000u, false, false)]
    [InlineData(0x3001u, true, false)]
    [InlineData(0x3003u, false, true)]
    [InlineData(0x2ffeu, false, false)]
    [InlineData(0x2fffu, false, true)]
    public void Mc68040MoveLongPageWriteFaultRetainsOperandForGuestCompletion(
        uint destination, bool writeProtected, bool predecrement)
    {
        const uint value = 0x82345678;
        var bus = NewBus(predecrement ? (ushort)0x2318 : (ushort)0x22d8, 0x7e55); // MOVE.L (A0)+,-(A1)/(A1)+; MOVEQ #$55,D7
        InstallWb2LongHandler(bus);
        bus.Initialize(0x9000, value, 4);
        bus.Initialize(0x440c, writeProtected ? 0xb005u : 0, 4);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = 0x2000;
        cpu.State.A[1] = predecrement ? destination + 4 : destination;
        cpu.State.StatusRegister |= 0x17;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Empty(bus.Rejected);
        Assert.DoesNotContain(bus.Accesses, access => access.Write && unchecked(access.Address - 0xb000) < 8);
        Assert.Equal(0x2004u, cpu.State.A[0]);
        Assert.Equal(predecrement ? destination : destination + 4, cpu.State.A[1]);
        Assert.Equal(0x18, cpu.State.StatusRegister & 0x1f);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x1002u, bus.Peek(frame + 2, 4));
        Assert.Equal(destination < 0x3000 ? 0x0c05u : 0x0405u, bus.Peek(frame + 12, 2));
        Assert.Equal(0u, bus.Peek(frame + 14, 2)); // WB3S
        Assert.Equal(0x85u, bus.Peek(frame + 16, 2)); // WB2S
        Assert.Equal(0u, bus.Peek(frame + 18, 2)); // WB1S
        Assert.Equal(destination, bus.Peek(frame + 20, 4));
        Assert.Equal(destination, bus.Peek(frame + 32, 4));
        Assert.Equal(value, bus.Peek(frame + 36, 4));

        bus.Initialize(0x440c, 0xb001, 4);
        cpu.State.M68040Mmu.Flush();
        cpu.ExecuteInstruction(); // Read WB2A.
        cpu.ExecuteInstruction(); // Write WB2D to the repaired page.
        cpu.ExecuteInstruction(); // RTE.
        Assert.Equal(0x1002u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction(); // Following sentinel.
        Assert.Equal(0x55u, cpu.State.D[7]);
        Assert.Equal(0x8000u, cpu.State.A[7]);
        Assert.Equal(0x2004u, cpu.State.A[0]);
        Assert.Equal(predecrement ? destination : destination + 4, cpu.State.A[1]);
        Assert.Single(bus.Accesses.Where(access => !access.Write && access.Address == 0x9000));
        uint restored = 0;
        for (uint offset = 0; offset < 4; offset++)
        {
            uint logical = destination + offset;
            uint physical = logical < 0x3000 ? logical + 0x7000u : logical + 0x8000u;
            restored = (restored << 8) | bus.Peek(physical, 1);
        }
        Assert.Equal(value, restored);
    }

    [Theory]
    [InlineData(0x0691)] // ADDI.L #1,(A1)
    [InlineData(0x0699)] // ADDI.L #1,(A1)+
    [InlineData(0x06a9)] // ADDI.L #1,0(A1)
    [InlineData(0x0491)] // SUBI.L #1,(A1)
    [InlineData(0x04a9)] // SUBI.L #1,0(A1)
    public void Mc68040ImmediateArithmeticLongPageWriteFaultKeepsResultAndFlags(ushort opcode)
    {
        bool subtract = (opcode & 0x0200) == 0;
        var input = subtract ? 0x80000000u : 0x7fffffffu;
        var result = subtract ? 0x7fffffffu : 0x80000000u;
        uint nextPc = (opcode & 0x0038) == 0x28 ? 0x1008u : 0x1006u;
        var bus = NewBus(opcode, 0x0000);
        bus.Initialize(0x1004, 0x00010000, 4);
        bus.Initialize(nextPc, 0x4e71, 2);
        InstallWb2LongHandler(bus);
        bus.Initialize(0xb000, input, 4);
        bus.Initialize(0x440c, 0xb005, 4);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[1] = 0x3000;

        cpu.ExecuteInstruction();

        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Equal(input, bus.Peek(0xb000, 4));
        uint frame = cpu.State.A[7];
        Assert.Equal(nextPc, bus.Peek(frame + 2, 4));
        Assert.Equal(subtract ? 2u : 0x0au, bus.Peek(frame, 2) & 0x1f); // V, and N for ADDI.
        Assert.Equal(0x85u, bus.Peek(frame + 16, 2));
        Assert.Equal(result, bus.Peek(frame + 36, 4));

        bus.Initialize(0x440c, 0xb001, 4);
        cpu.State.M68040Mmu.Flush();
        for (int instruction = 0; instruction < 3; instruction++)
            cpu.ExecuteInstruction();

        Assert.Equal(nextPc, cpu.State.ProgramCounter);
        Assert.Equal(result, bus.Peek(0xb000, 4));
        Assert.Equal(opcode == 0x0699 ? 0x3004u : 0x3000u, cpu.State.A[1]);
        Assert.Single(bus.Accesses.Where(access => !access.Write && access.Address == 0xb000));
    }

    private static void InstallWb2LongHandler(FaultBus bus) => InstallLongWritebackHandler(bus, 32);

    private static void InstallLongWritebackHandler(FaultBus bus, uint slotOffset)
    {
        bus.Initialize(0x6000, 0x246f0000 | slotOffset, 4); // MOVEA.L WBA(A7),A2
        bus.Initialize(0x6004, 0x24af0000 | (slotOffset + 4), 4); // MOVE.L WBD(A7),(A2)
        bus.Initialize(0x6008, 0x4e73, 2); // RTE
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void SplitCallReturnAddressUsesWb1OrWb2(bool pageFault, bool relative)
    {
        uint returnAddress = relative ? 0x1004u : 0x1002u;
        var bus = relative ? NewBus(0x6100, 0x50fe) : NewBus(0x4e90, 0x4e71); // BSR.W $6100 or JSR (A0).
        if (pageFault)
            InstallWb2LongHandler(bus);
        else
            bus.Initialize(0x6000, 0x4e73, 2); // RTE
        bus.Initialize(0x6100, 0x4e75, 2); // RTS
        bus.Initialize(0x9ffe, 0xabcd, 2);
        bus.Initialize(0xb000, 0x1234, 2);
        if (pageFault)
            bus.Initialize(0x440c, 0xb005, 4);
        else
            bus.Arm(0xb000, M68kBusAccessKind.CpuDataWrite);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.M68040Mmu.UserRootPointer = cpu.State.M68040Mmu.SupervisorRootPointer;
        cpu.State.M68040Mmu.InstructionTransparentTranslation0 = 0xc000;
        cpu.State.SetUserStackPointer(0x3002);
        cpu.State.StatusRegister &= unchecked((ushort)~M68kCpuState.Supervisor);
        cpu.State.A[0] = 0x6100;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Equal(pageFault ? 0 : 1, bus.Rejected.Count);
        Assert.Equal(0u, bus.Peek(0x9ffe, 2));
        Assert.Equal(0x1234u, bus.Peek(0xb000, 2));
        Assert.Equal(0x2ffeu, cpu.State.UserStackPointer);
        const uint frame = 0x7fc4;
        Assert.Equal(frame, cpu.State.A[7]);
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x2ffeu, bus.Peek(frame + 20, 4));
        Assert.Equal(0x6100u, bus.Peek(frame + 2, 4));
        Assert.Equal(pageFault ? 0x0c01u : 0x0001u, bus.Peek(frame + 12, 2));
        Assert.Equal(pageFault ? 0u : 0x81u, bus.Peek(frame + 18, 2));
        if (pageFault)
        {
            Assert.Equal(0x81u, bus.Peek(frame + 16, 2));
            Assert.Equal(0x2ffeu, bus.Peek(frame + 32, 4));
            Assert.Equal(returnAddress, bus.Peek(frame + 36, 4));
            bus.Initialize(0x440c, 0xb001, 4);
            cpu.State.M68040Mmu.Flush();
            cpu.ExecuteInstruction(); // Read WB2A.
            cpu.ExecuteInstruction(); // Complete WB2.
        }
        else
        {
            Assert.Equal(0x2ffeu, bus.Peek(frame + 40, 4));
            Assert.Equal(returnAddress << 16, bus.Peek(frame + 44, 4));
            bus.Initialize(0xb000, returnAddress, 2); // Guest completes WB1.
        }

        cpu.ExecuteInstruction(); // RTE resumes at the call target.
        Assert.Equal(0x6100u, cpu.State.ProgramCounter);
        Assert.Equal(0x2ffeu, cpu.State.A[7]);
        Assert.Equal(returnAddress, bus.Peek(0xb000, 2));
        cpu.ExecuteInstruction(); // RTS consumes the return address.
        Assert.Equal(returnAddress, cpu.State.ProgramCounter);
        Assert.Equal(0x3002u, cpu.State.A[7]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SplitPeaAndLinkTranslationFaultCommitsStackAndRetainsWb2(bool link)
    {
        const uint oldFramePointer = 0x3456789a;
        uint nextPc = link ? 0x1004u : 0x1002u;
        uint updatedStack = link ? 0x2fdeu : 0x2ffeu;
        var bus = NewBus(link ? (ushort)0x4e56 : (ushort)0x4857, link ? (ushort)0xffe0 : (ushort)0x4e71);
        InstallWb2LongHandler(bus);
        bus.Initialize(0x9ffe, 0xabcd, 2);
        bus.Initialize(0xb000, 0x1234, 2);
        bus.Initialize(0x440c, 0xb005, 4);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.M68040Mmu.UserRootPointer = cpu.State.M68040Mmu.SupervisorRootPointer;
        cpu.State.M68040Mmu.InstructionTransparentTranslation0 = 0xc000;
        cpu.State.SetUserStackPointer(0x3002);
        cpu.State.StatusRegister &= unchecked((ushort)~M68kCpuState.Supervisor);
        cpu.State.A[6] = oldFramePointer;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Empty(bus.Rejected);
        Assert.Equal(link ? 0x3456u : 0u, bus.Peek(0x9ffe, 2));
        Assert.Equal(0x1234u, bus.Peek(0xb000, 2));
        Assert.Equal(updatedStack, cpu.State.UserStackPointer);
        Assert.Equal(link ? 0x2ffeu : oldFramePointer, cpu.State.A[6]);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(nextPc, bus.Peek(frame + 2, 4));
        Assert.Equal(0x0c01u, bus.Peek(frame + 12, 2));
        Assert.Equal(0x81u, bus.Peek(frame + 16, 2));
        Assert.Equal(0u, bus.Peek(frame + 18, 2));
        Assert.Equal(0x2ffeu, bus.Peek(frame + 20, 4));
        Assert.Equal(0x2ffeu, bus.Peek(frame + 32, 4));
        Assert.Equal(link ? oldFramePointer : 0x3002u, bus.Peek(frame + 36, 4));

        bus.Initialize(0x440c, 0xb001, 4);
        cpu.State.M68040Mmu.Flush();
        cpu.ExecuteInstruction(); // Read WB2A.
        cpu.ExecuteInstruction(); // Complete WB2.
        cpu.ExecuteInstruction(); // RTE.
        Assert.Equal(nextPc, cpu.State.ProgramCounter);
        Assert.Equal(updatedStack, cpu.State.A[7]);
        Assert.Equal(link ? 0x2ffeu : oldFramePointer, cpu.State.A[6]);
        Assert.Equal(link ? 0x789au : 0x3002u, bus.Peek(0xb000, 2));
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, 0x4e5e, false)]
    [InlineData(M68kCpuModel.M68040, 0x4e5e, true)]
    [InlineData(M68kCpuModel.M68040, 0x4e77, false)]
    [InlineData(M68kCpuModel.M68040, 0x4e77, true)]
    [InlineData(M68kCpuModel.M68060, 0x4e5e, false)]
    [InlineData(M68kCpuModel.M68060, 0x4e5e, true)]
    [InlineData(M68kCpuModel.M68060, 0x4e77, false)]
    [InlineData(M68kCpuModel.M68060, 0x4e77, true)]
    public void SplitUnlinkAndRtrReadFaultRestartsWithOriginalStack(M68kCpuModel model, ushort opcode, bool pageFault)
    {
        const uint operandAddress = 0x2ffe;
        const uint returnTarget = 0x6100;
        const ushort originalCcr = 0x15;
        const ushort restoredCcr = 0x1b;
        bool unlink = opcode == 0x4e5e;
        uint initialStack = unlink ? 0x2000u : operandAddress - 2;
        var bus = NewBus(opcode, 0x4e71); // UNLK A6 or RTR
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        bus.Initialize(returnTarget, 0x4e71, 2);
        bus.Initialize(0x9ffc, 0xa700u | restoredCcr, 2);
        bus.Initialize(0x9ffe, unlink ? 0x1234u : returnTarget >> 16, 2);
        bus.Initialize(0xb000, unlink ? 0x5678u : returnTarget & 0xffff, 2);
        if (pageFault)
            bus.Initialize(0x440c, 0, 4);
        else
            bus.Arm(0xb000, M68kBusAccessKind.CpuDataRead);

        using var cpu = Create(bus, model, true);
        cpu.State.M68040Mmu.UserRootPointer = cpu.State.M68040Mmu.SupervisorRootPointer;
        cpu.State.M68040Mmu.InstructionTransparentTranslation0 = 0xc000;
        cpu.State.SetUserStackPointer(initialStack);
        cpu.State.StatusRegister = originalCcr;
        cpu.State.A[6] = operandAddress;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Equal(initialStack, cpu.State.UserStackPointer);
        Assert.Equal(operandAddress, cpu.State.A[6]);
        Assert.Equal(pageFault ? 0 : 1, bus.Rejected.Count);
        uint frame = cpu.State.A[7];
        Assert.Equal((uint)originalCcr, bus.Peek(frame, 2));
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        bool is040 = model == M68kCpuModel.M68040;
        Assert.Equal(is040 ? 0x7008u : 0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(operandAddress, bus.Peek(frame + (is040 ? 20u : 8u), 4));
        var acceptedReads = new List<(uint Address, int Width)>();
        if (!unlink)
            acceptedReads.Add((0x9ffc, 2)); // RTR reads the CCR before the PC.
        acceptedReads.Add((0x9ffe, 2));
        if (is040)
            acceptedReads.Add((0x9ffe, 2)); // The 040 repeats the first page fragment.
        Assert.Equal(acceptedReads,
            bus.Accesses.Where(access => !access.Write && access.Kind == M68kBusAccessKind.CpuDataRead &&
                access.Address is >= 0x9ffc and <= 0xb000).Select(access => (access.Address, access.Width)));

        if (pageFault)
        {
            bus.Initialize(0x440c, 0xb001, 4);
            cpu.State.M68040Mmu.Flush();
        }
        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(initialStack, cpu.State.A[7]);
        Assert.Equal(originalCcr, cpu.State.StatusRegister);
        cpu.ExecuteInstruction();
        Assert.Equal(unlink ? 0x1002u : returnTarget, cpu.State.ProgramCounter);
        Assert.Equal(operandAddress + 4, cpu.State.A[7]);
        Assert.Equal(unlink ? 0x12345678u : operandAddress, cpu.State.A[6]);
        Assert.Equal(unlink ? originalCcr : restoredCcr, cpu.State.StatusRegister);
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, false, true)]
    [InlineData(M68kCpuModel.M68040, true, true)]
    [InlineData(M68kCpuModel.M68060, false, true)]
    [InlineData(M68kCpuModel.M68060, true, true)]
    [InlineData(M68kCpuModel.M68060, true, false)]
    public void FmoveSingleFaultPreservesModelSpecificContinuation(M68kCpuModel model, bool write, bool translationFault)
    {
        const uint oldFpiar = 0x1920;
        const uint oldFpsr = 0x08000408;
        const uint bits = 0x3fc00000; // 1.5
        uint data = translationFault ? 0x2ffeu : 0x4200u;
        uint initialAddress = write ? data + 4 : data;
        var fp = ExtF80Math.FromBinary32Bits(bits).Value;
        var bus = NewBus(write ? (ushort)0xf220 : (ushort)0xf218, write ? (ushort)0x6400 : (ushort)0x4400);
        bool writeback = model == M68kCpuModel.M68040 && write && translationFault;
        if (writeback)
            InstallWb2LongHandler(bus);
        else
            bus.Initialize(0x6000, 0x4e73, 2); // RTE
        if (translationFault)
        {
            bus.Initialize(0x9ffe, write ? 0u : bits >> 16, 2);
            bus.Initialize(0xb000, 0, 2);
            bus.Initialize(0x440c, 0, 4);
        }
        else
        {
            bus.Initialize(data, 0, 4);
            bus.Arm(data, M68kBusAccessKind.CpuDataWrite);
        }

        using var cpu = Create(bus, model, translationFault);
        cpu.State.A[0] = initialAddress;
        var fpu = cpu.State.M68040Fpu;
        fpu.Fpiar = oldFpiar;
        fpu.Fpsr = oldFpsr;
        fpu.FP[0] = write ? fp : ExtF80.PositiveZero;
        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Equal(translationFault ? 0 : 1, bus.Rejected.Count);
        uint frame = cpu.State.A[7];
        bool is040 = model == M68kCpuModel.M68040;
        Assert.Equal(is040 ? 0x7008u : 0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(writeback ? 0x1004u : 0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(data, bus.Peek(frame + (is040 ? 20u : 8u), 4));
        Assert.Equal(writeback ? data : initialAddress, cpu.State.A[0]);
        Assert.Equal(writeback ? 0x1000u : oldFpiar, fpu.Fpiar);
        Assert.Equal(writeback ? 0x08000008u : oldFpsr, fpu.Fpsr);
        Assert.Equal(writeback, fpu.HasExecutedNonConditionalInstruction);
        Assert.Equal(write ? fp : ExtF80.PositiveZero, fpu.FP[0]);

        if (translationFault)
        {
            bus.Initialize(0x440c, 0xb001, 4);
            cpu.State.M68040Mmu.Flush();
        }
        if (writeback)
        {
            Assert.Equal(0x85u, bus.Peek(frame + 16, 2));
            Assert.Equal(data, bus.Peek(frame + 32, 4));
            Assert.Equal(bits, bus.Peek(frame + 36, 4));
            cpu.ExecuteInstruction(); // Read WB2A.
            cpu.ExecuteInstruction(); // Complete WB2.
        }
        cpu.ExecuteInstruction(); // RTE
        if (!writeback)
        {
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            cpu.ExecuteInstruction();
        }
        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(write ? data : data + 4, cpu.State.A[0]);
        Assert.Equal(0x1000u, fpu.Fpiar);
        Assert.Equal(fp, fpu.FP[0]);
        uint stored = translationFault ? (bus.Peek(0x9ffe, 2) << 16) | bus.Peek(0xb000, 2) : bus.Peek(data, 4);
        Assert.Equal(bits, stored);
    }

    [Theory]
    [InlineData(false, false, 0x2000u, 0x2000u, 4, 0x01650020u, true)]
    [InlineData(false, false, 0x2000u, 0x2004u, 4, 0x01650020u, true)]
    [InlineData(true,  false, 0x2000u, 0x2000u, 4, 0x00e50010u, true)]
    [InlineData(true,  false, 0x2000u, 0x2004u, 4, 0x00e50010u, true)]
    [InlineData(false, false, 0x2ffcu, 0x3000u, 4, 0x09650020u, true)]
    [InlineData(true,  false, 0x2ffcu, 0x3000u, 4, 0x08e50010u, true)]
    [InlineData(false, false, 0x2ffeu, 0x3000u, 2, 0x09650020u, true)]
    [InlineData(true,  false, 0x2ffeu, 0x3000u, 2, 0x08e50010u, true)]
    [InlineData(false, true,  0x2ffcu, 0x3000u, 0, 0x09650400u, true)]
    [InlineData(true,  true,  0x2ffcu, 0x3000u, 0, 0x08e50400u, true)]
    [InlineData(false, true,  0x3000u, 0x3000u, 0, 0x01650400u, true)]
    [InlineData(true,  true,  0x3000u, 0x3000u, 0, 0x00e50400u, true)]
    [InlineData(false, false, 0x2000u, 0x2004u, 4, 0x01650020u, false)]
    [InlineData(true,  false, 0x2000u, 0x2004u, 4, 0x00e50010u, false)]
    public void Mc68060FmoveDoubleFaultReportsOriginalOperandAndRetries(
        bool write, bool missingPage, uint address, uint faultAddress, int faultWidth, uint expectedStatus, bool autoUpdate)
    {
        const ulong bits = 0x3ff8_1234_5678_9abc;
        var value = ExtF80Math.FromBinary64Bits(bits).Value;
        var initialAddress = write && autoUpdate ? address + 8 : address;
        ushort opcode = autoUpdate ? (write ? (ushort)0xf220 : (ushort)0xf218) : (ushort)0xf210;
        var bus = NewBus(opcode, write ? (ushort)0x7400 : (ushort)0x5400);
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        for (uint offset = 0; offset < 8; offset++)
            bus.Initialize(Physical(address + offset), write ? 0u : ValueByte(offset), 1);
        var kind = write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead;
        if (missingPage)
            bus.Initialize(0x440c, 0, 4);
        else
            bus.Arm(Physical(faultAddress), kind);

        using var cpu = Create(bus, M68kCpuModel.M68060, true);
        cpu.State.A[0] = initialAddress;
        var fpu = cpu.State.M68040Fpu;
        fpu.Fpiar = 0x1920;
        fpu.Fpsr = 0x08000408;
        fpu.FP[0] = write ? value : ExtF80.PositiveZero;

        cpu.ExecuteInstruction();

        if (missingPage)
            Assert.Empty(bus.Rejected);
        else
        {
            var rejected = Assert.Single(bus.Rejected);
            Assert.Equal((Physical(faultAddress), faultWidth, kind), (rejected.Address, rejected.Width, rejected.Kind));
        }
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(address, bus.Peek(frame + 8, 4));
        Assert.Equal(expectedStatus, bus.Peek(frame + 12, 4));
        Assert.Equal(initialAddress, cpu.State.A[0]);
        Assert.Equal(0x1920u, fpu.Fpiar);
        Assert.Equal(0x08000408u, fpu.Fpsr);
        Assert.Equal(write ? value : ExtF80.PositiveZero, fpu.FP[0]);

        if (missingPage)
        {
            bus.Initialize(0x440c, 0xb001, 4);
            cpu.State.M68040Mmu.Flush();
        }
        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(!write && autoUpdate ? address + 8 : address, cpu.State.A[0]);
        Assert.Equal(0x1000u, fpu.Fpiar);
        Assert.Equal(value, fpu.FP[0]);
        for (uint offset = 0; offset < 8; offset++)
            Assert.Equal(ValueByte(offset), bus.Peek(Physical(address + offset), 1));

        static uint Physical(uint logical) => logical + (logical < 0x3000 ? 0x7000u : 0x8000u);
        static uint ValueByte(uint offset) => (byte)(bits >> (int)((7 - offset) * 8));
    }

    [Fact]
    public void FmoveWithPendingOverflowContinuesAfterSecondPageWriteback()
    {
        var bus = NewBus(0xf220, 0x6400); // FMOVE.S FP0,-(A0)
        InstallWb2LongHandler(bus);
        bus.Initialize(53 * 4, 0x6100, 4);
        bus.Initialize(0x6100, 0x4e73, 2);
        bus.Initialize(0x440c, 0, 4);
        bus.Initialize(0xb000, 0xbeef, 2);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = 0x3002;
        cpu.State.M68040Fpu.FP[0] = ExtF80.FromBits(0x7ffe, ulong.MaxValue);

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x1004u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x8c05u, bus.Peek(frame + 12, 2)); // CP, MA and ATC
        Assert.Equal(0x85u, bus.Peek(frame + 16, 2));
        Assert.Equal(0u, bus.Peek(frame + 18, 2));
        Assert.Equal(0x2ffeu, bus.Peek(frame + 8, 4));
        Assert.Equal(0x2ffeu, bus.Peek(frame + 32, 4));
        Assert.Equal(0x7f800000u, bus.Peek(frame + 36, 4));
        Assert.NotNull(cpu.State.M68040PendingFpuExceptions.Find(3));
        Assert.Equal(0x2ffeu, cpu.State.A[0]);
        Assert.Equal(0x7f80u, bus.Peek(0x9ffe, 2));
        Assert.Equal(0xbeefu, bus.Peek(0xb000, 2));

        bus.Initialize(0x440c, 0xb001, 4);
        cpu.State.M68040Mmu.Flush();
        cpu.ExecuteInstruction(); // Read WB2A.
        cpu.ExecuteInstruction(); // Complete WB2.
        cpu.ExecuteInstruction(); // RTE delivers the pending FPU exception.
        Assert.Equal(53, cpu.State.LastExceptionVector);
        Assert.Equal(0x6100u, cpu.State.ProgramCounter);
        Assert.Equal(0x2ffeu, cpu.State.A[0]);
        Assert.Equal(0u, bus.Peek(0xb000, 2));
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, false, false)]
    [InlineData(M68kCpuModel.M68040, false, true)]
    [InlineData(M68kCpuModel.M68040, true, true)]
    [InlineData(M68kCpuModel.M68060, false, false)]
    [InlineData(M68kCpuModel.M68060, false, true)]
    [InlineData(M68kCpuModel.M68060, true, false)]
    [InlineData(M68kCpuModel.M68060, true, true)]
    public void FmovemLongwordFaultLeavesAddressRegisterReadyForRetry(
        M68kCpuModel model, bool write, bool translationFault)
    {
        uint data = translationFault ? 0x2ff0u : 0x4200u;
        uint originalAddress = write ? data + 24 : data;
        uint faultAddress = data + 16;
        var lowerSlot = ExtF80.FromBits(0x3fff, 0x8123456789abcdef);
        var upperSlot = ExtF80.FromBits(0x4000, 0x823456789abcdef0);
        uint[] words = [0x3fff0000, 0x81234567, 0x89abcdef, 0x40000000, 0x82345678, 0x9abcdef0];
        var bus = NewBus(write ? (ushort)0xf220 : (ushort)0xf218, write ? (ushort)0xe0c0 : (ushort)0xd0c0);
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        for (int n = 0; n < words.Length; n++)
            bus.Initialize(Physical(data + (uint)n * 4), write ? 0u : words[n], 4);
        if (translationFault)
            bus.Initialize(0x440c, 0, 4);
        else
            bus.Arm(faultAddress, write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead);
        using var cpu = Create(bus, model, translationFault);
        cpu.State.A[0] = originalAddress;
        var fpu = cpu.State.M68040Fpu;
        fpu.FP[0] = fpu.FP[1] = ExtF80.PositiveZero;
        fpu.FP[6] = lowerSlot;
        fpu.FP[7] = upperSlot;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Equal(translationFault ? 0 : 1, bus.Rejected.Count);
        uint frame = cpu.State.A[7];
        bool is040 = model == M68kCpuModel.M68040;
        Assert.Equal(is040 ? 0x7008u : 0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(faultAddress, bus.Peek(frame + (is040 ? 20u : 8u), 4));
        Assert.Equal(originalAddress, cpu.State.A[0]);
        if (write)
        {
            Assert.Equal(words[3], bus.Peek(Physical(data + 12), 4));
            Assert.Equal(0u, bus.Peek(Physical(data), 4));
            Assert.Equal(0u, bus.Peek(Physical(faultAddress), 4));
        }
        else
        {
            Assert.Equal(lowerSlot, fpu.FP[0]);
            Assert.Equal(ExtF80.PositiveZero, fpu.FP[1]);
        }

        if (translationFault)
        {
            bus.Initialize(0x440c, 0xb001, 4);
            cpu.State.M68040Mmu.Flush();
        }
        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(originalAddress, cpu.State.A[0]);
        cpu.ExecuteInstruction();
        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(write ? data : data + 24, cpu.State.A[0]);
        if (write)
            Assert.Equal(words, Enumerable.Range(0, words.Length).Select(n => bus.Peek(Physical(data + (uint)n * 4), 4)));
        else
        {
            Assert.Equal(lowerSlot, fpu.FP[0]);
            Assert.Equal(upperSlot, fpu.FP[1]);
        }

        uint Physical(uint address) => translationFault ? address + (address < 0x3000 ? 0x7000u : 0x8000u) : address;
    }

    [Theory]
    [InlineData(0xf210, 0xf0a0, 0, 2, false, false)]
    [InlineData(0xf220, 0xe0a0, 7, 5, false, false)]
    [InlineData(0xf210, 0xe0a0, 7, 5, true, false)]
    [InlineData(0xf220, 0xf0a0, 0, 2, true, false)]
    [InlineData(0xf227, 0xe0a0, 7, 5, false, false)]
    [InlineData(0xf220, 0xe0a0, 7, 5, false, true)]
    public void FmovemLastPhysicalLongwordHasWriteback(
        ushort opcode, ushort command, int firstRegister, int lastRegister, bool reverseLongwords, bool traceFlow)
    {
        const uint address = 0x4200;
        bool predecrement = (opcode & 0x0038) == 0x0020;
        int addressRegister = opcode & 7;
        uint firstSlot = predecrement ? address + 12 : address;
        uint lastSlot = predecrement ? address : address + 12;
        uint faultAddress = lastSlot + 8;
        uint writeback = reverseLongwords ? (uint)(0x3ff0 + lastRegister) << 16 : 0x89abcde0u + (uint)lastRegister;
        var bus = NewBus(opcode, command); // FMOVEM.X FP register list to memory.
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        bus.Initialize(9 * 4, 0x6100, 4); // Trace vector.
        bus.Initialize(0x6100, 0x4e73, 2); // RTE
        bus.Arm(faultAddress, M68kBusAccessKind.CpuDataWrite);
        using var cpu = Create(bus, M68kCpuModel.M68040, false);
        uint initialAddress = predecrement ? address + 24 : address;
        if (addressRegister == 7)
            cpu.State.SetActiveStackPointer(initialAddress);
        else
            cpu.State.A[addressRegister] = initialAddress;
        if (traceFlow)
            cpu.State.StatusRegister |= 0x4000;
        for (int register = 0; register < 8; register++)
        {
            cpu.State.M68040Fpu.FP[register] = ExtF80.FromBits((ushort)(0x3ff0 + register),
                0x8123_4567_89ab_cde0UL + (uint)register);
        }

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        var rejected = Assert.Single(bus.Rejected);
        Assert.Equal((faultAddress, 4, M68kBusAccessKind.CpuDataWrite),
            (rejected.Address, rejected.Width, rejected.Kind));
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x1004u, bus.Peek(frame + 2, 4));
        Assert.Equal(traceFlow ? 0x2005u : 5u, bus.Peek(frame + 12, 2));
        Assert.Equal(traceFlow ? 0x1000u : 0u, bus.Peek(frame + 8, 4));
        Assert.Equal(0u, bus.Peek(frame + 14, 2));
        Assert.Equal(0u, bus.Peek(frame + 16, 2));
        Assert.Equal(0x85u, bus.Peek(frame + 18, 2));
        Assert.Equal(faultAddress, bus.Peek(frame + 20, 4));
        Assert.Equal(faultAddress, bus.Peek(frame + 40, 4));
        Assert.Equal(writeback, bus.Peek(frame + 44, 4));
        Assert.Equal(address, addressRegister == 7 ? frame + 60 : cpu.State.A[addressRegister]);
        Assert.Equal(0u, bus.Peek(faultAddress, 4));

        var accepted = new[] { firstSlot, firstSlot + 4, firstSlot + 8, lastSlot, lastSlot + 4 };
        Assert.Equal(accepted, WrittenOperandAddresses());
        bus.Initialize(faultAddress, writeback, 4); // Guest completes WB1.
        bus.Initialize(frame + 18, 0, 2);
        cpu.ExecuteInstruction(); // RTE
        if (traceFlow)
        {
            Assert.Equal(9, cpu.State.LastExceptionVector);
            Assert.Equal(0x6100u, cpu.State.ProgramCounter);
            uint traceFrame = cpu.State.A[7];
            Assert.Equal(0x1004u, bus.Peek(traceFrame + 2, 4));
            Assert.Equal(0x2024u, bus.Peek(traceFrame + 6, 2));
            Assert.Equal(0x1000u, bus.Peek(traceFrame + 8, 4));
            cpu.ExecuteInstruction();
        }
        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(address, cpu.State.A[addressRegister]);
        Assert.Equal(accepted, WrittenOperandAddresses());
        Assert.Equal(ExpectedWords(firstRegister), Enumerable.Range(0, 3).Select(word => bus.Peek(firstSlot + (uint)word * 4, 4)));
        Assert.Equal(ExpectedWords(lastRegister), Enumerable.Range(0, 3).Select(word => bus.Peek(lastSlot + (uint)word * 4, 4)));

        IEnumerable<uint> WrittenOperandAddresses() => bus.Accesses
            .Where(access => access.Write && unchecked(access.Address - address) < 24)
            .Select(access => access.Address);

        uint[] ExpectedWords(int register)
        {
            uint exponent = (uint)(0x3ff0 + register) << 16;
            uint low = 0x89abcde0u + (uint)register;
            return reverseLongwords ? [low, 0x81234567u, exponent] : [exponent, 0x81234567u, low];
        }
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(false, false, 1)]
    [InlineData(true, false, 2)]
    [InlineData(true, true, 1)]
    [InlineData(true, true, 2)]
    public void FmovemEarlierLongwordFaultReportsWritebackAndRestarts(bool paged, bool pageFault, int faultWord)
    {
        uint address = 0x3000u - (uint)faultWord * 4;
        const uint faultAddress = 0x3000;
        uint[] values = [0x3ff00000, 0x81234567, 0x89abcde0, 0x3ff20000, 0x81234567, 0x89abcde2];
        var bus = NewBus(0xf210, 0xf0a0); // FMOVEM.X FP0/FP2,(A0)
        InstallLongWritebackHandler(bus, pageFault ? 32u : 40u);
        if (pageFault)
            bus.Initialize(0x440c, 0, 4);
        else
            bus.Arm(Physical(faultAddress), M68kBusAccessKind.CpuDataWrite);
        using var cpu = Create(bus, M68kCpuModel.M68040, paged);
        uint[] operandAddresses = Enumerable.Range(0, values.Length).Select(i => Physical(address + (uint)i * 4)).ToArray();
        cpu.State.A[0] = address;
        cpu.State.M68040Fpu.FP[0] = ExtF80.FromBits(0x3ff0, 0x8123456789abcde0UL);
        cpu.State.M68040Fpu.FP[2] = ExtF80.FromBits(0x3ff2, 0x8123456789abcde2UL);

        cpu.ExecuteInstruction();

        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(address, cpu.State.A[0]);
        Assert.Equal(operandAddresses.Take(faultWord), OperandWrites());
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(pageFault ? 0x0405u : 5u, bus.Peek(frame + 12, 2));
        Assert.Equal(pageFault ? 0x85u : 0u, bus.Peek(frame + 16, 2));
        Assert.Equal(pageFault ? 0u : 0x85u, bus.Peek(frame + 18, 2));
        Assert.Equal(faultAddress, bus.Peek(frame + 20, 4));
        uint slot = pageFault ? 32u : 40u;
        Assert.Equal(faultAddress, bus.Peek(frame + slot, 4));
        Assert.Equal(values[faultWord], bus.Peek(frame + slot + 4, 4));
        if (pageFault)
        {
            Assert.Empty(bus.Rejected);
            bus.Initialize(0x440c, 0xb001, 4);
            cpu.State.M68040Mmu.Flush();
        }
        else
        {
            var rejected = Assert.Single(bus.Rejected);
            Assert.Equal((Physical(faultAddress), 4), (rejected.Address, rejected.Width));
        }

        cpu.ExecuteInstruction(); // Read the pending writeback address.
        cpu.ExecuteInstruction(); // Complete the saved longword.
        Assert.Equal(values[faultWord], bus.Peek(Physical(faultAddress), 4));
        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        bus.Accesses.Clear();
        cpu.ExecuteInstruction(); // Retry the suspended FMOVEM.

        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(address, cpu.State.A[0]);
        Assert.Equal(operandAddresses, OperandWrites());
        Assert.Equal(values, operandAddresses.Select(word => bus.Peek(word, 4)));

        uint Physical(uint logical) => !paged ? logical : logical + (logical < 0x3000 ? 0x7000u : 0x8000u);

        IEnumerable<uint> OperandWrites() => bus.Accesses.Where(a => a.Write && operandAddresses.Contains(a.Address))
            .Select(a => a.Address);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FmovemSplitFinalLongwordUsesWb1OrWb2(bool translationFault)
    {
        const uint address = 0x2fea;
        const uint operand = 0x2ffe;
        const uint firstHalf = 0x9ffe;
        const uint secondHalf = 0xb000;
        const uint value = 0x89abcde2;
        var bus = NewBus(0xf210, 0xf0a0); // FMOVEM.X FP0/FP2,(A0)
        if (translationFault)
        {
            InstallWb2LongHandler(bus);
            bus.Initialize(0x440c, 0, 4);
        }
        else
        {
            bus.Initialize(0x6000, 0x4e73, 2);
            bus.Arm(secondHalf, M68kBusAccessKind.CpuDataWrite);
        }

        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = address;
        cpu.State.M68040Fpu.FP[0] = ExtF80.FromBits(0x3ff0, 0x8123_4567_89ab_cde0UL);
        cpu.State.M68040Fpu.FP[2] = ExtF80.FromBits(0x3ff2, 0x8123_4567_89ab_cde2UL);
        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(operand, bus.Peek(frame + 20, 4));
        Assert.Equal(0x1004u, bus.Peek(frame + 2, 4));
        Assert.Equal(translationFault ? 0x0c05u : 5u, bus.Peek(frame + 12, 2));
        Assert.Equal(translationFault ? 0u : 0x85u, bus.Peek(frame + 18, 2));
        Assert.Equal(address, cpu.State.A[0]);
        Assert.Equal(value >> 16, bus.Peek(firstHalf, 2));
        Assert.Equal(0u, bus.Peek(secondHalf, 2));
        var expectedFirstPageWrites = Enumerable.Range(0, 11).Select(i => (0x9feau + (uint)i * 2, 2))
            .Append((firstHalf, 2)).ToArray();
        Assert.Equal(expectedFirstPageWrites, FirstPageWrites());

        if (translationFault)
        {
            Assert.Empty(bus.Rejected);
            Assert.Equal(0x85u, bus.Peek(frame + 16, 2));
            Assert.Equal(operand, bus.Peek(frame + 32, 4));
            Assert.Equal(value, bus.Peek(frame + 36, 4));
            bus.Initialize(0x440c, 0xb001, 4);
            cpu.State.M68040Mmu.Flush();
            cpu.ExecuteInstruction(); // Read WB2A.
            cpu.ExecuteInstruction(); // Complete only the final longword.
        }
        else
        {
            var rejected = Assert.Single(bus.Rejected);
            Assert.Equal((secondHalf, 2), (rejected.Address, rejected.Width));
            Assert.Equal(operand, bus.Peek(frame + 40, 4));
            Assert.Equal(0xcde289abu, bus.Peek(frame + 44, 4)); // WB1 data aligned to the bus lanes.
            bus.Initialize(secondHalf, value & 0xffff, 2);
        }

        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(address, cpu.State.A[0]);
        Assert.Equal(value & 0xffff, bus.Peek(secondHalf, 2));
        Assert.Equal(translationFault ? expectedFirstPageWrites.Append((firstHalf, 2)).Append((firstHalf, 2)) : expectedFirstPageWrites,
            FirstPageWrites());

        IEnumerable<(uint Address, int Width)> FirstPageWrites() => bus.Accesses
            .Where(access => access.Write && access.Address >= 0x9fea && access.Address <= firstHalf)
            .Select(access => (access.Address, access.Width));
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, false, 1, true)]
    [InlineData(M68kCpuModel.M68040, false, 2, true)]
    [InlineData(M68kCpuModel.M68040, false, 2, false)]
    [InlineData(M68kCpuModel.M68040, true, 0, false)]
    [InlineData(M68kCpuModel.M68040, true, 1, false)]
    [InlineData(M68kCpuModel.M68040, true, 0, true)]
    [InlineData(M68kCpuModel.M68040, true, 1, true)]
    [InlineData(M68kCpuModel.M68040, true, 2, true)]
    [InlineData(M68kCpuModel.M68060, false, 1, true)]
    [InlineData(M68kCpuModel.M68060, false, 2, true)]
    [InlineData(M68kCpuModel.M68060, false, 2, false)]
    [InlineData(M68kCpuModel.M68060, true, 2, true)]
    [InlineData(M68kCpuModel.M68060, true, 2, false)]
    public void FpuControlLongwordFaultKeepsAcceptedTransfersAndUsesModelSpecificContinuation(
        M68kCpuModel model, bool write, int faultRegister, bool translationFault)
    {
        const uint oldFpcr = 0x0040;
        const uint oldFpsr = 0x04000018;
        const uint oldFpiar = 0x1920;
        uint[] words = [0x0080, 0x08000008, 0x12345678];
        uint data = translationFault ? 0x3000u - (uint)faultRegister * 4 : 0x4200u;
        uint operand = data + (uint)faultRegister * 4;
        uint initialAddress = write ? data + 12 : data;
        var bus = NewBus(write ? (ushort)0xf220 : (ushort)0xf218, write ? (ushort)0xbc00 : (ushort)0x9c00);
        bool writeback = model == M68kCpuModel.M68040 && write;
        bool completed = writeback && faultRegister == 2;
        uint slot = translationFault ? 32u : 40u;
        if (writeback)
            InstallLongWritebackHandler(bus, slot);
        else
            bus.Initialize(0x6000, 0x4e73, 2); // RTE
        for (int n = 0; n < words.Length; n++)
            bus.Initialize(Physical(data + (uint)n * 4), write ? 0u : words[n], 4);
        if (translationFault)
            bus.Initialize(0x440c, 0, 4);
        else
            bus.Arm(operand, write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead);
        using var cpu = Create(bus, model, translationFault);
        cpu.State.A[0] = initialAddress;
        var fpu = cpu.State.M68040Fpu;
        fpu.Fpcr = write ? words[0] : oldFpcr;
        fpu.Fpsr = write ? words[1] : oldFpsr;
        fpu.Fpiar = write ? words[2] : oldFpiar;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Equal(translationFault ? 0 : 1, bus.Rejected.Count);
        uint frame = cpu.State.A[7];
        bool is040 = model == M68kCpuModel.M68040;
        Assert.Equal(is040 ? 0x7008u : 0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(completed ? 0x1004u : 0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(operand, bus.Peek(frame + (is040 ? 20u : 8u), 4));
        Assert.Equal(completed ? data : initialAddress, cpu.State.A[0]);
        if (write)
        {
            for (int n = 0; n < words.Length; n++)
                Assert.Equal(n < faultRegister ? words[n] : 0u, bus.Peek(Physical(data + (uint)n * 4), 4));
        }
        else
        {
            Assert.Equal(words[0], fpu.Fpcr);
            Assert.Equal(faultRegister == 2 ? words[1] : oldFpsr, fpu.Fpsr);
            Assert.Equal(oldFpiar, fpu.Fpiar);
        }

        if (translationFault)
        {
            bus.Initialize(0x440c, 0xb001, 4);
            cpu.State.M68040Mmu.Flush();
        }
        if (writeback)
        {
            Assert.Equal(0x85u, bus.Peek(frame + (translationFault ? 16u : 18u), 2));
            Assert.Equal(operand, bus.Peek(frame + slot, 4));
            Assert.Equal(words[faultRegister], bus.Peek(frame + slot + 4, 4));
            cpu.ExecuteInstruction(); // Read the pending writeback address.
            cpu.ExecuteInstruction(); // Complete the saved longword.
        }
        cpu.ExecuteInstruction(); // RTE
        if (!completed)
        {
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(initialAddress, cpu.State.A[0]);
            cpu.ExecuteInstruction();
        }
        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(write ? data : data + 12, cpu.State.A[0]);
        Assert.Equal(words[0], fpu.Fpcr);
        Assert.Equal(words[1], fpu.Fpsr);
        Assert.Equal(words[2], fpu.Fpiar);
        if (write)
            Assert.Equal(words, Enumerable.Range(0, words.Length).Select(n => bus.Peek(Physical(data + (uint)n * 4), 4)));

        uint Physical(uint address) => translationFault ? address + (address < 0x3000 ? 0x7000u : 0x8000u) : address;
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, 0xf320, 0x4e71, 25, true)] // FSAVE -(A0), busy frame
    [InlineData(M68kCpuModel.M68040, 0xf210, 0xf080, 3, true)] // FMOVEM.X FP0,(A0)
    [InlineData(M68kCpuModel.M68040, 0xf210, 0xbc00, 3, true)] // FMOVEM.L FPCR/FPSR/FPIAR,(A0)
    [InlineData(M68kCpuModel.M68040, 0xf210, 0xa400, 1, true)] // FMOVE.L FPIAR,(A0)
    [InlineData(M68kCpuModel.M68040, 0xf210, 0x6000, 1, false)] // FMOVE.L FP0,(A0)
    [InlineData(M68kCpuModel.M68040, 0xf210, 0xd080, 0, false)] // FMOVEM.X (A0),FP0
    [InlineData(M68kCpuModel.M68060, 0xf210, 0xf080, 3, false)] // FMOVEM.X FP0,(A0)
    public void T0TraceFollowsOnlyTheSerializingFpuStores(
        M68kCpuModel model, ushort opcode, ushort command, int longwordsWritten, bool traced)
    {
        const uint data = 0x4200;
        const uint traceHandler = 0x6100;
        uint nextPc = opcode == 0xf320 ? 0x1002u : 0x1004u;
        var bus = NewBus(opcode, command);
        bus.Initialize(9 * 4, traceHandler, 4);
        bus.Initialize(traceHandler, 0x4e73, 2); // RTE
        using var cpu = Create(bus, model, false);
        cpu.State.A[0] = opcode == 0xf320 ? data + (uint)longwordsWritten * 4 : data;
        cpu.State.StatusRegister |= 0x4000;
        cpu.State.M68040Fpu.Fpiar = 0x12345678;
        cpu.State.M68040Fpu.FP[0] = ExtF80Math.FromInt32(1);
        if (opcode == 0xf320)
            cpu.State.M68040Fpu.RestoreStateFrame(M68040FpuFrameKind.Busy);

        cpu.ExecuteInstruction();

        var writes = bus.Accesses
            .Where(access => access.Write && unchecked(access.Address - data) < 100)
            .Select(access => (access.Address, access.Width));
        Assert.Equal(Enumerable.Range(0, longwordsWritten).Select(index => (data + (uint)index * 4, 4)), writes);
        Assert.Equal(data, cpu.State.A[0]);
        if (traced)
        {
            Assert.Equal(9, cpu.State.LastExceptionVector);
            Assert.Equal(traceHandler, cpu.State.ProgramCounter);
            uint frame = cpu.State.A[7];
            Assert.Equal(0x4000u, bus.Peek(frame, 2) & 0xc000);
            Assert.Equal(nextPc, bus.Peek(frame + 2, 4));
            Assert.Equal(0x2024u, bus.Peek(frame + 6, 2));
            Assert.Equal(0x1000u, bus.Peek(frame + 8, 4));
            cpu.ExecuteInstruction(); // RTE
        }
        else
        {
            Assert.Equal(-1, cpu.State.LastExceptionVector);
        }

        Assert.Equal(nextPc, cpu.State.ProgramCounter);
        Assert.Equal(longwordsWritten, writes.Count());
    }

    [Fact]
    public void FpuControlLastLongwordPageFaultWritesOnlyThePendingControlRegister()
    {
        const uint fpcr = 0x00001234;
        const uint fpsr = 0x08000008;
        const uint fpiar = 0x89abcdef;
        var bus = NewBus(0xf220, 0xbc00); // FMOVEM.L FPCR/FPSR/FPIAR,-(A0)
        InstallWb2LongHandler(bus);
        bus.Initialize(0x440c, 0xb005, 4);
        bus.Initialize(9 * 4, 0x6100, 4);
        bus.Initialize(0x6100, 0x4e73, 2);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = 0x3004;
        cpu.State.StatusRegister |= 0x4000; // T0 traces this FP control move.
        var fpu = cpu.State.M68040Fpu;
        fpu.Fpcr = fpcr;
        fpu.Fpsr = fpsr;
        fpu.Fpiar = fpiar;

        cpu.ExecuteInstruction();

        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Empty(bus.Rejected);
        Assert.Equal(0x2ff8u, cpu.State.A[0]);
        Assert.Equal(fpcr, bus.Peek(0x9ff8, 4));
        Assert.Equal(fpsr, bus.Peek(0x9ffc, 4));
        Assert.Equal(0u, bus.Peek(0xb000, 4));
        uint frame = cpu.State.A[7];
        Assert.Equal(0x1004u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x2405u, bus.Peek(frame + 12, 2)); // CT and ATC
        Assert.Equal(0x85u, bus.Peek(frame + 16, 2));
        Assert.Equal(0x3000u, bus.Peek(frame + 32, 4));
        Assert.Equal(fpiar, bus.Peek(frame + 36, 4));

        bus.Initialize(0x440c, 0xb001, 4);
        cpu.State.M68040Mmu.Flush();
        cpu.ExecuteInstruction(); // Read WB2A.
        cpu.ExecuteInstruction(); // Complete WB2.
        cpu.ExecuteInstruction(); // RTE delivers the pending trace.
        Assert.Equal(9, cpu.State.LastExceptionVector);
        Assert.Equal(0x6100u, cpu.State.ProgramCounter);
        Assert.Equal(0x1004u, bus.Peek(cpu.State.A[7] + 2, 4));
        cpu.ExecuteInstruction();
        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(0x2ff8u, cpu.State.A[0]);
        Assert.Equal(fpiar, bus.Peek(0xb000, 4));
        Assert.Equal(new uint[] { 0x9ff8, 0x9ffc, 0xb000 },
            bus.Accesses.Where(a => a.Write && a.Address is 0x9ff8 or 0x9ffc or 0xb000).Select(a => a.Address));
    }

    [Theory]
    [InlineData(0xf220, 0xb000, 0x00001234u, false)]
    [InlineData(0xf218, 0xa800, 0x08000008u, false)]
    [InlineData(0xf220, 0xa400, 0x89abcdefu, false)]
    [InlineData(0xf210, 0xa400, 0x89abcdefu, false)]
    [InlineData(0xf220, 0xb400, 0x89abcdefu, false)]
    [InlineData(0xf220, 0xbc00, 0x89abcdefu, false)]
    [InlineData(0xf220, 0xbc00, 0x89abcdefu, true)]
    public void FpuControlLastPhysicalLongwordHasWriteback(ushort opcode, ushort command, uint writeback, bool traceFlow)
    {
        const uint address = 0x4200;
        const uint fpcr = 0x00001234;
        const uint fpsr = 0x08000008;
        const uint fpiar = 0x89abcdef;
        int precedingRegisters = command switch { 0xbc00 => 2, 0xb400 => 1, _ => 0 };
        bool predecrement = opcode == 0xf220;
        uint updatedAddress = opcode == 0xf218 ? address + 4 : address;
        uint faultAddress = address + (uint)precedingRegisters * 4;
        var bus = NewBus(opcode, command);
        bus.Initialize(0x6000, 0x4e73, 2);
        bus.Initialize(9 * 4, 0x6100, 4);
        bus.Initialize(0x6100, 0x4e73, 2);
        bus.Initialize(faultAddress, 0, 4);
        bus.Arm(faultAddress, M68kBusAccessKind.CpuDataWrite);
        using var cpu = Create(bus, M68kCpuModel.M68040, false);
        cpu.State.A[0] = predecrement ? faultAddress + 4 : address;
        if (traceFlow)
            cpu.State.StatusRegister |= 0x4000;
        var fpu = cpu.State.M68040Fpu;
        fpu.Fpcr = fpcr;
        fpu.Fpsr = fpsr;
        fpu.Fpiar = fpiar;

        cpu.ExecuteInstruction();

        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Single(bus.Rejected);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x1004u, bus.Peek(frame + 2, 4));
        Assert.Equal(traceFlow ? 0x2005u : 5u, bus.Peek(frame + 12, 2));
        Assert.Equal(0x85u, bus.Peek(frame + 18, 2));
        Assert.Equal(faultAddress, bus.Peek(frame + 20, 4));
        Assert.Equal(faultAddress, bus.Peek(frame + 40, 4));
        Assert.Equal(writeback, bus.Peek(frame + 44, 4));
        Assert.Equal(updatedAddress, cpu.State.A[0]);
        Assert.Equal(fpiar, fpu.Fpiar);
        Assert.Equal(0u, bus.Peek(faultAddress, 4));
        if (precedingRegisters > 0)
            Assert.Equal(fpcr, bus.Peek(address, 4));
        if (precedingRegisters > 1)
            Assert.Equal(fpsr, bus.Peek(address + 4, 4));
        bus.Initialize(faultAddress, writeback, 4); // Guest completes WB1.
        bus.Initialize(frame + 18, 0, 2);
        cpu.ExecuteInstruction(); // RTE
        if (traceFlow)
        {
            Assert.Equal(9, cpu.State.LastExceptionVector);
            Assert.Equal(0x6100u, cpu.State.ProgramCounter);
            uint traceFrame = cpu.State.A[7];
            Assert.Equal(0x1004u, bus.Peek(traceFrame + 2, 4));
            Assert.Equal(0x2024u, bus.Peek(traceFrame + 6, 2));
            Assert.Equal(0x1000u, bus.Peek(traceFrame + 8, 4));
            cpu.ExecuteInstruction();
        }
        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(updatedAddress, cpu.State.A[0]);
        Assert.Equal(writeback, bus.Peek(faultAddress, 4));
    }

    [Fact]
    public void SplitFpiarWritebackUsesTheUserStackAndWholeOperand()
    {
        const uint fpiar = 0x12345678;
        var bus = NewBus(0xf227, 0xa400); // FMOVE.L FPIAR,-(A7)
        bus.Initialize(0x6000, 0x4e73, 2);
        bus.Initialize(0xb000, 0xabcd, 2);
        bus.Arm(0xb000, M68kBusAccessKind.CpuDataWrite);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.M68040Mmu.UserRootPointer = cpu.State.M68040Mmu.SupervisorRootPointer;
        cpu.State.M68040Mmu.InstructionTransparentTranslation0 = 0xc000;
        cpu.State.SetUserStackPointer(0x3002);
        cpu.State.StatusRegister = 0;
        cpu.State.M68040Fpu.Fpiar = fpiar;

        cpu.ExecuteInstruction();

        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x1004u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x0001u, bus.Peek(frame + 12, 2));
        Assert.Equal(0x81u, bus.Peek(frame + 18, 2));
        Assert.Equal(0x2ffeu, bus.Peek(frame + 20, 4));
        Assert.Equal(0x2ffeu, bus.Peek(frame + 40, 4));
        Assert.Equal(0x56781234u, bus.Peek(frame + 44, 4));
        Assert.Equal(0x2ffeu, cpu.State.UserStackPointer);
        Assert.Equal(0x1234u, bus.Peek(0x9ffe, 2));
        Assert.Equal(0xabcdu, bus.Peek(0xb000, 2));

        bus.Initialize(0xb000, 0x5678, 2); // Guest completes the remaining writeback.
        cpu.ExecuteInstruction();
        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(0x2ffeu, cpu.State.A[7]);
        Assert.Equal(fpiar, cpu.State.M68040Fpu.Fpiar);
    }

    [Fact]
    public void FsaveSplitPhysicalWriteFaultRetainsOriginalLongwordInWb1()
    {
        const uint address = 0x2ffe;
        const uint frameSize = 0x64;
        var bus = NewBus(0xf320, 0x4e71); // FSAVE -(A0)
        bus.Initialize(0x9ffe, 0, 2);
        bus.Initialize(0xb000, 0xabcd, 2);
        bus.Arm(0xb000, M68kBusAccessKind.CpuDataWrite);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = address + frameSize;
        var fpu = cpu.State.M68040Fpu;
        fpu.RestoreStateFrame(M68040FpuFrameKind.Busy);
        fpu.LastStateFrameAddress = 0x1230;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Equal(address + frameSize, cpu.State.A[0]);
        Assert.Equal(M68040FpuFrameKind.Busy, fpu.StateFrameKind);
        Assert.Equal(0x1230u, fpu.LastStateFrameAddress);
        var rejected = Assert.Single(bus.Rejected);
        Assert.Equal((0xb000u, 2), (rejected.Address, rejected.Width));
        Assert.Equal(0x4160u, bus.Peek(0x9ffe, 2));
        Assert.Equal(0xabcdu, bus.Peek(0xb000, 2));
        Assert.Equal(new[] { (0x9ffeu, 2), (0x9ffeu, 2) },
            bus.Accesses.Where(a => a.Write && (a.Address == 0x9ffe || unchecked(a.Address - 0xb000) < frameSize))
                .Select(a => (a.Address, a.Width)));
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x0005u, bus.Peek(frame + 12, 2));
        Assert.Equal(0u, bus.Peek(frame + 14, 4));
        Assert.Equal(0x85u, bus.Peek(frame + 18, 2));
        Assert.Equal(address, bus.Peek(frame + 20, 4));
        Assert.Equal(address, bus.Peek(frame + 40, 4));
        Assert.Equal(0x00004160u, bus.Peek(frame + 44, 4)); // Rotated to the bus lanes.
    }

    [Theory]
    [InlineData(0x2fc0u, 0x3000u, 0x0405u, 0u)]
    [InlineData(0x2fc2u, 0x2ffeu, 0x0c05u, 0u)]
    [InlineData(0x2fc0u, 0x3000u, 0x0405u, 0xb005u)]
    [InlineData(0x2fc2u, 0x2ffeu, 0x0c05u, 0xb005u)]
    public void FsaveChecksBothPagesBeforeWritingAnyFrameLongword(
        uint address, uint faultAddress, uint status, uint blockedDescriptor)
    {
        const uint frameSize = 0x64;
        const uint sentinel = 0xaabbccdd;
        var bus = NewBus(0xf320, 0x4e71); // FSAVE -(A0)
        bus.Initialize(0x6000, 0x4e73, 2);
        bus.Initialize(address + 0x7000, sentinel, 4);
        bus.Initialize(0x440c, blockedDescriptor, 4);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = address + frameSize;
        var fpu = cpu.State.M68040Fpu;
        fpu.RestoreStateFrame(M68040FpuFrameKind.Busy);
        fpu.LastStateFrameAddress = 0x1230;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Equal(address + frameSize, cpu.State.A[0]);
        Assert.Equal(sentinel, bus.Peek(address + 0x7000, 4));
        Assert.DoesNotContain(bus.Accesses, access => access.Write &&
            (access.Address >= address + 0x7000 && access.Address < 0xa000 ||
             access.Address >= 0xb000 && access.Address < 0xb000 + frameSize));
        Assert.Equal(M68040FpuFrameKind.Busy, fpu.StateFrameKind);
        Assert.Equal(0x1230u, fpu.LastStateFrameAddress);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(status, bus.Peek(frame + 12, 2));
        Assert.Equal(0u, bus.Peek(frame + 14, 4)); // No WB2/WB3 before a store is issued.
        Assert.Equal(0u, bus.Peek(frame + 18, 2));
        Assert.Equal(faultAddress, bus.Peek(frame + 20, 4));

        bus.Initialize(0x440c, 0xb001, 4);
        cpu.State.M68040Mmu.Flush();
        cpu.ExecuteInstruction(); // RTE returns to FSAVE after the mapping repair.
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(0x1002u, cpu.State.ProgramCounter);
        Assert.Equal(address, cpu.State.A[0]);
        Assert.Equal(address, fpu.LastStateFrameAddress);
        Assert.Equal(0x41600000u, bus.Peek(address + 0x7000, 4));
        Assert.Equal(M68040FpuFrameKind.Idle, fpu.StateFrameKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FrestoreT0TraceWaitsForTheEntireBusyFrame(bool faultOnLastRead)
    {
        const uint data = 0x4200;
        const uint frameSize = 100;
        const uint traceHandler = 0x6100;
        const uint restoredFpiar = 0x1890;
        var bus = NewBus(0xf358, 0x4e71); // FRESTORE (A0)+
        bus.Initialize(data, 0x41600000, 4);
        bus.Initialize(data + 0x28, restoredFpiar, 4);
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        bus.Initialize(9 * 4, traceHandler, 4);
        bus.Initialize(traceHandler, 0x4e73, 2);
        if (faultOnLastRead)
            bus.Arm(data + frameSize - 4, M68kBusAccessKind.CpuDataRead);
        using var cpu = Create(bus, M68kCpuModel.M68040, false);
        cpu.State.A[0] = data;
        cpu.State.StatusRegister |= 0x4000;
        cpu.State.M68040Fpu.RestoreStateFrame(M68040FpuFrameKind.Idle);
        cpu.State.M68040Fpu.Fpiar = 0x12345678;

        cpu.ExecuteInstruction();

        if (faultOnLastRead)
        {
            Assert.Equal(2, cpu.State.LastExceptionVector);
            Assert.Equal(0x6000u, cpu.State.ProgramCounter);
            uint accessFrame = cpu.State.A[7];
            Assert.Equal(0x1000u, bus.Peek(accessFrame + 2, 4));
            Assert.Equal(0x7008u, bus.Peek(accessFrame + 6, 2));
            Assert.Equal(0x0105u, bus.Peek(accessFrame + 12, 2));
            Assert.Equal(data + frameSize - 4, bus.Peek(accessFrame + 20, 4));
            Assert.Equal(data, cpu.State.A[0]);
            Assert.Equal(M68040FpuFrameKind.Idle, cpu.State.M68040Fpu.StateFrameKind);
            Assert.Equal(0x12345678u, cpu.State.M68040Fpu.Fpiar);
            Assert.Single(bus.Rejected);
            Assert.Equal(24, ReadFrameWords().Count());

            cpu.ExecuteInstruction(); // RTE returns to the faulting instruction.
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x4000u, (uint)cpu.State.StatusRegister & 0xc000);
            bus.Accesses.Clear();
            cpu.ExecuteInstruction();
        }

        Assert.Equal(9, cpu.State.LastExceptionVector);
        Assert.Equal(traceHandler, cpu.State.ProgramCounter);
        uint traceFrame = cpu.State.A[7];
        Assert.Equal(0x1002u, bus.Peek(traceFrame + 2, 4));
        Assert.Equal(0x2024u, bus.Peek(traceFrame + 6, 2));
        Assert.Equal(0x1000u, bus.Peek(traceFrame + 8, 4));
        Assert.Equal(data + frameSize, cpu.State.A[0]);
        Assert.Equal(M68040FpuFrameKind.Busy, cpu.State.M68040Fpu.StateFrameKind);
        Assert.Equal(restoredFpiar, cpu.State.M68040Fpu.Fpiar);
        Assert.Equal(Enumerable.Range(0, 25).Select(word => (data + (uint)word * 4, 4)), ReadFrameWords());
        cpu.ExecuteInstruction(); // RTE returns after the completed FRESTORE.
        Assert.Equal(0x1002u, cpu.State.ProgramCounter);
        Assert.Equal(25, ReadFrameWords().Count());

        IEnumerable<(uint Address, int Width)> ReadFrameWords() => bus.Accesses
            .Where(access => !access.Write && unchecked(access.Address - data) < frameSize)
            .Select(access => (access.Address, access.Width));
    }

    [Fact]
    public void FrestoreNullHeaderReadsAcrossBothPagesBeforeClearingFpuState()
    {
        const uint address = 0x2ffe;
        var bus = NewBus(0xf358, 0x4e71); // FRESTORE (A0)+
        bus.Initialize(0x6000, 0x4e73, 2);
        bus.Initialize(0x9ffe, 0, 2);
        bus.Initialize(0xb000, 0x1234, 2); // Low half of header is not a format field.
        bus.Initialize(0x440c, 0, 4);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = address;
        var fpu = cpu.State.M68040Fpu;
        fpu.RestoreStateFrame(M68040FpuFrameKind.Idle);
        fpu.Fpiar = 0x12345678;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Equal(address, cpu.State.A[0]);
        Assert.Equal(M68040FpuFrameKind.Idle, fpu.StateFrameKind);
        Assert.Equal(0x12345678u, fpu.Fpiar);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x0d05u, bus.Peek(frame + 12, 2));
        Assert.Equal(address, bus.Peek(frame + 20, 4));

        bus.Initialize(0x440c, 0xb001, 4);
        cpu.State.M68040Mmu.Flush();
        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(0x1002u, cpu.State.ProgramCounter);
        Assert.Equal(address + 4, cpu.State.A[0]);
        Assert.Equal(M68040FpuFrameKind.Null, fpu.StateFrameKind);
        Assert.Equal(0u, fpu.Fpiar);
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, 0x0e98, false, false)]
    [InlineData(M68kCpuModel.M68040, 0x0ea0, false, false)]
    [InlineData(M68kCpuModel.M68040, 0x0e98, true, false)]
    [InlineData(M68kCpuModel.M68040, 0x0ea0, true, false)]
    [InlineData(M68kCpuModel.M68040, 0x0e98, false, true)]
    [InlineData(M68kCpuModel.M68040, 0x0ea0, false, true)]
    [InlineData(M68kCpuModel.M68040, 0x0e98, true, true)]
    [InlineData(M68kCpuModel.M68040, 0x0ea0, true, true)]
    [InlineData(M68kCpuModel.M68060, 0x0e98, false, false)]
    [InlineData(M68kCpuModel.M68060, 0x0ea0, false, false)]
    [InlineData(M68kCpuModel.M68060, 0x0e98, true, false)]
    [InlineData(M68kCpuModel.M68060, 0x0ea0, true, false)]
    [InlineData(M68kCpuModel.M68060, 0x0e98, false, true)]
    [InlineData(M68kCpuModel.M68060, 0x0ea0, false, true)]
    [InlineData(M68kCpuModel.M68060, 0x0e98, true, true)]
    [InlineData(M68kCpuModel.M68060, 0x0ea0, true, true)]
    public void MovesLongFaultCommitsAutoAddressOnlyForWriteback(
        M68kCpuModel model, ushort opcode, bool write, bool translationFault)
    {
        const uint initialD0 = 0x12345678;
        const uint initialMemory = 0xaabbccdd;
        bool is040 = model == M68kCpuModel.M68040;
        bool predecrement = opcode == 0x0ea0;
        bool completeWriteback = is040 && write;
        uint operand = translationFault ? 0x2ffeu : 0x2200u;
        uint originalAddress = predecrement ? operand + 4 : operand;
        uint advancedAddress = predecrement ? operand : operand + 4;
        var bus = NewBus(opcode, write ? (ushort)0x0800 : (ushort)0x0000);
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        if (translationFault && completeWriteback)
            InstallWb2LongHandler(bus);
        if (translationFault)
        {
            bus.Initialize(0x9ffe, initialMemory >> 16, 2);
            bus.Initialize(0xb000, initialMemory & 0xffff, 2);
            bus.Initialize(0x440c, 0, 4);
        }
        else
        {
            bus.Initialize(operand, initialMemory, 4);
            bus.Arm(operand, write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead);
        }

        using var cpu = Create(bus, model, translationFault);
        cpu.State.A[0] = originalAddress;
        cpu.State.D[0] = initialD0;
        cpu.State.SourceFunctionCode = cpu.State.DestinationFunctionCode = 5;
        cpu.State.StatusRegister |= 0x15;
        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        uint frame = cpu.State.A[7];
        Assert.Equal(translationFault ? 0 : 1, bus.Rejected.Count);
        Assert.Equal(is040 ? 0x7008u : 0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(completeWriteback ? 0x1004u : 0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(operand, bus.Peek(frame + (is040 ? 20u : 8u), 4));
        Assert.Equal(completeWriteback ? advancedAddress : originalAddress, cpu.State.A[0]);
        Assert.Equal(initialD0, cpu.State.D[0]);
        Assert.Equal(0x15u, bus.Peek(frame, 2) & 0x1f);

        if (completeWriteback)
        {
            uint slot = translationFault ? 32u : 40u;
            Assert.Equal(0x85u, bus.Peek(frame + (translationFault ? 16u : 18u), 2));
            Assert.Equal(operand, bus.Peek(frame + slot, 4));
            Assert.Equal(initialD0, bus.Peek(frame + slot + 4, 4));
            if (!translationFault)
                bus.Initialize(operand, initialD0, 4); // Guest completes the recorded WB1.
        }
        if (translationFault)
        {
            bus.Initialize(0x440c, 0xb001, 4);
            cpu.State.M68040Mmu.Flush();
            if (completeWriteback)
            {
                cpu.ExecuteInstruction(); // Read WB2A.
                cpu.ExecuteInstruction(); // Complete WB2.
            }
        }

        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(completeWriteback ? 0x1004u : 0x1000u, cpu.State.ProgramCounter);
        if (!completeWriteback)
            cpu.ExecuteInstruction(); // Retry MOVES at its original address.
        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(advancedAddress, cpu.State.A[0]);
        Assert.Equal(write ? initialD0 : initialMemory, cpu.State.D[0]);
        uint memory = translationFault ? (bus.Peek(0x9ffe, 2) << 16) | bus.Peek(0xb000, 2) : bus.Peek(operand, 4);
        Assert.Equal(write ? initialD0 : initialMemory, memory);
    }

    [Theory]
    [InlineData(1, 0x9000u, 0x01u)]
    [InlineData(5, 0x9000u, 0x05u)]
    [InlineData(3, 0x2000u, 0x13u)]
    public void MovesLongRetainsWritebackAndAlternateFunctionCodeWithPaging(
        byte functionCode, uint physicalAddress, uint transferAttributes)
    {
        var bus = NewBus(0x0e98, 0x0800); // MOVES.L D0,(A0)+
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.M68040Mmu.UserRootPointer = cpu.State.M68040Mmu.SupervisorRootPointer;
        cpu.State.DestinationFunctionCode = functionCode;
        cpu.State.A[0] = 0x2000;
        cpu.State.D[0] = 0x12345678;
        bus.Arm(physicalAddress, M68kBusAccessKind.CpuDataWrite);

        cpu.ExecuteInstruction();

        Assert.Single(bus.Rejected);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x2004u, cpu.State.A[0]);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x1004u, bus.Peek(frame + 2, 4));
        Assert.Equal(transferAttributes, bus.Peek(frame + 12, 2));
        Assert.Equal(0x80u | transferAttributes, bus.Peek(frame + 18, 2));
        Assert.Equal(0x2000u, bus.Peek(frame + 40, 4));
        Assert.Equal(0x12345678u, bus.Peek(frame + 44, 4));
    }

    [Theory]
    [InlineData(0x0e90, 0x0800, 0x1004u, 0u, 0x0001u)]
    [InlineData(0x48d0, 0x0001, 0x1000u, 0x2ffeu, 0x1005u)]
    public void SplitMovesAndMovemLongBusFaultRetainsWritebackAndContinuation(
        ushort opcode, ushort extension, uint stackedPc, uint effectiveAddress, uint status)
    {
        var bus = NewBus(opcode, extension); // MOVES.L D0,(A0) or MOVEM.L D0,(A0)
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.M68040Mmu.UserRootPointer = cpu.State.M68040Mmu.SupervisorRootPointer;
        cpu.State.DestinationFunctionCode = 1;
        cpu.State.A[0] = 0x2ffe;
        cpu.State.D[0] = 0x12345678;
        bus.Arm(0xb000, M68kBusAccessKind.CpuDataWrite);

        cpu.ExecuteInstruction();

        Assert.Single(bus.Rejected);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x1234u, bus.Peek(0x9ffe, 2));
        Assert.Equal(0u, bus.Peek(0xb000, 2));
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(stackedPc, bus.Peek(frame + 2, 4));
        Assert.Equal(effectiveAddress, bus.Peek(frame + 8, 4));
        Assert.Equal(status, bus.Peek(frame + 12, 2));
        Assert.Equal(0x80u | (status & 0x1f), bus.Peek(frame + 18, 2));
        Assert.Equal(0x2ffeu, bus.Peek(frame + 20, 4));
        Assert.Equal(0x2ffeu, bus.Peek(frame + 40, 4));
        Assert.Equal(0x56781234u, bus.Peek(frame + 44, 4));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TranslatedMovemLongPhysicalFaultKeepsOriginalEffectiveAddress(bool write)
    {
        var bus = NewBus(write ? (ushort)0x48d0 : (ushort)0x4cd0, 0x0003);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = 0x2000;
        cpu.State.D[0] = 0x12345678;
        cpu.State.D[1] = 0x87654321;
        bus.Initialize(0x9000, 0xabcdefab, 4);
        bus.Arm(0x9004, write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead);

        cpu.ExecuteInstruction();

        Assert.Single(bus.Rejected);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(write ? 0x12345678u : 0xabcdefabu, bus.Peek(0x9000, 4));
        Assert.Equal(write ? 0x12345678u : 0xabcdefabu, cpu.State.D[0]);
        Assert.Equal(0x87654321u, cpu.State.D[1]);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x2000u, bus.Peek(frame + 8, 4));
        Assert.Equal(write ? 0x1005u : 0x1105u, bus.Peek(frame + 12, 2));
        Assert.Equal(0x2004u, bus.Peek(frame + 20, 4));
        Assert.Equal(write ? 0x85u : 0u, bus.Peek(frame + 18, 2));
        if (write)
        {
            Assert.Equal(0x2004u, bus.Peek(frame + 40, 4));
            Assert.Equal(0x87654321u, bus.Peek(frame + 44, 4));
        }
    }

    [Fact]
    public void RteRestartsTranslatedMovemFromSavedAddressAfterLoadingItsBaseRegister()
    {
        var bus = NewBus(0x4cd0, 0x0300); // MOVEM.L (A0),A0-A1
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        bus.Initialize(0x9000, 0x2500, 4);
        bus.Initialize(0x9004, 0xabcdefab, 4);
        bus.Initialize(0x9500, 0xdeadbeef, 4);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = 0x2000;
        bus.Arm(0x9004, M68kBusAccessKind.CpuDataRead);

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Single(bus.Rejected);
        Assert.Equal(0x2500u, cpu.State.A[0]);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x2000u, bus.Peek(frame + 8, 4));
        Assert.Equal(0x1105u, bus.Peek(frame + 12, 2));

        cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();

        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(0x8000u, cpu.State.A[7]);
        Assert.Equal(0x2500u, cpu.State.A[0]);
        Assert.Equal(0xabcdefabu, cpu.State.A[1]);
        Assert.DoesNotContain(bus.Accesses, access => !access.Write && access.Address == 0x9500);
    }

    [Theory]
    [InlineData(0x9000u)]
    [InlineData(0x9002u)]
    public void TranslatedPredecrementMovemRetainsTheFullLongwordOnAStoreFault(uint rejectedAddress)
    {
        var bus = NewBus(0x48e0, 0x8000); // MOVEM.L D0,-(A0)
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = 0x2004;
        cpu.State.D[0] = 0x12345678;
        bus.Arm(rejectedAddress, M68kBusAccessKind.CpuDataWrite);

        cpu.ExecuteInstruction();

        Assert.Single(bus.Rejected);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x2004u, bus.Peek(frame + 8, 4));
        Assert.Equal(0x1005u, bus.Peek(frame + 12, 2));
        Assert.Equal(0x85u, bus.Peek(frame + 18, 2));
        Assert.Equal(0x2000u, bus.Peek(frame + 20, 4));
        Assert.Equal(0x2000u, bus.Peek(frame + 40, 4));
        Assert.Equal(0x12345678u, bus.Peek(frame + 44, 4));
    }

    [Theory]
    [InlineData(false, 0x1505u)]
    [InlineData(true, 0x1405u)]
    public void MovemLongPageFaultRetainsContinuationAndPendingWriteback(bool write, uint status)
    {
        var bus = NewBus(write ? (ushort)0x48d0 : (ushort)0x4cd0, 0x0003);
        bus.Initialize(0x440c, 0, 4);
        if (write)
            InstallWb2LongHandler(bus);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = 0x2ffc;
        cpu.State.D[0] = 0x12345678;
        cpu.State.D[1] = 0x89abcdef;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Empty(bus.Rejected);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x2ffcu, bus.Peek(frame + 8, 4));
        Assert.Equal(status, bus.Peek(frame + 12, 2));
        Assert.Equal(write ? 0x85u : 0u, bus.Peek(frame + 16, 2));
        Assert.Equal(0u, bus.Peek(frame + 18, 2));
        Assert.Equal(0x3000u, bus.Peek(frame + 20, 4));
        if (write)
        {
            Assert.Equal(0x3000u, bus.Peek(frame + 32, 4));
            Assert.Equal(0x89abcdefu, bus.Peek(frame + 36, 4));
            bus.Initialize(0x440c, 0xb001, 4);
            cpu.State.M68040Mmu.Flush();
            cpu.ExecuteInstruction(); // Read WB2A.
            cpu.ExecuteInstruction(); // Complete WB2.
            Assert.Equal(0x89abcdefu, bus.Peek(0xb000, 4));
            cpu.ExecuteInstruction(); // RTE with CM set.
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            cpu.ExecuteInstruction();
            Assert.Equal(0x1004u, cpu.State.ProgramCounter);
            Assert.Equal(0x12345678u, bus.Peek(0x9ffc, 4));
            Assert.Equal(0x89abcdefu, bus.Peek(0xb000, 4));
        }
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
            Assert.Equal(0x006du, bus.Peek(frame + 12, 2));
            Assert.Equal(0x3000u, bus.Peek(frame + 20, 4));
            Assert.Equal(0x3000u, bus.Peek(frame + 40, 4));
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
    [InlineData(false, false, 8u)]
    [InlineData(false, false, 4u)]
    [InlineData(true, false, 12u)]
    [InlineData(true, false, 0u)]
    [InlineData(true, true, 0u)]
    public void Mc68040Move16SourceFaultDescribesTheReadLineAndRestarts(
        bool paged, bool translationFault, uint faultOffset)
    {
        const uint source = 0x2008;
        const uint destination = 0x3004;
        uint sourcePhysical = paged ? 0x9000u : 0x2000u;
        uint destinationPhysical = paged ? 0xb000u : 0x3000u;
        uint[] values = [0x10203040, 0x50607080, 0x90a0b0c0, 0xd0e0f001];
        var bus = NewBus(0xf620, 0x9000); // MOVE16 (A0)+,(A1)+
        bus.Initialize(0x6000, 0x4e73, 2);
        for (uint i = 0; i < values.Length; i++)
            bus.Initialize(sourcePhysical + i * 4, values[i], 4);
        using var cpu = Create(bus, M68kCpuModel.M68040, paged);
        cpu.State.A[0] = source;
        cpu.State.A[1] = destination;
        if (translationFault)
            bus.Initialize(0x4408, 0, 4);
        else
            bus.Arm(sourcePhysical + faultOffset, M68kBusAccessKind.CpuDataRead);

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Equal(source, cpu.State.A[0]);
        Assert.Equal(destination, cpu.State.A[1]);
        Assert.DoesNotContain(bus.Accesses, a => a.Write && unchecked(a.Address - destinationPhysical) < 16);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(translationFault ? 0x056du : 0x016du, bus.Peek(frame + 12, 2));
        Assert.Equal(0u, bus.Peek(frame + 14, 4));
        Assert.Equal(0u, bus.Peek(frame + 18, 2));
        Assert.Equal(0x2000u, bus.Peek(frame + 20, 4));

        uint[] readOrder = [8, 12, 0, 4];
        var completedReads = bus.Accesses
            .Where(a => a.Kind == M68kBusAccessKind.CpuDataRead && unchecked(a.Address - sourcePhysical) < 16)
            .Select(a => a.Address - sourcePhysical);
        if (translationFault)
        {
            Assert.Empty(bus.Rejected);
            Assert.Empty(completedReads);
            bus.Initialize(0x4408, 0x9001, 4);
            cpu.State.M68040Mmu.Flush();
        }
        else
        {
            var rejected = Assert.Single(bus.Rejected);
            Assert.Equal((sourcePhysical + faultOffset, 4), (rejected.Address, rejected.Width));
            Assert.Equal(readOrder.TakeWhile(offset => offset != faultOffset), completedReads);
        }

        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction(); // Retry MOVE16.
        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(source + 16, cpu.State.A[0]);
        Assert.Equal(destination + 16, cpu.State.A[1]);
        Assert.Equal(values, Enumerable.Range(0, 4).Select(i => bus.Peek(destinationPhysical + (uint)i * 4, 4)));
    }

    [Theory]
    [InlineData(false, false, 0x016d0020u)]
    [InlineData(false, true, 0x016d0400u)]
    [InlineData(true, false, 0x00ed0010u)]
    [InlineData(true, true, 0x00ed0400u)]
    public void Mc68060Move16FaultDescribesTheWholeLine(bool write, bool invalidPage, uint status)
    {
        var bus = NewBus(0xf620, 0x9000); // MOVE16 (A0)+,(A1)+
        using var cpu = Create(bus, M68kCpuModel.M68060, true);
        cpu.State.A[0] = 0x2008;
        cpu.State.A[1] = 0x3008;
        if (invalidPage)
            bus.Initialize(write ? 0x440cu : 0x4408u, 0, 4);
        else
            bus.Arm(write ? 0xb00cu : 0x900cu, write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead);

        cpu.ExecuteInstruction();

        Assert.Equal(invalidPage ? 0 : 1, bus.Rejected.Count);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x2008u, cpu.State.A[0]);
        Assert.Equal(0x3008u, cpu.State.A[1]);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(write ? 0x3000u : 0x2000u, bus.Peek(frame + 8, 4));
        Assert.Equal(status, bus.Peek(frame + 12, 4));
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
    [InlineData(0xd190, 0x4e71, false, false, 0x01c50020u)] // ADD.L D0,(A0), destination read
    [InlineData(0xd190, 0x4e71, true,  false, 0x01c50010u)] // ADD.L D0,(A0), destination write
    [InlineData(0xd190, 0x4e71, false, true,  0x01c50020u)]
    [InlineData(0xd190, 0x4e71, true,  true,  0x01c50010u)]
    [InlineData(0xd090, 0x4e71, false, true,  0x01450020u)] // ADD.L (A0),D0, source read
    [InlineData(0x4290, 0x4e71, true,  true,  0x00c50010u)] // CLR.L (A0), write only
    [InlineData(0x4690, 0x4e71, false, true,  0x01c50020u)] // NOT.L (A0), destination read
    [InlineData(0x4690, 0x4e71, true,  true,  0x01c50010u)] // NOT.L (A0), destination write
    [InlineData(0x5290, 0x4e71, false, true,  0x01c50020u)] // ADDQ.L #1,(A0)
    [InlineData(0x0690, 0x0000, true,  true,  0x01c50010u)] // ADDI.L #1,(A0)
    public void Mc68060LongwordFaultReportsOperandAccess(ushort opcode, ushort following,
        bool write, bool paged, uint expectedStatus)
    {
        var bus = NewBus(opcode, following);
        if (opcode == 0x0690)
            bus.Initialize(0x1004, 0x00014e71, 4);
        bus.Initialize(0x6000, 0x4e734e71, 4); // RTE
        using var cpu = Create(bus, M68kCpuModel.M68060, paged);
        cpu.State.A[0] = 0x2000;
        cpu.State.D[0] = 1;
        var address = paged ? 0x9000u : 0x2000u;
        bus.Initialize(address, 0x12345678, 4);
        var kind = write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead;
        bus.Arm(address, kind);

        cpu.ExecuteInstruction();

        var rejected = Assert.Single(bus.Rejected);
        Assert.Equal((address, 4, kind), (rejected.Address, rejected.Width, rejected.Kind));
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x12345678u, bus.Peek(address, 4));
        uint frame = cpu.State.A[7];
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x2000u, bus.Peek(frame + 8, 4));
        Assert.Equal(expectedStatus, bus.Peek(frame + 12, 4));

        if (opcode == 0xd190)
        {
            cpu.ExecuteInstruction(); // RTE
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            cpu.ExecuteInstruction();
            Assert.Equal(0x1002u, cpu.State.ProgramCounter);
            Assert.Equal(0x12345679u, bus.Peek(address, 4));
        }
    }

    [Theory]
    [InlineData(0xd1b0, 0x0151, false, false, 0x01450020u)] // ADD.L D0,([A0]), pointer
    [InlineData(0xd1b0, 0x0151, true,  false, 0x01c50020u)] // ADD.L D0,([A0]), operand
    [InlineData(0xd1b0, 0x0151, true,  true,  0x01c50010u)]
    [InlineData(0xd388, 0x4e71, false, false, 0x01450020u)] // ADDX.L -(A0),-(A1), source
    [InlineData(0xd388, 0x4e71, true,  false, 0x01c50020u)] // ADDX.L -(A0),-(A1), destination
    [InlineData(0xd388, 0x4e71, true,  true,  0x01c50010u)]
    public void Mc68060LongwordRmwDistinguishesItsDestinationFromOtherReads(
        ushort opcode, ushort following, bool destination, bool write, uint expectedStatus)
    {
        var bus = NewBus(opcode, following);
        using var cpu = Create(bus, M68kCpuModel.M68060, true);
        cpu.State.A[0] = opcode == 0xd388 ? 0x2004u : 0x2000u;
        cpu.State.A[1] = 0x3004;
        bus.Initialize(0x9000, 0x3000, 4);
        bus.Initialize(0xb000, 0x12345678, 4);
        var kind = write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead;
        bus.Arm(destination ? 0xb000u : 0x9000u, kind);

        cpu.ExecuteInstruction();

        var rejected = Assert.Single(bus.Rejected);
        Assert.Equal((destination ? 0xb000u : 0x9000u, 4, kind),
            (rejected.Address, rejected.Width, rejected.Kind));
        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        Assert.Equal(destination ? 0x3000u : 0x2000u, bus.Peek(frame + 8, 4));
        Assert.Equal(expectedStatus, bus.Peek(frame + 12, 4));
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true,  false)]
    [InlineData(true,  false, false, false)]
    [InlineData(true,  false, true,  false)]
    [InlineData(false, true,  false, false)]
    [InlineData(false, true,  true,  false)]
    [InlineData(true,  true,  false, false)]
    [InlineData(true,  true,  true,  false)]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, true,  true)]
    [InlineData(true,  true,  false, true)]
    [InlineData(true,  true,  true,  true)]
    public void Mc68060MemoryExtendLongwordRestoresStateBeforeRetry(bool subtract, bool sameRegister,
        bool write, bool translationFault)
    {
        const ushort initialSr = M68kCpuState.Supervisor | M68kCpuState.Extend | M68kCpuState.Zero;
        const uint initialDestination = 0x12345678;
        uint source = sameRegister ? 0x3000u : 0x2000u;
        uint destination = sameRegister ? 0x2ffcu : 0x3000u;
        uint initialA0 = source + 4;
        uint initialA1 = sameRegister ? 0x3456u : destination + 4;
        ushort opcode = (ushort)((subtract ? 0x9188 : 0xd188) | (sameRegister ? 0 : 0x0200));
        var bus = NewBus(opcode, 0x4e71); // ADDX.L/SUBX.L -(A0),-(A0/A1)
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        bus.Initialize(Physical(source), 0, 4);
        bus.Initialize(Physical(destination), initialDestination, 4);
        var descriptor = destination < 0x3000 ? 0x4408u : 0x440cu;
        var page = destination < 0x3000 ? 0x9001u : 0xb001u;
        if (translationFault)
            bus.Initialize(descriptor, write ? page | 4 : 0u, 4);
        else
            bus.Arm(Physical(destination), write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead);

        using var cpu = Create(bus, M68kCpuModel.M68060, true);
        cpu.State.StatusRegister = initialSr;
        cpu.State.A[0] = initialA0;
        cpu.State.A[1] = initialA1;
        cpu.ExecuteInstruction();

        Assert.Equal(translationFault ? 0 : 1, bus.Rejected.Count);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        uint frame = cpu.State.A[7];
        Assert.Equal((uint)initialSr, bus.Peek(frame, 2));
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(destination, bus.Peek(frame + 8, 4));
        uint reason = translationFault ? write ? 0x100u : 0x400u : write ? 0x10u : 0x20u;
        Assert.Equal(0x01c50000u | reason, bus.Peek(frame + 12, 4));
        Assert.Equal(initialA0, cpu.State.A[0]);
        Assert.Equal(initialA1, cpu.State.A[1]);
        Assert.Equal(initialDestination, bus.Peek(Physical(destination), 4));

        if (translationFault)
        {
            bus.Initialize(descriptor, page, 4);
            cpu.State.M68040Mmu.Flush();
        }
        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(0x1002u, cpu.State.ProgramCounter);
        Assert.Equal(sameRegister ? destination : source, cpu.State.A[0]);
        Assert.Equal(sameRegister ? initialA1 : destination, cpu.State.A[1]);
        Assert.Equal(M68kCpuState.Supervisor, cpu.State.StatusRegister);
        Assert.Equal(subtract ? initialDestination - 1 : initialDestination + 1, bus.Peek(Physical(destination), 4));

        static uint Physical(uint logical) => logical + (logical < 0x3000 ? 0x7000u : 0x8000u);
    }

    [Theory]
    [InlineData(0xd1a0, false, 0x12345679u, 0x2000)] // ADD.L D0,-(A0)
    [InlineData(0xd1a0, true,  0x12345679u, 0x2000)]
    [InlineData(0x04a0, false, 0x12345677u, 0x2000)] // SUBI.L #1,-(A0)
    [InlineData(0x04a0, true,  0x12345677u, 0x2000)]
    [InlineData(0x44a0, false, 0xedcba988u, 0x2019)] // NEG.L -(A0)
    [InlineData(0x44a0, true,  0xedcba988u, 0x2019)]
    [InlineData(0x46a0, false, 0xedcba987u, 0x2018)] // NOT.L -(A0)
    [InlineData(0x46a0, true,  0xedcba987u, 0x2018)]
    [InlineData(0x42a0, true,  0u,          0x2014)] // CLR.L -(A0)
    public void Mc68060PredecrementLongwordAluRestoresStateBeforeRetry(
        ushort opcode, bool write, uint expectedValue, ushort expectedSr)
    {
        const ushort initialSr = M68kCpuState.Supervisor | M68kCpuState.Extend | M68kCpuState.Zero;
        const uint initialDestination = 0x12345678;
        var immediate = opcode == 0x04a0;
        var bus = NewBus(opcode, immediate ? (ushort)0 : (ushort)0x4e71);
        if (immediate)
            bus.Initialize(0x1004, 0x00014e71, 4);
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        bus.Initialize(0x9000, initialDestination, 4);
        bus.Arm(0x9000, write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead);
        using var cpu = Create(bus, M68kCpuModel.M68060, true);
        cpu.State.StatusRegister = initialSr;
        cpu.State.A[0] = 0x2004;
        cpu.State.D[0] = 1;

        cpu.ExecuteInstruction();

        Assert.Single(bus.Rejected);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        uint frame = cpu.State.A[7];
        Assert.Equal((uint)initialSr, bus.Peek(frame, 2));
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x2000u, bus.Peek(frame + 8, 4));
        uint status = opcode == 0x42a0 ? 0x00c50010u : 0x01c50000u | (write ? 0x10u : 0x20u);
        Assert.Equal(status, bus.Peek(frame + 12, 4));
        Assert.Equal(0x2004u, cpu.State.A[0]);
        Assert.Equal(initialDestination, bus.Peek(0x9000, 4));

        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(immediate ? 0x1006u : 0x1002u, cpu.State.ProgramCounter);
        Assert.Equal(0x2000u, cpu.State.A[0]);
        Assert.Equal(expectedSr, cpu.State.StatusRegister);
        Assert.Equal(expectedValue, bus.Peek(0x9000, 4));
    }

    [Theory]
    [InlineData(0x46a7, 0xedcba987u, 0x01c10010u)] // NOT.L -(A7)
    [InlineData(0x42a7, 0u,          0x00c10010u)] // CLR.L -(A7)
    public void Mc68060PredecrementLongwordFaultRestoresUserStackBeforeSwitchingToSupervisor(
        ushort opcode, uint expectedValue, uint expectedStatus)
    {
        var bus = NewBus(opcode, 0x4e71);
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        bus.Initialize(0x2000, 0x12345678, 4);
        bus.Arm(0x2000, M68kBusAccessKind.CpuDataWrite);
        using var cpu = Create(bus, M68kCpuModel.M68060, false);
        cpu.State.SetUserStackPointer(0x2004);
        cpu.State.StatusRegister = 0;

        cpu.ExecuteInstruction();

        Assert.Single(bus.Rejected);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x2004u, cpu.State.UserStackPointer);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7ff0u, frame);
        Assert.Equal(0u, bus.Peek(frame, 2));
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x2000u, bus.Peek(frame + 8, 4));
        Assert.Equal(expectedStatus, bus.Peek(frame + 12, 4));

        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(0x2004u, cpu.State.A[7]);
        cpu.ExecuteInstruction();
        Assert.Equal(0x1002u, cpu.State.ProgramCounter);
        Assert.Equal(0x2000u, cpu.State.A[7]);
        Assert.Equal(0x2000u, cpu.State.UserStackPointer);
        Assert.Equal(0x8000u, cpu.State.SupervisorStackPointer);
        Assert.Equal(expectedValue, bus.Peek(0x2000, 4));
    }

    [Fact]
    public void Mc68060FallbackRetainsStackModeAndClassifiesTheNextExtendSourceRead()
    {
        var bus = NewBus(0x46a2, 0xd388); // NOT.L -(A2), then ADDX.L -(A0),-(A1)
        using var cpu = Create(bus, M68kCpuModel.M68060, true);
        cpu.State.A[0] = 0x2004;
        cpu.State.A[1] = 0x3004;
        cpu.State.A[2] = 0x2008;
        bus.Initialize(0x9004, 0x12345678, 4);
        bus.Arm(0x9000, M68kBusAccessKind.CpuDataRead);

        cpu.ExecuteInstruction();
        Assert.Equal(0xedcba987u, bus.Peek(0x9004, 4));
        Assert.True(cpu.State.M68060StackModeEnabled);

        cpu.ExecuteInstruction();

        Assert.Single(bus.Rejected);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x1002u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x2000u, bus.Peek(frame + 8, 4));
        Assert.Equal(0x01450020u, bus.Peek(frame + 12, 4));
        Assert.Equal(0x2004u, cpu.State.A[0]);
        Assert.Equal(0x3004u, cpu.State.A[1]);
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, false, false, false)]
    [InlineData(M68kCpuModel.M68040, true,  false, true)]
    [InlineData(M68kCpuModel.M68040, false, true,  false)]
    [InlineData(M68kCpuModel.M68040, true,  true,  true)]
    [InlineData(M68kCpuModel.M68060, false, false, false)]
    [InlineData(M68kCpuModel.M68060, true,  false, true)]
    [InlineData(M68kCpuModel.M68060, false, true,  false)]
    [InlineData(M68kCpuModel.M68060, true,  true,  true)]
    public void CmpmLongSecondReadFaultRestartsWithOriginalSource(
        M68kCpuModel model, bool sameRegister, bool split, bool missingPage)
    {
        const ushort initialStatus = M68kCpuState.Supervisor | M68kCpuState.Extend | M68kCpuState.Negative;
        const uint value = 0x76543210;
        uint destination = split ? 0x2ffeu : 0x3000u;
        uint source = sameRegister ? destination - 4 : 0x2000u;
        uint faultAddress = split ? 0x3000u : destination;
        var bus = NewBus(sameRegister ? (ushort)0xb188 : (ushort)0xb388, 0x4e71); // CMPM.L
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        bus.Initialize(Physical(source), value, 4);
        if (split)
        {
            bus.Initialize(Physical(destination), value >> 16, 2);
            bus.Initialize(Physical(faultAddress), value & 0xffff, 2);
        }
        else
        {
            bus.Initialize(Physical(destination), value, 4);
        }
        if (missingPage)
            bus.Initialize(0x440c, 0, 4);
        else
            bus.Arm(Physical(faultAddress), M68kBusAccessKind.CpuDataRead);

        using var cpu = Create(bus, model, true);
        cpu.State.StatusRegister = initialStatus;
        cpu.State.A[0] = source;
        cpu.State.A[1] = destination;
        cpu.ExecuteInstruction();

        if (missingPage)
            Assert.Empty(bus.Rejected);
        else
        {
            var rejected = Assert.Single(bus.Rejected);
            Assert.Equal((Physical(faultAddress), split ? 2 : 4, M68kBusAccessKind.CpuDataRead),
                (rejected.Address, rejected.Width, rejected.Kind));
        }
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        uint frame = cpu.State.A[7];
        bool is040 = model == M68kCpuModel.M68040;
        Assert.Equal((uint)initialStatus, bus.Peek(frame, 2));
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(is040 ? 0x7008u : 0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(destination, bus.Peek(frame + (is040 ? 20u : 8u), 4));
        Assert.Equal(source, cpu.State.A[0]);
        Assert.Equal(destination, cpu.State.A[1]);
        Assert.Equal(1, SourceReads());

        if (missingPage)
        {
            bus.Initialize(0x440c, 0xb001, 4);
            cpu.State.M68040Mmu.Flush();
        }
        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(0x1002u, cpu.State.ProgramCounter);
        Assert.Equal(sameRegister ? destination + 4 : source + 4, cpu.State.A[0]);
        Assert.Equal(sameRegister ? destination : destination + 4, cpu.State.A[1]);
        Assert.Equal(M68kCpuState.Supervisor | M68kCpuState.Extend | M68kCpuState.Zero, cpu.State.StatusRegister);
        Assert.Equal(2, SourceReads());

        int SourceReads() => bus.Accesses.Count(a =>
            a.Address == Physical(source) && a.Kind == M68kBusAccessKind.CpuDataRead);

        static uint Physical(uint logical) => logical + (logical < 0x3000 ? 0x7000u : 0x8000u);
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, false, false, true,  false)]
    [InlineData(M68kCpuModel.M68040, true,  false, true,  false)]
    [InlineData(M68kCpuModel.M68040, false, true,  true,  false)]
    [InlineData(M68kCpuModel.M68040, true,  true,  true,  false)]
    [InlineData(M68kCpuModel.M68040, false, false, true,  true)]
    [InlineData(M68kCpuModel.M68060, false, false, true,  false)]
    [InlineData(M68kCpuModel.M68060, true,  true,  true,  false)]
    [InlineData(M68kCpuModel.M68060, false, false, false, false)]
    [InlineData(M68kCpuModel.M68060, true,  false, false, false)]
    [InlineData(M68kCpuModel.M68060, false, true,  false, false)]
    [InlineData(M68kCpuModel.M68060, true,  true,  false, false)]
    [InlineData(M68kCpuModel.M68060, false, false, false, true)]
    public void MoveLongDestinationFaultUsesModelSpecificContinuation(M68kCpuModel model,
        bool predecrement, bool sameRegister, bool translationFault, bool split)
    {
        const ushort initialStatus = M68kCpuState.Supervisor | M68kCpuState.Extend | M68kCpuState.Negative;
        const uint value = 0x76543210;
        uint source = sameRegister && !predecrement ? 0x2ffcu : 0x2000u;
        uint destination = split ? 0x2ffeu : sameRegister && predecrement ? source : 0x3000u;
        uint faultAddress = split ? 0x3000u : destination;
        uint originalA1 = predecrement ? destination + 4 : destination;
        ushort opcode = (ushort)((predecrement ? 0x2118 : 0x20d8) | (sameRegister ? 0 : 0x0200));
        var bus = NewBus(opcode, 0x4e71); // MOVE.L (A0)+,(An)+ or (A0)+,-(An)
        bool writeback = model == M68kCpuModel.M68040;
        if (writeback)
            InstallWb2LongHandler(bus);
        else
            bus.Initialize(0x6000, 0x4e73, 2); // RTE
        bus.Initialize(0x4408, 0x9041, 4); // Cache-inhibited precise on the 060.
        bus.Initialize(0x440c, 0xb041, 4);
        bus.Initialize(Physical(source), value, 4);
        var descriptor = faultAddress < 0x3000 ? 0x4408u : 0x440cu;
        var page = faultAddress < 0x3000 ? 0x9041u : 0xb041u;
        if (translationFault)
            bus.Initialize(descriptor, source == destination ? page | 4 : 0u, 4);
        else
            bus.Arm(Physical(faultAddress), M68kBusAccessKind.CpuDataWrite);

        using var cpu = Create(bus, model, true);
        cpu.State.StatusRegister = initialStatus;
        cpu.State.A[0] = source;
        cpu.State.A[1] = originalA1;
        cpu.ExecuteInstruction();

        if (translationFault)
            Assert.Empty(bus.Rejected);
        else
        {
            var rejected = Assert.Single(bus.Rejected);
            Assert.Equal((Physical(faultAddress), split ? 2 : 4, M68kBusAccessKind.CpuDataWrite),
                (rejected.Address, rejected.Width, rejected.Kind));
        }
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        uint frame = cpu.State.A[7];
        uint finalDestination = predecrement ? destination : destination + 4;
        uint finalA0 = sameRegister ? finalDestination : source + 4;
        uint finalA1 = sameRegister ? originalA1 : finalDestination;
        Assert.Equal(writeback ? (uint)(initialStatus & ~M68kCpuState.Negative) : initialStatus, bus.Peek(frame, 2));
        Assert.Equal(writeback ? 0x1002u : 0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(writeback ? 0x7008u : 0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(destination, bus.Peek(frame + (writeback ? 20u : 8u), 4));
        Assert.Equal(writeback ? finalA0 : source, cpu.State.A[0]);
        Assert.Equal(writeback ? finalA1 : originalA1, cpu.State.A[1]);
        Assert.Equal(1, SourceReads());

        if (translationFault)
        {
            bus.Initialize(descriptor, page, 4);
            cpu.State.M68040Mmu.Flush();
        }
        if (writeback)
        {
            Assert.Equal(0x85u, bus.Peek(frame + 16, 2));
            Assert.Equal(destination, bus.Peek(frame + 32, 4));
            Assert.Equal(value, bus.Peek(frame + 36, 4));
            cpu.ExecuteInstruction(); // Read WB2A.
            cpu.ExecuteInstruction(); // Complete WB2.
        }
        cpu.ExecuteInstruction(); // RTE
        if (!writeback)
        {
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            cpu.ExecuteInstruction(); // Restart the 060 instruction.
        }
        Assert.Equal(0x1002u, cpu.State.ProgramCounter);
        Assert.Equal(finalA0, cpu.State.A[0]);
        Assert.Equal(finalA1, cpu.State.A[1]);
        Assert.Equal(M68kCpuState.Supervisor | M68kCpuState.Extend, cpu.State.StatusRegister);
        Assert.Equal(writeback ? 1 : 2, SourceReads());
        uint copied = split
            ? (bus.Peek(Physical(destination), 2) << 16) | bus.Peek(Physical(faultAddress), 2)
            : bus.Peek(Physical(destination), 4);
        Assert.Equal(value, copied);

        int SourceReads() => bus.Accesses.Count(a =>
            a.Address == Physical(source) && a.Width == 4 && a.Kind == M68kBusAccessKind.CpuDataRead);

        static uint Physical(uint logical) => logical + (logical < 0x3000 ? 0x7000u : 0x8000u);
    }

    [Theory]
    [InlineData(false, false, false)] // ESB clear at reset, no paging.
    [InlineData(true,  false, false)] // ESB set, TCR.DCO selects precise.
    [InlineData(true,  true,  false)] // ESB set, DTT selects precise.
    [InlineData(true,  false, true)]  // ESB set, destination PTE selects precise.
    public void Mc68060MoveLongPreciseWriteRestartsIndependentlyOfPaging(
        bool enableStoreBuffer, bool transparent, bool paged)
    {
        const uint value = 0x12345678;
        var bus = NewBus(0x22d8, 0x4e71); // MOVE.L (A0)+,(A1)+
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        using var cpu = Create(bus, M68kCpuModel.M68060, paged);
        cpu.State.A[0] = 0x2000;
        cpu.State.A[1] = 0x3000;
        uint physicalSource = paged ? 0x9000u : 0x2000u;
        uint physicalDestination = paged ? 0xb000u : 0x3000u;
        bus.Initialize(physicalSource, value, 4);
        if (enableStoreBuffer)
        {
            cpu.State.CacheControlRegister = 0x20000000;
            if (transparent)
                cpu.State.M68040Mmu.DataTransparentTranslation0 = 0xa040;
            else if (paged)
                bus.Initialize(0x440c, 0xb041, 4);
            else
                cpu.State.M68040Mmu.TranslationControl = 0x0200;
        }
        bus.Arm(physicalDestination, M68kBusAccessKind.CpuDataWrite);

        cpu.ExecuteInstruction();

        Assert.Single(bus.Rejected);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x3000u, bus.Peek(frame + 8, 4));
        Assert.Equal(0x00c50010u | (transparent ? 4u : 0u), bus.Peek(frame + 12, 4));
        Assert.Equal(0x2000u, cpu.State.A[0]);
        Assert.Equal(0x3000u, cpu.State.A[1]);

        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(0x1002u, cpu.State.ProgramCounter);
        Assert.Equal(0x2004u, cpu.State.A[0]);
        Assert.Equal(0x3004u, cpu.State.A[1]);
        Assert.Equal(value, bus.Peek(physicalDestination, 4));
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, false)]
    [InlineData(M68kCpuModel.M68040, true)]
    [InlineData(M68kCpuModel.M68060, false)]
    [InlineData(M68kCpuModel.M68060, true)]
    public void MoveLongReadFaultRestartsPredecrementSourceOrIndirectDestination(M68kCpuModel model, bool indirect)
    {
        const uint value = 0x76543210;
        var bus = indirect
            ? NewBus(0x2398, 0x0151) // MOVE.L (A0)+,([A1])
            : NewBus(0x2020, 0x4e71); // MOVE.L -(A0),D0
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        bus.Initialize(0x9000, value, 4);
        bus.Initialize(0xb000, 0x2100, 4);
        bus.Arm(indirect ? 0xb000u : 0x9000u, M68kBusAccessKind.CpuDataRead);
        using var cpu = Create(bus, model, true);
        uint originalA0 = indirect ? 0x2000u : 0x2004u;
        cpu.State.A[0] = originalA0;
        cpu.State.A[1] = 0x3000;
        cpu.State.D[0] = 0x11223344;

        cpu.ExecuteInstruction();

        Assert.Single(bus.Rejected);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(originalA0, cpu.State.A[0]);
        Assert.Equal(0x11223344u, cpu.State.D[0]);

        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(indirect ? 0x1004u : 0x1002u, cpu.State.ProgramCounter);
        Assert.Equal(indirect ? 0x2004u : 0x2000u, cpu.State.A[0]);
        Assert.Equal(0x3000u, cpu.State.A[1]);
        Assert.Equal(value, indirect ? bus.Peek(0x9100, 4) : cpu.State.D[0]);
    }

    [Theory]
    [InlineData(false, false, 0x09c50020u)]
    [InlineData(true,  false, 0x09c50010u)]
    [InlineData(false, true,  0x09c50400u)]
    public void Mc68060SplitLongwordRmwFaultDescribesOriginalOperand(bool write, bool invalidPage, uint expectedStatus)
    {
        var bus = NewBus(0xd190, 0x4e71); // ADD.L D0,(A0)
        using var cpu = Create(bus, M68kCpuModel.M68060, true);
        cpu.State.A[0] = 0x2ffe;
        var kind = write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead;
        if (invalidPage)
            bus.Initialize(0x440c, 0, 4);
        else
            bus.Arm(0xb000, kind);

        cpu.ExecuteInstruction();

        if (invalidPage)
            Assert.Empty(bus.Rejected);
        else
        {
            var rejected = Assert.Single(bus.Rejected);
            Assert.Equal((0xb000u, 2, kind), (rejected.Address, rejected.Width, rejected.Kind));
        }

        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x2ffeu, bus.Peek(frame + 8, 4));
        Assert.Equal(expectedStatus, bus.Peek(frame + 12, 4));
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, false, false, 0)]
    [InlineData(M68kCpuModel.M68040, true,  false, 0)]
    [InlineData(M68kCpuModel.M68040, false, false, 1)]
    [InlineData(M68kCpuModel.M68040, true,  false, 1)]
    [InlineData(M68kCpuModel.M68040, false, true,  2)]
    [InlineData(M68kCpuModel.M68040, true,  true,  2)]
    [InlineData(M68kCpuModel.M68040, false, true,  3)]
    [InlineData(M68kCpuModel.M68040, true,  true,  3)]
    [InlineData(M68kCpuModel.M68060, false, false, 0)]
    [InlineData(M68kCpuModel.M68060, true,  false, 0)]
    [InlineData(M68kCpuModel.M68060, false, false, 1)]
    [InlineData(M68kCpuModel.M68060, true,  false, 1)]
    [InlineData(M68kCpuModel.M68060, false, true,  2)]
    [InlineData(M68kCpuModel.M68060, true,  true,  2)]
    [InlineData(M68kCpuModel.M68060, false, true,  3)]
    [InlineData(M68kCpuModel.M68060, true,  true,  3)]
    public void LongwordUsesAlignedBusTransfers(M68kCpuModel model, bool write, bool paged, int offset)
    {
        const uint value = 0x12345678;
        uint address = 0x2000u + (uint)offset;
        uint physical = paged ? address + 0x7000u : address;
        var bus = NewBus(write ? (ushort)0x2080 : (ushort)0x2010, 0x4e71);
        bus.Initialize(physical, write ? 0u : value, 4);
        using var cpu = Create(bus, model, paged);
        cpu.State.A[0] = address;
        cpu.State.D[0] = write ? value : 0;
        var kind = write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead;

        cpu.ExecuteInstruction();

        Assert.Equal(0x1002u, cpu.State.ProgramCounter);
        (uint Address, int Width, uint Value)[] expected = offset switch
        {
            0 => [(physical, 4, value)],
            2 => [(physical, 2, 0x1234u), (physical + 2, 2, 0x5678u)],
            _ => [(physical, 1, 0x12u), (physical + 1, 2, 0x3456u), (physical + 3, 1, 0x78u)]
        };
        Assert.Equal(expected, bus.Accesses
            .Where(a => a.Kind == kind && unchecked(a.Address - physical) < 4)
            .Select(a => (a.Address, a.Width, a.Value)));
        Assert.Equal(value, write ? bus.Peek(physical, 4) : cpu.State.D[0]);
    }

    [Theory]
    [InlineData(false, false, 0, 1)]
    [InlineData(false, true,  1, 2)]
    [InlineData(false, false, 3, 1)]
    [InlineData(true,  true,  0, 1)]
    [InlineData(true,  false, 1, 2)]
    [InlineData(true,  true,  3, 1)]
    public void Mc68040SamePageLongwordPhysicalFaultKeepsTheOriginalOperandInFormat7(
        bool write, bool paged, uint faultOffset, int faultWidth)
    {
        const uint value = 0x12345678;
        const uint address = 0x2001;
        uint physical = paged ? 0x9001u : address;
        var bus = NewBus(write ? (ushort)0x2080 : (ushort)0x2010, 0x4e71);
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        bus.Initialize(physical, write ? 0u : value, 4);
        using var cpu = Create(bus, M68kCpuModel.M68040, paged);
        cpu.State.A[0] = address;
        cpu.State.D[0] = write ? value : 0x89abcdefu;
        var kind = write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead;
        bus.Arm(physical + faultOffset, kind);

        cpu.ExecuteInstruction();

        var rejected = Assert.Single(bus.Rejected);
        Assert.Equal((physical + faultOffset, faultWidth, kind), (rejected.Address, rejected.Width, rejected.Kind));
        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        Assert.Equal(write ? 0x1002u : 0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(write ? 5u : 0x105u, bus.Peek(frame + 12, 2));
        Assert.Equal(write ? 0x85u : 0u, bus.Peek(frame + 18, 2));
        Assert.Equal(address, bus.Peek(frame + 20, 4));
        int accepted = faultOffset == 0 ? 0 : faultOffset == 1 ? 1 : 2;
        Assert.Equal(accepted, OperandTransfers());
        if (write)
        {
            uint partial = faultOffset == 0 ? 0u : faultOffset == 1 ? 0x12000000u : 0x12345600u;
            Assert.Equal(partial, bus.Peek(physical, 4));
            Assert.Equal(address, bus.Peek(frame + 40, 4));
            uint data = bus.Peek(frame + 44, 4);
            Assert.Equal(0x78123456u, data);
            bus.Initialize(physical, (data << 8) | (data >> 24), 4); // Guest completes WB1.
        }
        else
        {
            Assert.Equal(0x89abcdefu, cpu.State.D[0]);
        }

        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(write ? 0x1002u : 0x1000u, cpu.State.ProgramCounter);
        if (!write)
            cpu.ExecuteInstruction();
        Assert.Equal(0x1002u, cpu.State.ProgramCounter);
        Assert.Equal(value, write ? bus.Peek(physical, 4) : cpu.State.D[0]);
        Assert.Equal(accepted + (write ? 0 : 3), OperandTransfers());

        int OperandTransfers() => bus.Accesses.Count(a =>
            a.Kind == kind && unchecked(a.Address - physical) < 4);
    }

    [Theory]
    [InlineData(false, false, 0, 1)]
    [InlineData(false, false, 1, 2)]
    [InlineData(false, true,  3, 1)]
    [InlineData(true,  true,  0, 1)]
    [InlineData(true,  true,  1, 2)]
    [InlineData(true,  false, 3, 1)]
    public void Mc68060SamePageLongwordFaultReportsOriginalOperandAndRejectsOnlyTheFailingTransfer(
        bool write, bool paged, uint faultOffset, int faultWidth)
    {
        const uint value = 0x12345678;
        const uint address = 0x2001;
        uint physical = paged ? 0x9001u : address;
        var bus = NewBus(write ? (ushort)0x2080 : (ushort)0x2010, 0x4e71);
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        bus.Initialize(physical, write ? 0u : value, 4);
        using var cpu = Create(bus, M68kCpuModel.M68060, paged);
        cpu.State.A[0] = address;
        cpu.State.D[0] = write ? value : 0x89abcdefu;
        var kind = write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead;
        bus.Arm(physical + faultOffset, kind);

        cpu.ExecuteInstruction();

        var rejected = Assert.Single(bus.Rejected);
        Assert.Equal((physical + faultOffset, faultWidth, kind), (rejected.Address, rejected.Width, rejected.Kind));
        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(address, bus.Peek(frame + 8, 4));
        uint status = (write ? 0x00c50010u : 0x01450020u) | (faultOffset == 0 ? 0u : 0x08000000u);
        Assert.Equal(status, bus.Peek(frame + 12, 4));
        int accepted = faultOffset == 0 ? 0 : faultOffset == 1 ? 1 : 2;
        Assert.Equal(accepted, bus.Accesses.Count(a =>
            a.Kind == kind && unchecked(a.Address - physical) < 4));
        if (write)
        {
            uint partial = faultOffset == 0 ? 0u : faultOffset == 1 ? 0x12000000u : 0x12345600u;
            Assert.Equal(partial, bus.Peek(physical, 4));
        }
        else
            Assert.Equal(0x89abcdefu, cpu.State.D[0]);

        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(0x1002u, cpu.State.ProgramCounter);
        Assert.Equal(value, write ? bus.Peek(physical, 4) : cpu.State.D[0]);
        Assert.Equal(accepted + 3, bus.Accesses.Count(a =>
            a.Kind == kind && unchecked(a.Address - physical) < 4));
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, false, 3)]
    [InlineData(M68kCpuModel.M68040, true, 3)]
    [InlineData(M68kCpuModel.M68040, false, 5)]
    [InlineData(M68kCpuModel.M68040, true, 5)]
    [InlineData(M68kCpuModel.M68060, false, 3)]
    [InlineData(M68kCpuModel.M68060, true, 3)]
    [InlineData(M68kCpuModel.M68060, false, 5)]
    [InlineData(M68kCpuModel.M68060, true, 5)]
    public void MisalignedMovesLongwordPreservesAlternateSpaceForEveryTransfer(
        M68kCpuModel model, bool write, byte functionCode)
    {
        const uint value = 0x12345678;
        const uint address = 0x2003;
        uint physical = functionCode == 3 ? address : 0x9003u;
        var bus = NewBus(0x0e90, write ? (ushort)0x0800 : (ushort)0x0000); // MOVES.L (A0),D0 or D0,(A0)
        bus.Initialize(physical, write ? 0u : value, 4);
        using var cpu = Create(bus, model, true);
        cpu.State.A[0] = address;
        cpu.State.D[0] = write ? value : 0;
        cpu.State.SourceFunctionCode = functionCode;
        cpu.State.DestinationFunctionCode = functionCode;
        var kind = write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead;
        bus.Arm(physical + 1, kind);

        cpu.ExecuteInstruction();

        var rejected = Assert.Single(bus.Rejected);
        Assert.Equal((physical + 1, 2, kind), (rejected.Address, rejected.Width, rejected.Kind));
        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        uint transfer = functionCode == 3 ? 0x13u : 0x05u;
        if (model == M68kCpuModel.M68040)
        {
            Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
            Assert.Equal((write ? 0u : 0x0100u) | transfer, bus.Peek(frame + 12, 2));
            Assert.Equal(address, bus.Peek(frame + 20, 4));
            if (write)
            {
                Assert.Equal(0x80u | transfer, bus.Peek(frame + 18, 2));
                Assert.Equal(address, bus.Peek(frame + 40, 4));
                Assert.Equal(0x34567812u, bus.Peek(frame + 44, 4));
            }
        }
        else
        {
            Assert.Equal(address, bus.Peek(frame + 8, 4));
            Assert.Equal((write ? 0x08c00010u : 0x09400020u) | (transfer << 16), bus.Peek(frame + 12, 4));
        }
        var first = Assert.Single(bus.Accesses.Where(a =>
            a.Kind == kind && unchecked(a.Address - physical) < 4));
        Assert.Equal((physical, 1, 0x12u), (first.Address, first.Width, first.Value));
    }

    [Theory]
    [InlineData(false, false, false, 0x01450024u)]
    [InlineData(false, true, false, 0x00c50014u)]
    [InlineData(false, true, true, 0x00c50104u)]
    [InlineData(true, false, false, 0x01450024u)]
    [InlineData(true, true, false, 0x00c50014u)]
    [InlineData(true, true, true, 0x00c50104u)]
    public void Mc68060LongwordFaultReportsTransparentTranslation(
        bool paged, bool write, bool writeProtected, uint expectedStatus)
    {
        const uint address = 0x01002000;
        var bus = NewBus(write ? (ushort)0x2080 : (ushort)0x2010, 0x4e71);
        using var cpu = Create(bus, M68kCpuModel.M68060, paged);
        cpu.State.M68040Mmu.DataTransparentTranslation0 = 0x0100a000u | (writeProtected ? 4u : 0u);
        cpu.State.A[0] = address;
        if (!writeProtected)
            bus.Arm(address, write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead);

        cpu.ExecuteInstruction();

        Assert.Equal(writeProtected ? 0 : 1, bus.Rejected.Count);
        Assert.DoesNotContain(bus.Accesses, access => access.Address == address);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(address, bus.Peek(frame + 8, 4));
        Assert.Equal(expectedStatus, bus.Peek(frame + 12, 4));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 2)]
    [InlineData(false, 4)]
    [InlineData(true, 0)]
    [InlineData(true, 2)]
    [InlineData(true, 4)]
    public void Mc68060DistinguishesOpcodeAndLongImmediateFetchFaults(bool paged, uint faultOffset)
    {
        const uint opcodeAddress = 0x1002;
        uint opcodePhysical = paged ? 0xa002u : opcodeAddress;
        var bus = NewBus(0x4e71, 0x4e71);
        bus.Initialize(opcodePhysical, 0x203c, 2); // MOVE.L #$12345678,D0
        bus.Initialize(opcodePhysical + 2, 0x12345678, 4);
        bus.Initialize(paged ? 0xc000u : 0x6000u, 0x4e73, 2);
        bus.Initialize(0x4404, 0xa001, 4);
        bus.Initialize(0x4418, 0xc001, 4);
        using var cpu = Create(bus, M68kCpuModel.M68060, paged, opcodeAddress);
        cpu.State.M68040Mmu.InstructionTransparentTranslation0 = 0;
        cpu.State.D[0] = 0x87654321;
        bus.Arm(opcodePhysical + faultOffset, M68kBusAccessKind.CpuInstructionFetch);

        cpu.ExecuteInstruction();

        Assert.Single(bus.Rejected);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x87654321u, cpu.State.D[0]);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(opcodeAddress, bus.Peek(frame + 2, 4));
        Assert.Equal(opcodeAddress, bus.Peek(frame + 8, 4));
        Assert.Equal(faultOffset != 0 ? 0x09268020u : 0x01268020u, bus.Peek(frame + 12, 4));

        cpu.ExecuteInstruction(); // RTE retries the opcode and extension.
        Assert.Equal(opcodeAddress, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(0x12345678u, cpu.State.D[0]);
    }

    [Fact]
    public void Mc68060PageFaultOnLongImmediateIdentifiesTheOpcode()
    {
        const uint opcodeAddress = 0x1ffe;
        var bus = NewBus(0x4e71, 0x4e71);
        bus.Initialize(0xaffc, 0x4e71203c, 4); // The immediate begins on the next page.
        bus.Initialize(0x4404, 0xa001, 4);
        bus.Initialize(0x4408, 0, 4);
        bus.Initialize(0x4418, 0xc001, 4);
        bus.Initialize(0xc000, 0x4e73, 2);
        using var cpu = Create(bus, M68kCpuModel.M68060, true, opcodeAddress);
        cpu.State.M68040Mmu.InstructionTransparentTranslation0 = 0;

        cpu.ExecuteInstruction();

        Assert.Empty(bus.Rejected);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(opcodeAddress, bus.Peek(frame + 2, 4));
        Assert.Equal(opcodeAddress, bus.Peek(frame + 8, 4));
        Assert.Equal(0x09268400u, bus.Peek(frame + 12, 4));

        bus.Initialize(0x4408, 0xb001, 4);
        bus.Initialize(0xb000, 0x12345678, 4);
        cpu.State.M68040Mmu.Flush();
        cpu.ExecuteInstruction();
        Assert.Equal(opcodeAddress, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(0x12345678u, cpu.State.D[0]);
    }

    [Theory]
    [InlineData(0x7012, false)] // MOVEQ #$12,D0, followed by a faulting opcode.
    [InlineData(0x7012, true)]
    [InlineData(0x203c, false)] // MOVE.L #imm,D0, which needs the faulting word.
    [InlineData(0x203c, true)]
    [InlineData(0x6004, false)] // BRA.S, which discards the faulting word.
    [InlineData(0x6004, true)]
    public void Mc68060DeliversSpeculativeFetchFaultOnlyWhenWordIsNeeded(ushort opcode, bool batch)
    {
        var bus = NewBus(0x4e7b, 0x1002, new CodeFaultBus()); // MOVEC D1,CACR
        bus.Initialize(0x1004, (uint)opcode << 16 | 0x1234, 4);
        bus.Initialize(0x1008, 0x56784e71, 4);
        using var cpu = Create(bus, M68kCpuModel.M68060, true);
        var boundary = new PlanTierBatchBoundary();
        cpu.State.D[1] = 0x8000;
        ExecuteNextInstruction();
        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        bus.Arm(0x1006, M68kBusAccessKind.CpuInstructionFetch);

        ExecuteNextInstruction();

        Assert.Single(bus.Rejected);
        if (opcode == 0x7012)
        {
            Assert.Equal(0x12u, cpu.State.D[0]);
            Assert.Equal(0x1006u, cpu.State.ProgramCounter);
            ExecuteNextInstruction();
        }
        else if (opcode == 0x6004)
        {
            Assert.Equal(0x100au, cpu.State.ProgramCounter);
            ExecuteNextInstruction();
            Assert.Equal(0x100cu, cpu.State.ProgramCounter);
            Assert.Single(bus.Rejected);
            return;
        }

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Single(bus.Rejected);
        Assert.DoesNotContain(bus.Accesses, access => !access.Write && access.Address == 0x1006);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(opcode == 0x203c ? 0x1004u : 0x1006u, bus.Peek(frame + 2, 4));
        Assert.Equal(opcode == 0x203c ? 0x1004u : 0x1006u, bus.Peek(frame + 8, 4));
        Assert.Equal(opcode == 0x203c ? 0x09268024u : 0x01268024u, bus.Peek(frame + 12, 4));

        void ExecuteNextInstruction()
        {
            if (batch)
                Assert.Equal(1, ((IM68kBatchCore)cpu).ExecuteInstructions(1, null, boundary));
            else
                cpu.ExecuteInstruction();
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void Mc68040CasLongPhysicalWriteFaultCompletesThroughWb1(bool equal, bool split)
    {
        const uint oldValue = 0x12345678;
        const uint updateValue = 0x89abcdef;
        uint address = split ? 0x2ffeu : 0x2000u;
        uint physical = split ? 0x9ffeu : 0x9000u;
        uint writeback = equal ? updateValue : oldValue;
        var bus = NewBus(0x0ee0, 0x0080); // CAS.L D0,D2,-(A0)
        if (split)
        {
            bus.Initialize(physical, oldValue >> 16, 2);
            bus.Initialize(0xb000, oldValue & 0xffff, 2);
            bus.Arm(0xb000, M68kBusAccessKind.CpuDataWrite);
            // Undo WB1's rotation to reconstruct the split operand.
            bus.Initialize(0x6000, 0x246f0028, 4); // MOVEA.L 40(A7),A2
            bus.Initialize(0x6004, 0x202f002c, 4); // MOVE.L 44(A7),D0
            bus.Initialize(0x6008, 0x48402480, 4); // SWAP D0, MOVE.L D0,(A2)
            bus.Initialize(0x600c, 0x4e73, 2); // RTE
        }
        else
        {
            bus.Initialize(physical, oldValue, 4);
            bus.Arm(physical, M68kBusAccessKind.CpuDataWrite);
            InstallLongWritebackHandler(bus, 40);
        }
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = address + 4;
        cpu.State.D[0] = equal ? oldValue : oldValue - 1;
        cpu.State.D[2] = updateValue;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Single(bus.Rejected);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x0205u, bus.Peek(frame + 12, 2));
        Assert.Equal(address, bus.Peek(frame + 20, 4));
        Assert.Equal(0x85u, bus.Peek(frame + 18, 2));
        Assert.Equal(address, bus.Peek(frame + 40, 4));
        Assert.Equal(split ? (writeback >> 16) | (writeback << 16) : writeback, bus.Peek(frame + 44, 4));
        Assert.Equal(0x1004u, bus.Peek(frame + 2, 4));
        Assert.Equal(oldValue, cpu.State.D[0]);

        int readsBeforeHandler = bus.Accesses.Count(a => !a.Write && (a.Address == physical || a.Address == 0xb000));
        for (int instruction = 0; instruction < (split ? 5 : 3); instruction++)
            cpu.ExecuteInstruction();
        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(address, cpu.State.A[0]);
        Assert.Equal(equal, cpu.State.GetFlag(M68kCpuState.Zero));
        Assert.Equal(readsBeforeHandler, bus.Accesses.Count(a => !a.Write && (a.Address == physical || a.Address == 0xb000)));
        Assert.Equal(writeback, split ? bus.Peek(physical, 2) << 16 | bus.Peek(0xb000, 2) : bus.Peek(physical, 4));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void Mc68040Cas2LongPhysicalWriteFaultRetainsPendingOperands(bool equal, bool firstStore)
    {
        const uint old1 = 0x12345678;
        const uint old2 = 0x78654321;
        const uint update1 = 0x89abcdef;
        const uint update2 = 0xfedcba98;
        var bus = NewBus(0x0efc, 0x8080); // CAS2.L D0:D1,D2:D3,(A0):(A1)
        bus.Initialize(0x1004, 0x90c1, 2);
        bus.Initialize(0x9000, old1, 4);
        bus.Initialize(0xb000, old2, 4);
        bus.Arm(firstStore ? 0xb000u : 0x9000u, M68kBusAccessKind.CpuDataWrite);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = 0x2000;
        cpu.State.A[1] = 0x3000;
        cpu.State.D[0] = equal ? old1 : old1 - 1;
        cpu.State.D[1] = old2;
        cpu.State.D[2] = update1;
        cpu.State.D[3] = update2;
        InstallLongWritebackHandler(bus, 40);
        if (firstStore)
        {
            bus.Initialize(0x6008, 0x246f0020, 4); // MOVEA.L 32(A7),A2
            bus.Initialize(0x600c, 0x24af0024, 4); // MOVE.L 36(A7),(A2)
            bus.Initialize(0x6010, 0x4e73, 2); // RTE
        }

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Single(bus.Rejected);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x0205u, bus.Peek(frame + 12, 2));
        Assert.Equal(firstStore ? 0x3000u : 0x2000u, bus.Peek(frame + 20, 4));
        Assert.Equal(0x85u, bus.Peek(frame + 18, 2));
        Assert.Equal(firstStore ? 0x3000u : 0x2000u, bus.Peek(frame + 40, 4));
        Assert.Equal(firstStore ? update2 : equal ? update1 : old1, bus.Peek(frame + 44, 4));
        Assert.Equal(firstStore ? 0x85u : 0u, bus.Peek(frame + 16, 2));
        Assert.Equal(firstStore ? 0x2000u : 0u, bus.Peek(frame + 32, 4));
        Assert.Equal(firstStore ? update1 : 0u, bus.Peek(frame + 36, 4));
        Assert.Equal(0x1006u, bus.Peek(frame + 2, 4));
        Assert.Equal(old1, bus.Peek(0x9000, 4));
        Assert.Equal(equal && !firstStore ? update2 : old2, bus.Peek(0xb000, 4));

        for (int instruction = 0; instruction < (firstStore ? 5 : 3); instruction++)
            cpu.ExecuteInstruction();
        Assert.Equal(0x1006u, cpu.State.ProgramCounter);
        Assert.Equal(equal, cpu.State.GetFlag(M68kCpuState.Zero));
        Assert.Equal(old1, cpu.State.D[0]);
        Assert.Equal(old2, cpu.State.D[1]);
        var operandAccesses = bus.Accesses.Where(a => a.Address is 0x9000 or 0xb000);
        Assert.Equal(equal
                ? new[] { (0xb000u, false, old2), (0x9000u, false, old1), (0xb000u, true, update2), (0x9000u, true, update1) }
                : new[] { (0xb000u, false, old2), (0x9000u, false, old1), (0x9000u, true, old1) },
            operandAccesses.Select(a => (a.Address, a.Write, a.Value)));
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, false)]
    [InlineData(M68kCpuModel.M68040, true)]
    [InlineData(M68kCpuModel.M68060, false)]
    [InlineData(M68kCpuModel.M68060, true)]
    public void CasLongReadFaultRetriesWithOriginalPredecrementBase(M68kCpuModel model, bool paged)
    {
        const uint oldValue = 0x12345678;
        const uint newValue = 0x89abcdef;
        uint physical = paged ? 0x9000u : 0x2000u;
        int register = paged ? 0 : 7;
        ushort sr = paged ? (ushort)0x201f : (ushort)0x001f;
        var bus = NewBus((ushort)(0x0ee0 | register), 0x0080); // CAS.L D0,D2,-(An)
        bus.Initialize(physical, oldValue, 4);
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        if (paged)
            bus.Initialize(0x4408, 0x9005, 4);
        else
            bus.Arm(physical, M68kBusAccessKind.CpuDataRead);
        using var cpu = Create(bus, model, paged);
        if (!paged)
            cpu.State.SetUserStackPointer(0x2004);
        cpu.State.StatusRegister = sr;
        cpu.State.A[register] = 0x2004;
        cpu.State.D[0] = oldValue;
        cpu.State.D[2] = newValue;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        Assert.Equal((uint)sr, bus.Peek(frame, 2));
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x2004u, paged ? cpu.State.A[register] : cpu.State.UserStackPointer);
        Assert.DoesNotContain(bus.Accesses, access => access.Address == physical);

        if (paged)
        {
            bus.Initialize(0x4408, 0x9001, 4);
            cpu.State.M68040Mmu.Flush();
        }
        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(0x2000u, cpu.State.A[register]);
        Assert.Equal(newValue, bus.Peek(physical, 4));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Mc68060CasLongWriteFaultRestartsWithOriginalCompareAndAddress(bool predecrement, bool equal)
    {
        const uint oldValue = 0x12345678;
        const uint updateValue = 0x89abcdef;
        const ushort sr = 0x201f;
        uint compare = equal ? oldValue : oldValue - 1;
        uint initialAddress = predecrement ? 0x2004u : 0x2000u;
        var bus = NewBus(predecrement ? (ushort)0x0ee0 : (ushort)0x0ed8, 0x0080); // CAS.L D0,D2,-(A0)/(A0)+
        bus.Initialize(0x9000, oldValue, 4);
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        bus.Arm(0x9000, M68kBusAccessKind.CpuDataWrite);
        using var cpu = Create(bus, M68kCpuModel.M68060, true);
        cpu.State.CacheControlRegister = 0x2000_0000; // Locked transfers stay precise with ESB set.
        cpu.State.StatusRegister = sr;
        cpu.State.A[0] = initialAddress;
        cpu.State.D[0] = compare;
        cpu.State.D[2] = updateValue;

        cpu.ExecuteInstruction();

        Assert.Single(bus.Rejected);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        Assert.Equal((uint)sr, bus.Peek(frame, 2));
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x2000u, bus.Peek(frame + 8, 4));
        Assert.Equal(0x03c5_0010u, bus.Peek(frame + 12, 4));
        Assert.Equal(initialAddress, cpu.State.A[0]);
        Assert.Equal(compare, cpu.State.D[0]);
        Assert.Equal(oldValue, bus.Peek(0x9000, 4));

        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(predecrement ? 0x2000u : 0x2004u, cpu.State.A[0]);
        Assert.Equal(oldValue, cpu.State.D[0]);
        Assert.Equal(equal ? updateValue : oldValue, bus.Peek(0x9000, 4));
        Assert.Equal(equal, cpu.State.GetFlag(M68kCpuState.Zero));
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

    [Theory]
    [InlineData(false, 0u)]
    [InlineData(false, 0xb005u)]
    [InlineData(true, 0u)]
    [InlineData(true, 0x9005u)]
    public void Mc68040LockedLongChecksEveryPageBeforeReadingAnOperand(bool cas2, uint deniedPage)
    {
        var bus = cas2
            ? NewBus(0x0efc, 0x8080) // CAS2.L D0:D1,D2:D3,(A0):(A1)
            : NewBus(0x0ed0, 0x0080); // CAS.L D0,D2,(A0)
        if (cas2)
            bus.Initialize(0x1004, 0x90c1, 2);
        uint descriptorAddress = cas2 ? 0x4408u : 0x440cu;
        bus.Initialize(descriptorAddress, deniedPage, 4);
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        bus.Initialize(0x9000, 0x10203040, 4);
        bus.Initialize(0x9ffc, 0x76543210, 4);
        bus.Initialize(0xb000, 0x12345678, 4);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = cas2 ? 0x2000u : 0x2ffeu;
        cpu.State.A[1] = 0x3000u;
        cpu.State.D[0] = cas2 ? 0x10203040u : 0x32101234u;
        cpu.State.D[1] = 0x12345678;
        cpu.State.D[2] = 0x89abcdef;
        cpu.State.D[3] = 0x76543210;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(cas2 ? 0x0605u : 0x0e05u, bus.Peek(frame + 12, 2));
        Assert.Equal(cpu.State.A[0], bus.Peek(frame + 20, 4));
        Assert.DoesNotContain(bus.Accesses, a => a.Address is >= 0x9000 and < 0xc000);

        bus.Initialize(descriptorAddress, cas2 ? 0x9001u : 0xb001u, 4);
        cpu.State.M68040Mmu.Flush();
        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(cas2 ? 0x1006u : 0x1004u, cpu.State.ProgramCounter);

        var operandWrites = bus.Accesses.Where(a => a.Write && a.Address is >= 0x9000 and < 0xc000);
        if (cas2)
        {
            Assert.Equal(new[] { (0xb000u, 4, 0x76543210u), (0x9000u, 4, 0x89abcdefu) },
                operandWrites.Select(a => (a.Address, a.Width, a.Value)));
        }
        else
        {
            Assert.Equal(0x89abu, bus.Peek(0x9ffe, 2));
            Assert.Equal(0xcdefu, bus.Peek(0xb000, 2));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Mc68040LockedCasLongUsesAlignedBusTransfers(int lane)
    {
        uint address = 0x2000u + (uint)lane;
        uint physical = 0x9000u + (uint)lane;
        const uint oldValue = 0x12345678;
        const uint newValue = 0x89abcdef;
        var bus = NewBus(0x0ed0, 0x0080); // CAS.L D0,D2,(A0)
        bus.Initialize(physical, oldValue, 4);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = address;
        cpu.State.D[0] = oldValue;
        cpu.State.D[2] = newValue;

        cpu.ExecuteInstruction();

        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(newValue, bus.Peek(physical, 4));
        Assert.Empty(bus.Rejected);
        (uint Address, int Width)[] transfers = lane == 2
            ? [(physical, 2), (physical + 2, 2)]
            : [(physical, 1), (physical + 1, 2), (physical + 3, 1)];
        Assert.Equal(transfers.Select(t => (t.Address, t.Width, false))
            .Concat(transfers.Select(t => (t.Address, t.Width, true))),
            bus.Accesses.Where(a => unchecked(a.Address - physical) < 4)
                .Select(a => (a.Address, a.Width, a.Write)));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(0xb005u)]
    public void Mc68040Move16PageWriteFaultRetainsLineForGuestWriteback(uint pageDescriptor)
    {
        var bus = NewBus(0xf620, 0x9000); // MOVE16 (A0)+,(A1)+
        uint[] values = [0x10203040, 0x50607080, 0x90a0b0c0, 0xd0e0f001];
        for (uint i = 0; i < values.Length; i++)
            bus.Initialize(0x9000 + i * 4, values[i], 4);
        bus.Initialize(0x440c, pageDescriptor, 4);
        bus.Initialize(0x6000, 0x4cef000f, 4); // MOVEM.L 44(A7),D0-D3
        bus.Initialize(0x6004, 0x002c48f9, 4); // MOVEM.L D0-D3,$3000.L
        bus.Initialize(0x6008, 0x000f0000, 4);
        bus.Initialize(0x600c, 0x300058af, 4); // ADDQ.L #4,2(A7)
        bus.Initialize(0x6010, 0x00024e73, 4); // RTE
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = 0x2004;
        cpu.State.A[1] = 0x3008;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(4, bus.Accesses.Count(a => !a.Write && a.Address is >= 0x9000 and < 0x9010));
        Assert.DoesNotContain(bus.Accesses, a => a.Write && a.Address is >= 0xb000 and < 0xb010);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x046du, bus.Peek(frame + 12, 2));
        Assert.Equal(0xedu, bus.Peek(frame + 16, 2));
        Assert.Equal(0u, bus.Peek(frame + 18, 2));
        Assert.Equal(0x3000u, bus.Peek(frame + 20, 4));
        Assert.Equal(0x3000u, bus.Peek(frame + 32, 4));
        uint[] saved = [bus.Peek(frame + 44, 4), bus.Peek(frame + 48, 4), bus.Peek(frame + 52, 4), bus.Peek(frame + 56, 4)];
        Assert.Equal(values, saved);

        bus.Initialize(0x440c, 0xb001, 4);
        cpu.State.M68040Mmu.Flush();
        for (int instruction = 0; instruction < 4; instruction++)
            cpu.ExecuteInstruction();

        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(0x8000u, cpu.State.A[7]);
        Assert.Equal(4, bus.Accesses.Count(a => !a.Write && a.Address is >= 0x9000 and < 0x9010));
        for (uint i = 0; i < values.Length; i++)
            Assert.Equal(values[i], bus.Peek(0xb000 + i * 4, 4));
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, 0x4000u, 0x4202u)]
    [InlineData(M68kCpuModel.M68040, 0x4200u, 0x4402u)]
    [InlineData(M68kCpuModel.M68040, 0x4408u, 0x9001u)]
    [InlineData(M68kCpuModel.M68060, 0x4000u, 0x4202u)]
    [InlineData(M68kCpuModel.M68060, 0x4200u, 0x4402u)]
    [InlineData(M68kCpuModel.M68060, 0x4408u, 0x9001u)]
    public void RejectedDescriptorUsedWriteRaisesTableSearchFault(M68kCpuModel model, uint descriptor, uint original)
    {
        const uint operand = 0x12345678;
        var bus = NewBus(0x2010, 0x4e71); // MOVE.L (A0),D0
        bus.Initialize(0x9000, operand, 4);
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        using var cpu = Create(bus, model, true);
        PlaceExceptionDataInTransparentRegion(cpu, bus);
        cpu.State.A[0] = 0x2000;
        cpu.State.D[0] = 0x89abcdef;
        bus.Arm(descriptor, M68kBusAccessKind.CpuDataWrite);

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        var rejected = Assert.Single(bus.Rejected);
        Assert.Equal((descriptor, 4), (rejected.Address, rejected.Width));
        Assert.Equal(original, bus.Peek(descriptor, 4));
        Assert.Equal(0x89abcdefu, cpu.State.D[0]);
        Assert.DoesNotContain(bus.Accesses, a => a.Address == 0x9000 || a.Write && a.Address == descriptor);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        AssertTableSearchFaultFrame(model, bus, frame, write: false,
            lockedTableSearch: descriptor == 0x4408);

        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(0x1002u, cpu.State.ProgramCounter);
        Assert.Equal(operand, cpu.State.D[0]);
        Assert.Equal(original | 8, bus.Peek(descriptor, 4));
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, M68kBusAccessKind.CpuDataRead)]
    [InlineData(M68kCpuModel.M68040, M68kBusAccessKind.CpuDataWrite)]
    [InlineData(M68kCpuModel.M68060, M68kBusAccessKind.CpuDataRead)]
    [InlineData(M68kCpuModel.M68060, M68kBusAccessKind.CpuDataWrite)]
    public void RejectedDescriptorAccessOnFirstWriteDoesNotCommitTheOperand(M68kCpuModel model, M68kBusAccessKind rejectedKind)
    {
        var bus = NewBus(0x2210, 0x2080); // MOVE.L (A0),D1; MOVE.L D0,(A0)
        bus.Initialize(0x9000, 0x12345678, 4);
        if (model == M68kCpuModel.M68040)
            InstallWb2LongHandler(bus);
        else
            bus.Initialize(0x6000, 0x4e73, 2); // RTE
        using var cpu = Create(bus, model, true);
        PlaceExceptionDataInTransparentRegion(cpu, bus);
        cpu.State.A[0] = 0x2000;
        cpu.State.D[0] = 0x89abcdef;
        cpu.ExecuteInstruction();
        Assert.Equal(0x12345678u, cpu.State.D[1]);
        Assert.Equal(0x9009u, bus.Peek(0x4408, 4));
        bus.Accesses.Clear();
        bus.Arm(0x4408, rejectedKind);

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Single(bus.Rejected);
        Assert.Equal(0x9009u, bus.Peek(0x4408, 4));
        Assert.Equal(0x12345678u, bus.Peek(0x9000, 4));
        Assert.DoesNotContain(bus.Accesses, a => a.Write && a.Address is 0x4408 or 0x9000);
        uint frame = cpu.State.A[7];
        AssertTableSearchFaultFrame(model, bus, frame, write: true);
        if (model == M68kCpuModel.M68040)
        {
            Assert.Equal(0x1004u, bus.Peek(frame + 2, 4));
            Assert.Equal(0x85u, bus.Peek(frame + 16, 2));
            Assert.Equal(0x2000u, bus.Peek(frame + 32, 4));
            Assert.Equal(0x89abcdefu, bus.Peek(frame + 36, 4));
            cpu.ExecuteInstruction(); // Read the pending write address.
            cpu.ExecuteInstruction(); // Complete the pending write.
            cpu.ExecuteInstruction(); // RTE
        }
        else
        {
            Assert.Equal(0x1002u, bus.Peek(frame + 2, 4));
            cpu.ExecuteInstruction(); // RTE
            Assert.Equal(0x1002u, cpu.State.ProgramCounter);
            cpu.ExecuteInstruction(); // Retry the rejected store.
        }
        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
        Assert.Equal(0x9019u, bus.Peek(0x4408, 4));
        Assert.Equal(0x89abcdefu, bus.Peek(0x9000, 4));
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, false, false)]
    [InlineData(M68kCpuModel.M68040, true, false)]
    [InlineData(M68kCpuModel.M68040, true, true)]
    [InlineData(M68kCpuModel.M68060, false, false)]
    [InlineData(M68kCpuModel.M68060, true, false)]
    [InlineData(M68kCpuModel.M68060, true, true)]
    public void DescriptorUsedBitUpdatesFollowModelAccessOrder(M68kCpuModel model, bool write, bool writeProtected)
    {
        const uint address = 0x4408;
        var bus = NewBus(write ? (ushort)0x2080 : (ushort)0x2010, 0x4e71);
        uint descriptor = writeProtected ? 0x9005u : 0x9001u;
        bus.Initialize(address, descriptor, 4);
        bus.Initialize(0x9000, 0x12345678, 4);
        using var cpu = Create(bus, model, true);
        PlaceExceptionDataInTransparentRegion(cpu, bus);
        cpu.State.A[0] = 0x2000;
        cpu.State.D[0] = 0x89abcdef;

        cpu.ExecuteInstruction();

        bool updatesUsed = !writeProtected || model == M68kCpuModel.M68040;
        uint expected = descriptor | (updatesUsed ? 8u : 0) | (write && !writeProtected ? 0x10u : 0);
        var read = new BusAccess(address, 4, false, descriptor, M68kBusAccessKind.CpuDataRead);
        var store = new BusAccess(address, 4, true, expected, M68kBusAccessKind.CpuDataWrite);
        BusAccess[] expectedAccesses = !updatesUsed ? [read] : !write || writeProtected ? [read, read, store] : [read, store];
        Assert.Equal(expectedAccesses, bus.Accesses.Where(a => a.Address == address));
        Assert.Equal(expected, bus.Peek(address, 4));
        Assert.Equal(writeProtected ? 2 : -1, cpu.State.LastExceptionVector);
        if (writeProtected)
            Assert.DoesNotContain(bus.Accesses, a => a.Address == 0x9000);
        else if (write)
            Assert.Equal(0x89abcdefu, bus.Peek(0x9000, 4));
        else
            Assert.Equal(0x12345678u, cpu.State.D[0]);
    }

    [Theory]
    [InlineData(M68kCpuModel.M68040, false, 2)]
    [InlineData(M68kCpuModel.M68040, true, 2)]
    [InlineData(M68kCpuModel.M68060, false, 1)]
    [InlineData(M68kCpuModel.M68060, false, 2)]
    [InlineData(M68kCpuModel.M68060, true, 1)]
    [InlineData(M68kCpuModel.M68060, true, 2)]
    public void RejectedDescriptorReadPreventsOperandRead(M68kCpuModel model, bool indirect, int occurrence)
    {
        const uint original = 0x9001;
        uint descriptor = indirect ? 0x4600u : 0x4408u;
        var bus = NewBus(0x2010, 0x4e71); // MOVE.L (A0),D0
        if (indirect)
            bus.Initialize(0x4408, descriptor | 2, 4);
        bus.Initialize(descriptor, original, 4);
        bus.Initialize(0x9000, 0x12345678, 4);
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        using var cpu = Create(bus, model, true);
        PlaceExceptionDataInTransparentRegion(cpu, bus);
        cpu.State.A[0] = 0x2000;
        cpu.State.D[0] = 0x89abcdef;
        bus.Arm(descriptor, M68kBusAccessKind.CpuDataRead, occurrence);

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Equal(0x89abcdefu, cpu.State.D[0]);
        Assert.Equal(original, bus.Peek(descriptor, 4));
        BusAccess[] expectedReads = occurrence == 2
            ? [new BusAccess(descriptor, 4, false, original, M68kBusAccessKind.CpuDataRead)]
            : [];
        Assert.Equal(expectedReads, bus.Accesses.Where(a => a.Address == descriptor));
        Assert.DoesNotContain(bus.Accesses, a => a.Address == 0x9000);
        var rejected = Assert.Single(bus.Rejected);
        Assert.Equal((descriptor, 4, M68kBusAccessKind.CpuDataRead), (rejected.Address, rejected.Width, rejected.Kind));
        AssertTableSearchFaultFrame(model, bus, cpu.State.A[7], write: false,
            lockedTableSearch: occurrence == 2);

        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(0x1002u, cpu.State.ProgramCounter);
        Assert.Equal(original | 8, bus.Peek(descriptor, 4));
        Assert.Equal(0x12345678u, cpu.State.D[0]);
    }

    [Theory]
    [InlineData(0x4000u, 0x4206u, 5, 0x9745u)]
    [InlineData(0x4200u, 0x4406u, 5, 0x9745u)]
    [InlineData(0x4408u, 0x9745u, 5, 0x9745u)]
    [InlineData(0x4408u, 0x97c1u, 1, 0x97c1u)]
    public void PtestwReportsResidentProtectedDescriptorInMovec(
        uint protectedAddress, uint protectedDescriptor, byte functionCode, uint expectedStatus)
    {
        const uint root = 0x4000;
        const uint pointer = 0x4200;
        const uint page = 0x4408;
        var bus = NewBus(0xf548, 0x4e7a); // PTESTW (A0); MOVEC MMUSR,D0
        bus.Initialize(0x1004, 0x0805, 2);
        bus.Initialize(page, 0x9741, 4);
        bus.Initialize(protectedAddress, protectedDescriptor, 4);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.M68040Mmu.UserRootPointer = root;
        cpu.State.A[0] = 0x2008;
        cpu.State.DestinationFunctionCode = functionCode;

        cpu.ExecuteInstruction();
        cpu.ExecuteInstruction();

        Assert.Equal(-1, cpu.State.LastExceptionVector);
        Assert.Equal(0x1006u, cpu.State.ProgramCounter);
        Assert.Equal(expectedStatus, cpu.State.D[0]);
        Assert.Equal((expectedStatus & ~4u) | (protectedAddress == page ? protectedDescriptor & 4u : 0) | 8u,
            bus.Peek(page, 4));
        Assert.DoesNotContain(bus.Accesses, a => a.Address == 0x9008);

        // A probe fills the ATC with protection attributes. Clearing a
        // descriptor bit in RAM leaves cached protections active until a flush.
        bus.Initialize(root, 0x420a, 4);
        bus.Initialize(pointer, 0x440a, 4);
        bus.Initialize(page, 0x9749, 4);
        uint ReadTable(uint address) => throw new InvalidOperationException($"Unexpected ATC miss for 0x{address:x8}");
        Assert.False(cpu.State.M68040Mmu.TryTranslate(0x2008, M68kBusAccessKind.CpuDataWrite, true,
            supervisor: functionCode == 5, ReadTable, out _, out var fault));
        Assert.Equal(functionCode == 5 ? 0x100u : 0x200u, fault.FaultReason);
    }

    [Theory]
    [InlineData(0xf568, 1, 0x0100c000u)]
    [InlineData(0xf548, 1, 0x0100c000u)]
    [InlineData(0xf568, 2, 0x0100c000u)]
    [InlineData(0xf548, 1, 0x0100c004u)]
    public void PtestTransparentHitReportsResidentWithoutTableTraffic(int opcode, byte functionCode, uint translation)
    {
        var bus = NewBus((ushort)opcode, 0x4e7a); // PTEST (A0); MOVEC MMUSR,D0
        bus.Initialize(0x1004, 0x0805, 2);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.M68040Mmu.DataTransparentTranslation0 = translation;
        cpu.State.M68040Mmu.InstructionTransparentTranslation1 = translation;
        cpu.State.A[0] = 0x01002008;
        cpu.State.DestinationFunctionCode = functionCode;

        cpu.ExecuteInstruction();
        cpu.ExecuteInstruction();

        Assert.Equal(-1, cpu.State.LastExceptionVector);
        Assert.Equal(3u, cpu.State.D[0]); // T | R
        Assert.DoesNotContain(bus.Accesses, a => a.Kind is M68kBusAccessKind.CpuDataRead or M68kBusAccessKind.CpuDataWrite);
    }

    [Theory]
    [InlineData(0xf568, M68kBusAccessKind.CpuDataRead, 2)]
    [InlineData(0xf568, M68kBusAccessKind.CpuDataWrite, 1)]
    [InlineData(0xf548, M68kBusAccessKind.CpuDataWrite, 1)]
    public void PtestReportsDescriptorUpdateFaultAsBusError(int opcode, M68kBusAccessKind kind, int occurrence)
    {
        var bus = NewBus((ushort)opcode, 0x4e7a); // PTEST (A0); MOVEC MMUSR,D0
        bus.Initialize(0x1004, 0x0805, 2);
        using var cpu = Create(bus, M68kCpuModel.M68040, true);
        cpu.State.A[0] = 0x2000;
        cpu.State.DestinationFunctionCode = 5;
        bus.Arm(0x4408, kind, occurrence);

        cpu.ExecuteInstruction();
        cpu.ExecuteInstruction();

        Assert.Equal(-1, cpu.State.LastExceptionVector);
        Assert.Equal(0x1006u, cpu.State.ProgramCounter);
        Assert.Equal(0x800u, cpu.State.D[0]); // B only
        Assert.Equal(0x9001u, bus.Peek(0x4408, 4));
        var rejected = Assert.Single(bus.Rejected);
        Assert.Equal((0x4408u, 4, kind), (rejected.Address, rejected.Width, rejected.Kind));
    }

    [Theory]
    [InlineData(M68kCpuModel.M68060, false, true)]
    [InlineData(M68kCpuModel.M68060, true, false)]
    [InlineData(M68kCpuModel.M68040, false, false)]
    public void DefaultWriteProtectionAppliesToUnpagedLongwordStores(
        M68kCpuModel model, bool explicitWritableRegion, bool writeFaults)
    {
        const uint original = 0x12345678;
        const uint replacement = 0x89abcdef;
        uint address = explicitWritableRegion ? 0x02002000u : 0x2000u;
        var bus = NewBus(0x4e7b, 0x0003); // MOVEC D0,TC
        bus.Initialize(0x1004, 0x22102082, 4); // MOVE.L (A0),D1; MOVE.L D2,(A0)
        bus.Initialize(address, original, 4);
        using var cpu = Create(bus, model, false);
        PlaceExceptionDataInTransparentRegion(cpu, bus);
        if (explicitWritableRegion)
            cpu.State.M68040Mmu.DataTransparentTranslation1 = 0x0200a000;
        cpu.State.D[0] = 0x20; // TC.DWO
        cpu.State.D[2] = replacement;
        cpu.State.A[0] = address;

        cpu.ExecuteInstruction();
        cpu.ExecuteInstruction();
        Assert.Equal(0x1006u, cpu.State.ProgramCounter);
        Assert.Equal(original, cpu.State.D[1]);
        cpu.ExecuteInstruction();

        Assert.Equal(writeFaults ? original : replacement, bus.Peek(address, 4));
        Assert.Equal(writeFaults ? 2 : -1, cpu.State.LastExceptionVector);
        if (writeFaults)
        {
            uint frame = cpu.State.A[7];
            Assert.Equal(0x6000u, cpu.State.ProgramCounter);
            Assert.Equal(0x1006u, bus.Peek(frame + 2, 4));
            Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
            Assert.Equal(address, bus.Peek(frame + 8, 4));
            Assert.Equal(0x00c50100u, bus.Peek(frame + 12, 4));
            Assert.DoesNotContain(bus.Accesses, a => a.Write && a.Address == address);
        }
    }

    [Fact]
    public void DefaultWriteProtectionAlsoGuardsDirectIdentityLongwordStores()
    {
        const uint address = 0x2000;
        var state = new M68kCpuState();
        state.M68040Mmu.TranslationControl = 0x20;
        var bus = new AllPhysicalAddressesMappedBus();
        var logical = new M68040LogicalBus(bus, state, M68kAcceleratorModel.M68060);
        long cycle = 0;

        var ex = Assert.Throws<M68040MmuFaultException>(() =>
            logical.WriteLong(address, 0x12345678, ref cycle, M68kBusAccessKind.CpuDataWrite));

        Assert.Equal(address, ex.Fault.LogicalAddress);
        Assert.Equal(0x100u, ex.Fault.FaultReason);
        Assert.Empty(bus.Accesses);
    }

    [Theory]
    [InlineData(0xf5c8, 1, M68kBusAccessKind.CpuDataRead, 2)]
    [InlineData(0xf588, 1, M68kBusAccessKind.CpuDataWrite, 1)]
    [InlineData(0xf5c8, 5, M68kBusAccessKind.CpuDataRead, 2)]
    public void PlpaReportsSelectedFunctionCodeOnDescriptorFault(
        int opcode, uint functionCode, M68kBusAccessKind kind, int occurrence)
    {
        const uint address = 0x2008;
        var bus = NewBus((ushort)opcode, 0x4e71);
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        using var cpu = Create(bus, M68kCpuModel.M68060, true);
        PlaceExceptionDataInTransparentRegion(cpu, bus);
        cpu.State.M68040Mmu.UserRootPointer = 0x4000;
        cpu.State.DestinationFunctionCode = functionCode;
        cpu.State.A[0] = address;
        bus.Arm(0x4408, kind, occurrence);

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(address, bus.Peek(frame + 8, 4));
        Assert.Equal(address, cpu.State.A[0]);
        Assert.Equal(0x9001u, bus.Peek(0x4408, 4));
        var rejected = Assert.Single(bus.Rejected);
        Assert.Equal((0x4408u, 4, kind), (rejected.Address, rejected.Width, rejected.Kind));
        uint status = bus.Peek(frame + 12, 4);
        Assert.Equal(functionCode, (status >> 16) & 7);
        Assert.Equal(0x80u, status & 0x1fff); // TWE
        Assert.Equal(occurrence == 2 ? 0x02000000u : 0, status & 0x02000000u); // LK

        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(0x1002u, cpu.State.ProgramCounter);
        Assert.Equal(0x9008u, cpu.State.A[0]);
        Assert.Equal(opcode == 0xf588 ? 0x9019u : 0x9009u, bus.Peek(0x4408, 4));
        Assert.DoesNotContain(bus.Accesses, a => a.Address == 0x9008);
    }

    [Fact]
    public void PlpawChecksDefaultWriteProtectionWhenPagingIsDisabled()
    {
        const uint address = 0x2008;
        var bus = NewBus(0xf588, 0x4e71); // PLPAW (A0)
        using var cpu = Create(bus, M68kCpuModel.M68060, false);
        PlaceExceptionDataInTransparentRegion(cpu, bus);
        cpu.State.M68040Mmu.TranslationControl = 0x20;
        cpu.State.DestinationFunctionCode = 1;
        cpu.State.A[0] = address;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x1000u, bus.Peek(frame + 2, 4));
        Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
        Assert.Equal(address, bus.Peek(frame + 8, 4));
        Assert.Equal(address, cpu.State.A[0]);
        Assert.Equal(0x100u, bus.Peek(frame + 12, 4) & 0x1fff); // WP
        Assert.Equal(1u, (bus.Peek(frame + 12, 4) >> 16) & 7); // User data
        Assert.DoesNotContain(bus.Accesses, a => a.Address is 0x4000 or 0x4200 or 0x4408 or address);
    }

    private sealed class AllPhysicalAddressesMappedBus : FaultBus, IM68kFixedPhysicalAddressMap
    {
        public bool TryGetCpuPhysicalAddressMappedRange(M68kBusAccessKind kind, out uint first, out uint last)
        {
            first = 0;
            last = uint.MaxValue;
            return true;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void M68060DataAtcNoAllocateMissWalksAgainOnNextLongword(bool write)
    {
        const uint descriptor = 0x4408;
        ushort opcode = write ? (ushort)0x2080 : (ushort)0x2010; // MOVE.L D0,(A0) or (A0),D0
        var bus = NewBus(opcode, opcode);
        bus.Initialize(0x9000, 0x12345678, 4);
        bus.Initialize(0x6000, 0x4e73, 2); // RTE
        using var cpu = Create(bus, M68kCpuModel.M68060, true);
        PlaceExceptionDataInTransparentRegion(cpu, bus);
        cpu.State.M68040Mmu.TranslationControl |= 0x2000; // TC.NAD
        cpu.State.A[0] = 0x2000;
        cpu.State.D[0] = 0x89abcdef;

        cpu.ExecuteInstruction();

        Assert.Equal(0x1002u, cpu.State.ProgramCounter);
        Assert.Equal(write ? 0x9019u : 0x9009u, bus.Peek(descriptor, 4));
        Assert.Equal(write ? 0x89abcdefu : 0x12345678u, bus.Peek(0x9000, 4));
        bus.Accesses.Clear();
        bus.Arm(descriptor, M68kBusAccessKind.CpuDataRead);

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        var rejected = Assert.Single(bus.Rejected);
        Assert.Equal((descriptor, 4), (rejected.Address, rejected.Width));
        Assert.DoesNotContain(bus.Accesses, a => a.Address == 0x9000);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x1002u, bus.Peek(frame + 2, 4));
        AssertTableSearchFaultFrame(M68kCpuModel.M68060, bus, frame, write);

        cpu.ExecuteInstruction(); // RTE
        Assert.Equal(0x1002u, cpu.State.ProgramCounter);
        cpu.ExecuteInstruction();
        Assert.Equal(0x1004u, cpu.State.ProgramCounter);
    }

    [Fact]
    public void M68060DataAtcNoAllocateKeepsExistingEntryAndLetsFirstWriteSetModified()
    {
        var bus = NewBus(0x2210, 0x2411); // MOVE.L (A0),D1; MOVE.L (A1),D2
        bus.Initialize(0x1004, 0x22102080, 4); // MOVE.L (A0),D1; MOVE.L D0,(A0)
        bus.Initialize(0x1008, 0x20804e71, 4); // MOVE.L D0,(A0); NOP
        bus.Initialize(0x4204, 0x4602, 4); // Logical 0x42000 collides with 0x2000 in the emulator ATC.
        bus.Initialize(0x4608, 0xb001, 4);
        bus.Initialize(0x9000, 0x12345678, 4);
        bus.Initialize(0xb000, 0x76543210, 4);
        using var cpu = Create(bus, M68kCpuModel.M68060, true);
        cpu.State.A[0] = 0x2000;
        cpu.State.A[1] = 0x42000;
        cpu.State.D[0] = 0x89abcdef;

        cpu.ExecuteInstruction(); // Warm the first translation through a read.
        cpu.State.M68040Mmu.TranslationControl |= 0x2000;
        cpu.ExecuteInstruction(); // A colliding miss still accesses memory.
        Assert.Equal(0x76543210u, cpu.State.D[2]);
        Assert.Equal(0xb009u, bus.Peek(0x4608, 4));
        bus.Accesses.Clear();
        cpu.ExecuteInstruction(); // The first translation is still cached.
        Assert.Equal(0x12345678u, cpu.State.D[1]);
        Assert.DoesNotContain(bus.Accesses, a => a.Address == 0x4408);
        bus.Accesses.Clear();
        cpu.ExecuteInstruction(); // Updating M on the existing entry walks the tables.
        Assert.Single(bus.Accesses.Where(a => a.Address == 0x4408 && !a.Write));
        Assert.Equal(0x9019u, bus.Peek(0x4408, 4));
        Assert.Equal(0x89abcdefu, bus.Peek(0x9000, 4));
        bus.Accesses.Clear();
        cpu.ExecuteInstruction();
        Assert.DoesNotContain(bus.Accesses, a => a.Address == 0x4408);
        Assert.Equal(0x100au, cpu.State.ProgramCounter);
    }

    [Theory]
    [InlineData(0x1000, M68kBusAccessKind.CpuInstructionFetch)]
    [InlineData(0x2000, M68kBusAccessKind.CpuDataRead)]
    public void M68060AtcNoAllocateKeepsInstructionAndDataPoliciesIndependent(
        uint control, M68kBusAccessKind frozenKind)
    {
        var bus = NewBus(0x4e71, 0x4e71);
        bus.Initialize(0x9000, 0x12345678, 4);
        var state = new M68kCpuState();
        state.StatusRegister = M68kCpuState.Supervisor;
        state.M68040Mmu.SupervisorRootPointer = 0x4000;
        state.M68040Mmu.TranslationControl = 0x8000 | control;
        var logical = new M68040LogicalBus(bus, state, M68kAcceleratorModel.M68060);
        long cycle = 0;

        Assert.Equal(0x1234, logical.ReadWord(0x2000, ref cycle, M68kBusAccessKind.CpuInstructionFetch));
        Assert.Equal(0x12345678u, logical.ReadLong(0x2000, ref cycle, M68kBusAccessKind.CpuDataRead));
        Assert.Equal(0x9009u, bus.Peek(0x4408, 4));
        bus.Accesses.Clear();

        Assert.Equal(0x5678, logical.ReadWord(0x2002, ref cycle, M68kBusAccessKind.CpuInstructionFetch));
        Assert.Equal(frozenKind == M68kBusAccessKind.CpuInstructionFetch ? 1 : 0,
            bus.Accesses.Count(a => a.Address == 0x4408));
        bus.Accesses.Clear();
        Assert.Equal(0x12345678u, logical.ReadLong(0x2000, ref cycle, M68kBusAccessKind.CpuDataRead));
        Assert.Equal(frozenKind == M68kBusAccessKind.CpuDataRead ? 1 : 0,
            bus.Accesses.Count(a => a.Address == 0x4408));
    }

    [Theory]
    [InlineData(false, 0xb041u, true)]
    [InlineData(false, 0xb061u, false)]
    [InlineData(true, 0xb041u, true)]
    [InlineData(true, 0xb061u, false)]
    public void M68060LongwordWriteFaultKeepsEffectiveCacheModeWithAtcNoAllocate(
        bool noAllocate, uint descriptor, bool precise)
    {
        var bus = NewBus(0x22d8, 0x4e71); // MOVE.L (A0)+,(A1)+
        bus.Initialize(0x9000, 0x12345678, 4);
        bus.Initialize(0x440c, descriptor, 4);
        using var cpu = Create(bus, M68kCpuModel.M68060, true);
        PlaceExceptionDataInTransparentRegion(cpu, bus);
        cpu.State.M68040Mmu.TranslationControl |= noAllocate ? 0x2000u : 0;
        cpu.State.CacheControlRegister = 0x20000000; // CACR.ESB
        cpu.State.A[0] = 0x2000;
        cpu.State.A[1] = 0x3000;
        bus.Arm(0xb000, M68kBusAccessKind.CpuDataWrite);

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0x6000u, cpu.State.ProgramCounter);
        Assert.Equal(precise ? 0x2000u : 0x2004u, cpu.State.A[0]);
        Assert.Equal(precise ? 0x3000u : 0x3004u, cpu.State.A[1]);
        Assert.Equal(precise ? 0x1000u : 0x1002u, bus.Peek(cpu.State.A[7] + 2, 4));
        Assert.Equal(descriptor | 0x18, bus.Peek(0x440c, 4));
        Assert.Single(bus.Accesses.Where(a => a.Address == 0x440c && !a.Write));
        Assert.Single(bus.Rejected);
    }

    private static void PlaceExceptionDataInTransparentRegion(IM68kCore cpu, FaultBus bus)
    {
        const uint vectors = 0x01000000;
        cpu.State.M68040Mmu.DataTransparentTranslation0 = 0x0100a000;
        cpu.State.VectorBaseRegister = vectors;
        cpu.State.SetActiveStackPointer(vectors + 0x8000);
        bus.Initialize(vectors + 8, 0x6000, 4);
    }

    private static void AssertTableSearchFaultFrame(M68kCpuModel model, FaultBus bus, uint frame, bool write,
        bool lockedTableSearch = false)
    {
        if (model == M68kCpuModel.M68040)
        {
            Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
            Assert.Equal(write ? 0x0405u : 0x0505u, bus.Peek(frame + 12, 2));
            Assert.Equal(0x2000u, bus.Peek(frame + 20, 4));
        }
        else
        {
            Assert.Equal(0x4008u, bus.Peek(frame + 6, 2));
            Assert.Equal(0x2000u, bus.Peek(frame + 8, 4));
            uint status = write ? 0x00c50080u : 0x01450080u;
            Assert.Equal(status | (lockedTableSearch ? 0x02000000u : 0), bus.Peek(frame + 12, 4));
        }
    }

    private sealed class CodeFaultBus : FaultBus, IM68kCodeReader
    {
        public ushort ReadHostWord(uint address) => (ushort)Peek(address, 2);
    }

    private static FaultBus NewBus(ushort opcode, ushort following, FaultBus? recordingBus = null)
    {
        var bus = recordingBus ?? new FaultBus();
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

    private static IM68kCore Create(FaultBus bus, M68kCpuModel model, bool paged, uint pc = 0x1000)
    {
        var cpu = M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset(pc, 0x8000);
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
