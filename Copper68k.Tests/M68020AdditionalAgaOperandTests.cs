using Copper68k;
using static Copper68k.Tests.M68kInterpreterTestHelpers;

namespace Copper68k.Tests;

public sealed class M68020AdditionalAgaOperandTests
{
    private const uint Code = 0xF80000;

    [Theory]
    [InlineData(0x4000u, 0, 21)]
    [InlineData(0x4000u, 7, 51)]
    [InlineData(0x4002u, 7, 54)]
    public void Ec020NormalRteCountsCompletedStackReadsOnce(uint frame, int readWait, int nativeCycles)
    {
        const uint target = Code + 0x20;
        var bus = new ZeroWaitCodeBus { ReadMachineDelay = readWait };
        WriteWords(bus, Code, 0x4E73); // RTE
        WriteWords(bus, target, 0x4E71);
        WriteWords(bus, frame, 0x2104, (ushort)(target >> 16), unchecked((ushort)target), 0x0068);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, frame);

        cpu.ExecuteInstruction();

        Assert.Equal(target, cpu.State.ProgramCounter);
        Assert.Equal(frame + 8, cpu.State.A[7]);
        Assert.Equal(0x2104, cpu.State.StatusRegister);
        Assert.Equal(2 * readWait, bus.LastDataReadStartCycle);
        Assert.Equal(nativeCycles, cpu.State.NativeCycles);
    }

    [Theory]
    [InlineData(0x0810, 0, 8)] // BTST #7,(A0)
    [InlineData(0x0810, 7, 19)]
    [InlineData(0x0818, 0, 10)] // BTST #7,(A0)+
    [InlineData(0x0818, 7, 21)]
    [InlineData(0x0828, 0, 9)] // BTST #7,(4,A0)
    [InlineData(0x0828, 7, 20)]
    public void Ec020ImmediateMemoryBitTestCountsTheOperandReadOnce(ushort opcode, int readWait, int nativeCycles)
    {
        var bus = new ZeroWaitCodeBus { ReadMachineDelay = readWait };
        WriteWords(bus, Code, opcode, 7, 4, 0x4E71);
        bus.WriteLong(0x2000, 0x80000000);
        bus.WriteLong(0x2004, 0x80000000);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[0] = 0x2000;
        cpu.State.StatusRegister = 0x2004;

        cpu.ExecuteInstruction();

        Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
        Assert.Equal(opcode == 0x0818 ? 0x2001u : 0x2000u, cpu.State.A[0]);
        Assert.Equal(Code + (opcode == 0x0828 ? 6u : 4u), cpu.State.ProgramCounter);
        Assert.Equal(nativeCycles, cpu.State.NativeCycles);
    }

    [Theory]
    [InlineData(0x4A10)] // TST.B (A0)
    [InlineData(0x4A50)] // TST.W (A0)
    public void Ec020IndirectTestDoesNotChargeTheCompletedOperandReadAgain(ushort opcode)
    {
        const uint operand = 0x2000;
        var bus = new ZeroWaitCodeBus { ReadMachineDelay = 7 };
        WriteWords(bus, Code, opcode, 0x4E71);
        bus.WriteWord(operand, 0x8080);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[0] = operand;
        cpu.State.StatusRegister = 0x2017;

        cpu.ExecuteInstruction();

        Assert.Equal(Code + 2, cpu.State.ProgramCounter);
        Assert.Equal(operand, cpu.State.A[0]);
        Assert.Equal(0x2018, cpu.State.StatusRegister);
        // The slow operand dominates the cache-case instruction time.
        // This test bus reports completion without a separate return phase.
        Assert.Equal((bus.LastDataReadStartCycle + bus.ReadMachineDelay) * 2, cpu.State.NativeCycles);
    }

    [Theory]
    [InlineData(0x4A39)] // TST.B (xxx).L
    [InlineData(0x4A79)] // TST.W (xxx).L
    public void Ec020AbsoluteLongTestPreservesTheNonOperandTiming(ushort opcode)
    {
        const uint operand = 0x0012_2040;
        var bus = new ZeroWaitCodeBus { ReadMachineDelay = 7 };
        WriteWords(bus, Code, opcode, (ushort)(operand >> 16), unchecked((ushort)operand), 0x4E71);
        bus.WriteWord(operand, 0x8080);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.StatusRegister = 0x2017;

        cpu.ExecuteInstruction();

        Assert.Equal(Code + 6, cpu.State.ProgramCounter);
        Assert.Equal(0x2018, cpu.State.StatusRegister);
        // MC68020UM sections 8.2.1 and 8.2.11 give six cache-case
        // clocks, including one nominal three-clock operand transfer.
        Assert.Equal((bus.LastDataReadStartCycle + bus.ReadMachineDelay) * 2 + 3, cpu.State.NativeCycles);
    }

    [Theory]
    [InlineData(0xD1A8, 0, 9)] // ADD.L D0,(4,A0)
    [InlineData(0xD1A8, 7, 17)]
    [InlineData(0x91A8, 0, 9)] // SUB.L D0,(4,A0)
    [InlineData(0x91A8, 7, 17)]
    public void Ec020DisplacementArithmeticAccountsForReadAndPostedWrite(ushort opcode, int busWait, int nativeCycles)
    {
        var bus = new ZeroWaitCodeBus { ReadMachineDelay = busWait, WriteMachineDelay = busWait };
        WriteWords(bus, Code, opcode, 4, 0x4E71);
        bus.WriteLong(0x2004, 0x100);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[0] = 0x2000;
        cpu.State.D[0] = 0x20;

        cpu.ExecuteInstruction();

        Assert.Equal(opcode == 0xD1A8 ? 0x120u : 0xE0u, bus.ReadLong(0x2004));
        Assert.Equal(0x2000u, cpu.State.A[0]);
        Assert.Equal(Code + 4, cpu.State.ProgramCounter);
        Assert.Equal(nativeCycles, cpu.State.NativeCycles);
    }

    [Theory]
    [InlineData(0x92AE, 0, 7)] // SUB.L (4,A6),D1
    [InlineData(0x92AE, 7, 18)]
    [InlineData(0xD3EE, 0, 7)] // ADDA.L (4,A6),A1
    [InlineData(0xD3EE, 7, 18)]
    public void Ec020DisplacementArithmeticAccountsForTheOperandReadOnce(ushort opcode, int readWait, int nativeCycles)
    {
        var bus = new ZeroWaitCodeBus { ReadMachineDelay = readWait };
        WriteWords(bus, Code, opcode, 4, 0x4E71);
        bus.WriteLong(0x2004, 0x20);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[6] = 0x2000;
        cpu.State.D[1] = cpu.State.A[1] = 0x100;
        cpu.State.StatusRegister = 0x201F;

        cpu.ExecuteInstruction();

        Assert.Equal(Code + 4, cpu.State.ProgramCounter);
        Assert.Equal(opcode == 0x92AE ? 0xE0u : 0x100u, cpu.State.D[1]);
        Assert.Equal(opcode == 0xD3EE ? 0x120u : 0x100u, cpu.State.A[1]);
        Assert.Equal(opcode == 0xD3EE ? 0x201F : 0x2000, cpu.State.StatusRegister);
        Assert.Equal(nativeCycles, cpu.State.NativeCycles);
    }

    [Theory]
    [InlineData(0, 7)]
    [InlineData(7, 18)]
    public void Ec020DisplacementAndAccountsForTheOperandReadOnce(int readWait, int nativeCycles)
    {
        var bus = new ZeroWaitCodeBus { ReadMachineDelay = readWait };
        WriteWords(bus, Code, 0xC0A9, 4, 0x4E71); // AND.L (4,A1),D0
        bus.WriteLong(0x2004, 0xF0F00000);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[1] = 0x2000;
        cpu.State.D[0] = 0xAABBCCDD;
        cpu.State.StatusRegister = 0x2017;

        cpu.ExecuteInstruction();

        Assert.Equal(Code + 4, cpu.State.ProgramCounter);
        Assert.Equal(0x2000u, cpu.State.A[1]);
        Assert.Equal(0xA0B00000u, cpu.State.D[0]);
        Assert.Equal(0x2018, cpu.State.StatusRegister);
        Assert.Equal(nativeCycles, cpu.State.NativeCycles);
    }

    [Theory]
    [InlineData(0x7000, 4)]
    [InlineData(0x7009, 2)]
    public void Ec020WordShiftAfterAConditionalBranchUsesTheCachedTargetTiming(ushort moveqOpcode, int nativeCycles)
    {
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, Code, moveqOpcode, 0x4E7B, 0x0002, 0xE249, 0x66FC, 0x4E71);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.D[1] = 8;
        cpu.ExecuteInstruction(); // MOVEQ controlling the instruction cache
        cpu.ExecuteInstruction(); // MOVEC D0,CACR
        cpu.ExecuteInstruction(); // LSR.W #1,D1
        cpu.ExecuteInstruction(); // BNE.B to the LSR

        Assert.Equal(Code + 6, cpu.State.ProgramCounter);
        var start = cpu.State.NativeCycles;
        var fetches = bus.InstructionFetchWords;
        cpu.ExecuteInstruction();

        Assert.Equal(Code + 8, cpu.State.ProgramCounter);
        Assert.Equal(2u, cpu.State.D[1]);
        Assert.Equal(nativeCycles, cpu.State.NativeCycles - start);
        if (moveqOpcode == 0x7009)
            Assert.Equal(fetches, bus.InstructionFetchWords);
    }

    [Theory]
    [InlineData(0x007C, 0x0100, 0x2000, 0x2100)] // ORI to SR
    [InlineData(0x027C, 0xFEFF, 0x2100, 0x2000)] // ANDI to SR
    [InlineData(0x0A7C, 0x0100, 0x2000, 0x2100)] // EORI to SR
    [InlineData(0x003C, 0x0004, 0x2000, 0x2004)] // ORI to CCR
    [InlineData(0x023C, 0x00FB, 0x2004, 0x2000)] // ANDI to CCR
    [InlineData(0x0A3C, 0x0004, 0x2000, 0x2004)] // EORI to CCR
    [InlineData(0x003C, 0x0004, 0x0000, 0x0004)] // User-mode ORI to CCR
    public void Ec020ImmediateLogicalStatusOperationsUseTwelveNativeClocks(
        ushort opcode, ushort operand, ushort status, ushort result)
    {
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, Code, opcode, operand, 0x4E71);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.StatusRegister = status;

        cpu.ExecuteInstruction();

        Assert.Equal(result, cpu.State.StatusRegister);
        Assert.Equal(Code + 4, cpu.State.ProgramCounter);
        Assert.Equal(12, cpu.State.NativeCycles);
    }

    [Theory]
    [InlineData(0x007C)]
    [InlineData(0x027C)]
    [InlineData(0x0A7C)]
    public void Ec020UserModeLogicalToSrTrapsBeforeFetchingImmediate(ushort opcode)
    {
        const uint entry = Code + 2; // The immediate occupies a different fetch longword.
        const uint handler = Code + 0x40;
        var bus = new Synthetic.SparseRecordingBus();
        bus.Initialize(entry, opcode, 2);
        bus.Initialize(entry + 2, 0x2000, 2);
        bus.Initialize(8 * 4, handler, 4);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(entry, 0x4000);
        cpu.State.StatusRegister = 0x0004;
        cpu.ExecuteInstruction();

        Assert.Equal(handler, cpu.State.ProgramCounter);
        Assert.Equal(entry, bus.Peek(0x3FFA, 4));
        Assert.Equal(0x0004u, bus.Peek(0x3FF8, 2));
        Assert.DoesNotContain(bus.Accesses, access =>
            access.Kind == M68kBusAccessKind.CpuInstructionFetch && access.Address == entry + 2);
    }

    [Fact]
    public void Ec020CachesInstructionFetchesFromTheExtendedRomBank()
    {
        const uint extension = 0xE59C36;
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, extension, 0x7009, 0x4E7B, 0x0002, 0x7201, 0x60FC);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(extension, 0x4000);
        for (var instruction = 0; instruction < 4; instruction++) cpu.ExecuteInstruction();

        var fetches = bus.InstructionFetchWords;
        cpu.ExecuteInstruction();
        cpu.ExecuteInstruction();

        Assert.Equal(1u, cpu.State.D[1]);
        Assert.Equal(extension + 6, cpu.State.ProgramCounter);
        Assert.Equal(fetches, bus.InstructionFetchWords);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void Ec020CompareWordImmediateRefillsInOrderBeforeTheFollowingBranch(int wordOffset)
    {
        const uint line = 0x1200;
        var entry = line + (uint)wordOffset;
        var bus = new Synthetic.SparseRecordingBus();
        bus.Initialize(Code, 0x70014E7B, 4); // Enable the instruction cache using MOVEC D0,CACR.
        bus.Initialize(Code + 4, 0x00024ED0, 4); // JMP (A0)
        bus.Initialize(entry, 0x0C400001, 4); // CMPI.W #1,D0
        bus.Initialize(entry + 4, 0x66FA4E71, 4); // BNE to comparison, NOP
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[0] = entry;
        cpu.ExecuteInstruction();
        cpu.ExecuteInstruction();

        bus.Accesses.Clear();
        cpu.ExecuteInstruction(); // JMP
        cpu.ExecuteInstruction(); // CMPI

        Assert.Equal(entry + 4, cpu.State.ProgramCounter);
        Assert.True((cpu.State.StatusRegister & M68kCpuState.Zero) != 0);
        var expected = wordOffset == 0
            ? new uint[] { line, line + 4, line + 8 }
            : new uint[] { line, line + 4, line + 8, line + 12 };
        Assert.Equal(expected, bus.Accesses
            .Where(a => a.Kind == M68kBusAccessKind.CpuInstructionFetch && a.Address >= line && a.Address < line + 16)
            .Select(a => a.Address));
    }

    [Fact]
    public void Ec020CachedChipPollingLoopOrdersFetchesAroundTheOperandTransfers()
    {
        const uint entry = 0x1200;
        const uint operand = 0x2800;
        var bus = new Synthetic.SparseRecordingBus();
        bus.Initialize(Code, 0x70014E7B, 4);
        bus.Initialize(Code + 4, 0x00024ED0, 4); // Enable cache, then JMP (A0).
        bus.Initialize(entry, 0x3F003039, 4); // MOVE.W D0,-(A7) followed by MOVE.W (abs.l),D0.
        bus.Initialize(entry + 4, operand, 4);
        bus.Initialize(entry + 8, 0x024000FC, 4); // ANDI.W #$FC,D0
        bus.Initialize(entry + 12, 0x0C400060, 4); // CMPI.W #$60,D0
        bus.Initialize(entry + 16, 0x66F0301F, 4); // BNE to the read, then MOVE.W (A7)+,D0.
        bus.Initialize(entry + 20, 0x4E714E71, 4);
        bus.Initialize(operand, 0x63, 2);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[0] = entry;
        cpu.ExecuteInstruction();
        cpu.ExecuteInstruction();

        bus.Accesses.Clear();
        for (var i = 0; i < 5; i++) cpu.ExecuteInstruction(); // JMP through CMPI.

        Assert.Equal(entry + 16, cpu.State.ProgramCounter);
        Assert.Equal(0x60u, cpu.State.D[0]);
        var transfers = bus.Accesses.Where(a =>
            a.Address >= entry + 8 && a.Address <= entry + 20 || a.Address == 0x3FFE || a.Address == operand);
        Assert.Equal(new[]
        {
            (entry + 8, M68kBusAccessKind.CpuInstructionFetch),
            (0x3FFEu, M68kBusAccessKind.CpuDataWrite),
            (entry + 12, M68kBusAccessKind.CpuInstructionFetch),
            (operand, M68kBusAccessKind.CpuDataRead),
            (entry + 16, M68kBusAccessKind.CpuInstructionFetch),
            (entry + 20, M68kBusAccessKind.CpuInstructionFetch)
        }, transfers.Select(a => (a.Address, a.Kind)));
    }

    [Fact]
    public void Ec020MovemPostincrementAccountsForEachBlockingReadOnce()
    {
        var bus = new ZeroWaitCodeBus { ReadMachineDelay = 7 };
        WriteWords(bus, Code, 0x4CD8, 0x0003, 0x4E71); // MOVEM.L (A0)+,D0-D1
        bus.WriteLong(0x2000, 0x12345678);
        bus.WriteLong(0x2004, 0xABCDEF01);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[0] = 0x2000;

        var start = cpu.State.Cycles;
        cpu.ExecuteInstruction();

        Assert.Equal(0x12345678u, cpu.State.D[0]);
        Assert.Equal(0xABCDEF01u, cpu.State.D[1]);
        Assert.Equal(0x2008u, cpu.State.A[0]);
        Assert.Equal(start + 7, bus.LastDataReadStartCycle);
        Assert.Equal(start + 21, cpu.State.Cycles);
    }

    [Fact]
    public void A1200CachedDecrementBranchUsesCacheCaseTiming()
    {
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, Code, 0x7009, 0x4E7B, 0x0002, 0x51C9, 0xFFFE, 0x4E71);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.D[1] = 2;
        cpu.ExecuteInstruction(); // MOVEQ #9,D0
        cpu.ExecuteInstruction(); // MOVEC D0,CACR enables and clears the instruction cache.
        cpu.ExecuteInstruction(); // Cache the branch and its extension.

        var start = cpu.State.NativeCycles;
        cpu.ExecuteInstruction();
        Assert.Equal(6, cpu.State.NativeCycles - start);
        Assert.Equal(Code + 6, cpu.State.ProgramCounter);
        Assert.Equal(0u, cpu.State.D[1]);

        start = cpu.State.NativeCycles;
        cpu.ExecuteInstruction();
        Assert.Equal(10, cpu.State.NativeCycles - start);
        Assert.Equal(Code + 10, cpu.State.ProgramCounter);
        Assert.Equal(0xFFFFu, cpu.State.D[1]);
    }

    [Fact]
    public void A1200CachedByteBranchRetainsHalfCycleAcrossSuccessiveInstructions()
    {
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, Code, 0x7009, 0x4E7B, 0x0002, 0x4E71, 0x66FE);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        for (var instruction = 0; instruction < 4; instruction++) cpu.ExecuteInstruction();

        var start = cpu.State.NativeCycles;
        var machineStart = cpu.State.Cycles;
        var fetches = bus.InstructionFetchWords;
        cpu.ExecuteInstruction();
        Assert.Equal(3, cpu.State.NativeCycles - start);
        cpu.ExecuteInstruction();
        Assert.Equal(6, cpu.State.NativeCycles - start);
        Assert.Equal(3, cpu.State.Cycles - machineStart);
        Assert.Equal(Code + 8, cpu.State.ProgramCounter);
        Assert.Equal(fetches, bus.InstructionFetchWords);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 3)]
    public void A1200UntakenCachedBranchOverlapsFallthrough(bool word, int nativeCycles)
    {
        var bus = new ZeroWaitCodeBus();
        ushort[] instructions = word
            ? [0x7009, 0x4E7B, 0x0002, 0x7200, 0x6600, 0x0002, 0x4E71, 0x60F6]
            : [0x7009, 0x4E7B, 0x0002, 0x7200, 0x6602, 0x4E71, 0x60F8];
        WriteWords(bus, Code, instructions);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        for (var instruction = 0; instruction < 7; instruction++)
            cpu.ExecuteInstruction();

        Assert.Equal(Code + 8, cpu.State.ProgramCounter);
        var start = cpu.State.NativeCycles;
        var fetches = bus.InstructionFetchWords;
        cpu.ExecuteInstruction();

        Assert.Equal(Code + (word ? 12u : 10u), cpu.State.ProgramCounter);
        Assert.Equal(nativeCycles, cpu.State.NativeCycles - start);
        Assert.Equal(fetches, bus.InstructionFetchWords);
    }

    [Fact]
    public void A1200CachedWordBranchUsesOverlappedTakenTiming()
    {
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, Code, 0x7009, 0x4E7B, 0x0002, 0x7200, 0x6000, 0x0004, 0x4E71, 0x60F6);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        for (var instruction = 0; instruction < 6; instruction++)
            cpu.ExecuteInstruction();

        Assert.Equal(Code + 8, cpu.State.ProgramCounter);
        var start = cpu.State.NativeCycles;
        cpu.ExecuteInstruction();

        Assert.Equal(Code + 14, cpu.State.ProgramCounter);
        Assert.Equal(3, cpu.State.NativeCycles - start);
    }

    [Fact]
    public void A1200CachedBriefIndexedJumpUsesOverlappedTiming()
    {
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, Code, 0x7009, 0x4E7B, 0x0002, 0x7200, 0x4EF0, 0x1000, 0x4E71, 0x4E71, 0x60F4);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[0] = Code + 14;
        for (var instruction = 0; instruction < 7; instruction++)
            cpu.ExecuteInstruction();

        Assert.Equal(Code + 8, cpu.State.ProgramCounter);
        var start = cpu.State.NativeCycles;
        cpu.ExecuteInstruction();

        Assert.Equal(Code + 14, cpu.State.ProgramCounter);
        Assert.Equal(4, cpu.State.NativeCycles - start);
    }

    [Fact]
    public void A1200CachedByteCallUsesOverlappedTimingAndPushesReturnAddress()
    {
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, Code, 0x7009, 0x4E7B, 0x0002, 0x7200, 0x6104, 0x60FA, 0x4E71, 0x4E75);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        for (var instruction = 0; instruction < 7; instruction++)
            cpu.ExecuteInstruction();

        Assert.Equal(Code + 8, cpu.State.ProgramCounter);
        var start = cpu.State.NativeCycles;
        cpu.ExecuteInstruction();

        Assert.Equal(Code + 14, cpu.State.ProgramCounter);
        Assert.Equal(0x3FFCu, cpu.State.A[7]);
        Assert.Equal(Code + 10, bus.ReadLong(0x3FFC));
        Assert.Equal(5, cpu.State.NativeCycles - start);
    }

    [Fact]
    public void A1200IndexedAddCountsBlockingReadOnce()
    {
        var bus = new ZeroWaitCodeBus { ReadMachineDelay = 7 };
        WriteWords(bus, Code, 0x7009, 0x4E7B, 0x0002, 0x4E71, 0xD671, 0x4800, 0x60FA);
        bus.WriteWord(0x2000, 3);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[1] = 0x2000;
        for (var instruction = 0; instruction < 5; instruction++) cpu.ExecuteInstruction();

        cpu.ExecuteInstruction(); // ADD.W (A1,D4.L),D3 after its instruction words are cached.
        Assert.Equal(6u, cpu.State.D[3]);
        Assert.Equal(bus.LastDataReadStartCycle + bus.ReadMachineDelay, cpu.State.Cycles);
        Assert.Equal(Code + 12, cpu.State.ProgramCounter);
    }

    [Fact]
    public void A1200IndexedByteWriteCanOverlapExecutionButBlocksNextBusRequest()
    {
        var bus = new ZeroWaitCodeBus { ReadMachineDelay = 4, WriteMachineDelay = 7 };
        WriteWords(bus, Code, 0x7009, 0x4E7B, 0x0002, 0x4E71, 0x1586, 0x4800, 0x121B, 0x60F8);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[2] = 0x2000;
        cpu.State.A[3] = 0x2000;
        cpu.State.D[6] = 0x5A;
        for (var instruction = 0; instruction < 6; instruction++) cpu.ExecuteInstruction();

        cpu.State.A[3] = 0x2000;
        cpu.ExecuteInstruction(); // MOVE.B D6,(A2,D4.L)
        var writeEnd = bus.LastDataWriteEndCycle;
        Assert.True(cpu.State.Cycles < writeEnd);
        cpu.ExecuteInstruction(); // MOVE.B (A3)+,D1
        Assert.Equal(writeEnd, bus.LastDataReadStartCycle);
        Assert.Equal(writeEnd + bus.ReadMachineDelay, cpu.State.Cycles);
        Assert.Equal(0x5Au, cpu.State.D[1]);
        Assert.Equal(0x2001u, cpu.State.A[3]);
    }

    [Fact]
    public void A1200PostincrementByteStoreOverlapsExecutionWithoutAdvancingTheRead()
    {
        var bus = new ZeroWaitCodeBus { ReadMachineDelay = 4, WriteMachineDelay = 7 };
        WriteWords(bus, Code, 0x7009, 0x4E7B, 0x0002, 0x4E71, 0x14C6, 0x121B, 0x60FA);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[2] = cpu.State.A[3] = 0x2000;
        cpu.State.D[6] = 0x5A;
        for (var step = 0; step < 6; step++) cpu.ExecuteInstruction();

        cpu.State.A[2] = cpu.State.A[3] = 0x2000;
        var native = cpu.State.NativeCycles;
        cpu.ExecuteInstruction(); // MOVE.B D6,(A2)+
        Assert.Equal(1, cpu.State.NativeCycles - native);
        Assert.Equal(0x2001u, cpu.State.A[2]);
        var writeEnd = bus.LastDataWriteEndCycle;
        Assert.True(cpu.State.Cycles < writeEnd);
        cpu.ExecuteInstruction(); // MOVE.B (A3)+,D1
        Assert.Equal(writeEnd, bus.LastDataReadStartCycle);
        Assert.Equal(writeEnd + bus.ReadMachineDelay, cpu.State.Cycles);
        Assert.Equal(0x5Au, cpu.State.D[1]);
    }

    [Fact]
    public void A1200ChipReadCanCoverCachedRegisterInstructionsButNotAnAdditionalBusAccess()
    {
        var bus = new ZeroWaitCodeBus { ReadMachineDelay = 4 };
        WriteWords(bus, Code, 0x7009, 0x4E7B, 0x0002, 0x4E71,
            0x1418, 0x7200, 0x1202, 0xC245, 0x1418, 0x60F4);
        bus.WriteWord(0x2000, 0x5ABC);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[0] = 0x2000;
        cpu.State.D[5] = 0xF;
        for (var step = 0; step < 9; step++) cpu.ExecuteInstruction();

        Assert.Equal(Code + 8, cpu.State.ProgramCounter);
        cpu.State.A[0] = 0x2000;
        cpu.ExecuteInstruction();
        var readEnd = cpu.State.Cycles;
        var native = cpu.State.NativeCycles;
        for (var step = 0; step < 3; step++) cpu.ExecuteInstruction();
        Assert.Equal(native, cpu.State.NativeCycles);
        Assert.Equal(0xAu, cpu.State.D[1]);
        Assert.Equal(0x2001u, cpu.State.A[0]);
        cpu.ExecuteInstruction();
        Assert.Equal(readEnd, bus.LastDataReadStartCycle);
        Assert.Equal(readEnd + bus.ReadMachineDelay, cpu.State.Cycles);
        Assert.Equal(0xBCu, cpu.State.D[2]);
    }

    [Theory]
    [InlineData(M68kCpuModel.M68EC020, 0xE702, 0x0C, 0x60, 0x00)]
    [InlineData(M68kCpuModel.M68EC020, 0xE302, 0x40, 0x80, 0x0A)]
    [InlineData(M68kCpuModel.M68EC020, 0xE702, 0x40, 0x00, 0x06)]
    [InlineData(M68kCpuModel.M68EC020, 0xE102, 0x01, 0x00, 0x17)]
    [InlineData(M68kCpuModel.M68020, 0xE702, 0x0C, 0x60, 0x00)]
    [InlineData(M68kCpuModel.M68030, 0xE702, 0x0C, 0x60, 0x00)]
    [InlineData(M68kCpuModel.M68040, 0xE702, 0x0C, 0x60, 0x00)]
    public void AslByteImmediateRetainsUpperBitsLastCarryAndIntermediateOverflow(M68kCpuModel model, ushort opcode, int source, int expected, int flags)
    {
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, Code, opcode);
        using var cpu = model == M68kCpuModel.M68EC020
            ? M68kCoreFactory.Default.CreateA1200Ec020(bus)
            : M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.D[2] = 0xABCD1200u | (uint)source;
        cpu.State.StatusRegister = 0x201F;
        cpu.ExecuteInstruction();
        Assert.Equal(0xABCD1200u | (uint)expected, cpu.State.D[2]);
        Assert.Equal(flags, cpu.State.StatusRegister & 31);
        Assert.Equal(Code + 2, cpu.State.ProgramCounter);
    }

    [Theory]
    [InlineData(0x5239, 0x7FA55AA5u, 0x80A55AA5u, 0x0A)]
    [InlineData(0x5239, 0xFFA55AA5u, 0x00A55AA5u, 0x15)]
    [InlineData(0x5039, 0xF8A55AA5u, 0x00A55AA5u, 0x15)]
    public void AddqByteAbsoluteLongRetainsAddressWidthQuickEightAndFlags(ushort opcode, uint initial, uint expected, int flags)
    {
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, Code, opcode, 0x001E, 0x1234);
        bus.WriteLong(0x1E1234, initial);
        bus.WriteLong(0x1234, 0xDEADBEEF);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.StatusRegister = 0x201F;
        cpu.ExecuteInstruction();
        Assert.Equal(expected, bus.ReadLong(0x1E1234));
        Assert.Equal(0xDEADBEEFu, bus.ReadLong(0x1234));
        Assert.Equal(flags, cpu.State.StatusRegister & 31);
        Assert.Equal(Code + 6, cpu.State.ProgramCounter);
    }

    [Theory]
    [InlineData(M68kCpuModel.M68EC020, 0x8210, 0xA5A50001u, 0x80A55AA5u, 0xA5A50081u, 0x18)]
    [InlineData(M68kCpuModel.M68EC020, 0x8250, 0xA5A50010u, 0x80005AA5u, 0xA5A58010u, 0x18)]
    [InlineData(M68kCpuModel.M68EC020, 0x8210, 0xA5A50000u, 0x005AA55Au, 0xA5A50000u, 0x14)]
    [InlineData(M68kCpuModel.M68020, 0x8210, 0xA5A50001u, 0x80A55AA5u, 0xA5A50081u, 0x18)]
    [InlineData(M68kCpuModel.M68030, 0x8210, 0xA5A50001u, 0x80A55AA5u, 0xA5A50081u, 0x18)]
    [InlineData(M68kCpuModel.M68040, 0x8210, 0xA5A50001u, 0x80A55AA5u, 0xA5A50081u, 0x18)]
    public void OrIndirectPreservesUpperDataBitsSourceAndAddress(M68kCpuModel model, ushort opcode, uint destination, uint source, uint expected, int flags)
    {
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, Code, opcode);
        bus.WriteLong(0x2000, source);
        using var cpu = model == M68kCpuModel.M68EC020
            ? M68kCoreFactory.Default.CreateA1200Ec020(bus)
            : M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[0] = 0x2000;
        cpu.State.D[1] = destination;
        cpu.State.StatusRegister = 0x201F;
        cpu.ExecuteInstruction();
        Assert.Equal(expected, cpu.State.D[1]);
        Assert.Equal(source, bus.ReadLong(0x2000));
        Assert.Equal(0x2000u, cpu.State.A[0]);
        Assert.Equal(flags, cpu.State.StatusRegister & 31);
        Assert.Equal(Code + 2, cpu.State.ProgramCounter);
    }

    [Theory]
    [InlineData(0x065A, 0x7FFFA55Au, 0x8000A55Au, 2u, 0x0A)]
    [InlineData(0x065A, 0xFFFFA55Au, 0x0000A55Au, 2u, 0x15)]
    [InlineData(0x061F, 0xFF5AA55Au, 0x005AA55Au, 2u, 0x15)]
    [InlineData(0x069A, 0xFFFFFFFFu, 0u, 4u, 0x15)]
    public void AddiPostIncrementUsesSizedArithmeticAndStackStride(ushort opcode, uint initial, uint expected, uint stride, int flags)
    {
        var bus = new ZeroWaitCodeBus();
        if ((opcode & 0xC0) == 0x80) WriteWords(bus, Code, opcode, 0, 1);
        else WriteWords(bus, Code, opcode, 1);
        bus.WriteLong(0x2000, initial);
        bus.WriteWord(0x2004, 0x5AA5);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x2000);
        cpu.State.A[opcode & 7] = 0x2000;
        cpu.State.StatusRegister = 0x201F;
        cpu.ExecuteInstruction();
        Assert.Equal(expected, bus.ReadLong(0x2000));
        Assert.Equal(0x5AA5, bus.ReadWord(0x2004));
        Assert.Equal(0x2000u + stride, cpu.State.A[opcode & 7]);
        Assert.Equal(flags, cpu.State.StatusRegister & 31);
        Assert.Equal(Code + ((opcode & 0xC0) == 0x80 ? 6u : 4u), cpu.State.ProgramCounter);
        if ((opcode & 7) == 7) Assert.Equal(0x2000u + stride, cpu.State.InterruptStackPointer);
    }

    [Fact]
    public void NewMemoryArithmeticPlansRetainReadModifyWriteBarrier()
    {
        foreach (var key in new[] { M68kInstructionTimingKey.EorByteDataToAddressIndirect, M68kInstructionTimingKey.EorWordDataToAddressIndirect, M68kInstructionTimingKey.EorLongDataToAddressIndirect,
            M68kInstructionTimingKey.AddiByteImmediateToPostIncrement, M68kInstructionTimingKey.AddiWordImmediateToPostIncrement, M68kInstructionTimingKey.AddiLongImmediateToPostIncrement,
            M68kInstructionTimingKey.AddqByteAbsoluteLong })
        {
            Assert.True((M68020TimingModel.GetPlan(key).Barriers & M68kTimingBarrier.ReadModifyWrite) != 0);
            Assert.True((M68030TimingModel.GetPlan(key).Barriers & M68kTimingBarrier.ReadModifyWrite) != 0);
        }
    }

    [Theory]
    [InlineData(0xB353, 0xAAAA5678u, 0xA55A5AA5u, 0xF3225AA5u, 0x18)]
    [InlineData(0xB313, 0xFFFF0080u, 0x80A55AA5u, 0x00A55AA5u, 0x14)]
    [InlineData(0xB393, 0x12345678u, 0x12345678u, 0u, 0x14)]
    public void EorIndirectModifiesOnlySelectedMemoryWidthAndPreservesSource(ushort opcode, uint source, uint initial, uint expected, int flags)
    {
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, Code, opcode);
        bus.WriteLong(0x2000, initial);
        bus.WriteWord(0x2004, 0x5AA5);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.D[1] = source;
        cpu.State.A[3] = 0x2000;
        cpu.State.StatusRegister = 0x201F;
        cpu.ExecuteInstruction();
        Assert.Equal(expected, bus.ReadLong(0x2000));
        Assert.Equal(0x5AA5, bus.ReadWord(0x2004));
        Assert.Equal(source, cpu.State.D[1]);
        Assert.Equal(0x2000u, cpu.State.A[3]);
        Assert.Equal(flags, cpu.State.StatusRegister & 31);
        Assert.Equal(Code + 2, cpu.State.ProgramCounter);
    }

    [Theory]
    [InlineData(0xB220, 0x00000473u, 0x73u, 0x14)]
    [InlineData(0xB220, 0xABCD0080u, 1u, 0x12)]
    [InlineData(0xB220, 0xABCD0000u, 1u, 0x19)]
    [InlineData(0xB260, 0xABCD8000u, 1u, 0x12)]
    [InlineData(0xB260, 0xABCD0000u, 1u, 0x19)]
    [InlineData(0xB2A0, 0x80000000u, 1u, 0x12)]
    [InlineData(0xB2A0, 0u, 1u, 0x19)]
    [InlineData(0xB227, 0xABCD005Au, 0x5Au, 0x14)]
    public void CmpPredecrementReadsSelectedWidthPreservesOperandsAndExtend(ushort opcode, uint destination, uint source, int flags)
    {
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, Code, opcode);
        var sizeCode = (opcode >> 6) & 3;
        var sourceRegister = opcode & 7;
        var stride = sizeCode == 0 ? (sourceRegister == 7 ? 2u : 1u) : sizeCode == 1 ? 2u : 4u;
        const uint operand = 0x2000;
        if (sizeCode == 0) bus.WriteWord(operand, (ushort)((source << 8) | 0xA5));
        else if (sizeCode == 1) WriteWords(bus, operand, (ushort)source, 0xA55A);
        else bus.WriteLong(operand, source);
        var originalMemory = bus.ReadLong(operand);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, operand + stride);
        cpu.State.A[sourceRegister] = operand + stride;
        cpu.State.D[1] = destination;
        cpu.State.StatusRegister = 0x201F;
        cpu.ExecuteInstruction();
        Assert.Equal(destination, cpu.State.D[1]);
        Assert.Equal(operand, cpu.State.A[sourceRegister]);
        Assert.Equal(originalMemory, bus.ReadLong(operand));
        Assert.Equal(flags, cpu.State.StatusRegister & 31);
        Assert.Equal(Code + 2, cpu.State.ProgramCounter);
        if (sourceRegister == 7) Assert.Equal(operand, cpu.State.InterruptStackPointer);
    }

    [Theory]
    [InlineData(0x20F8, 0x0068, 0x80000000u, 0x80000000u, 4u, 0x18)]
    [InlineData(0x20F8, 0xFFF0, 0x12345678u, 0x12345678u, 4u, 0x10)]
    [InlineData(0x30F8, 0x0068, 0x80005AA5u, 0x8000A55Au, 2u, 0x18)]
    [InlineData(0x10F8, 0x0068, 0x005AA55Au, 0x00A5A55Au, 1u, 0x14)]
    [InlineData(0x1EF8, 0x0068, 0x805AA55Au, 0x80A5A55Au, 2u, 0x18)]
    public void MoveAbsoluteWordToPostIncrementSignExtendsAddressAndWritesSelectedWidth(ushort opcode, ushort extension, uint source, uint expected, uint stride, int flags)
    {
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, Code, opcode, extension);
        var sourceAddress = unchecked((uint)(int)(short)extension);
        bus.WriteLong(sourceAddress, source);
        bus.WriteLong(0x2000, 0xA5A5A55A);
        bus.WriteWord(0x2004, 0x5AA5);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x2000);
        var destination = (opcode >> 9) & 7;
        cpu.State.A[destination] = 0x2000;
        cpu.State.StatusRegister = 0x201F;
        cpu.ExecuteInstruction();
        Assert.Equal(source, bus.ReadLong(sourceAddress));
        Assert.Equal(expected, bus.ReadLong(0x2000));
        Assert.Equal(0x5AA5, bus.ReadWord(0x2004));
        Assert.Equal(0x2000u + stride, cpu.State.A[destination]);
        Assert.Equal(Code + 4, cpu.State.ProgramCounter);
        Assert.Equal(flags, cpu.State.StatusRegister & 31);
        if (destination == 7) Assert.Equal(0x2000u + stride, cpu.State.InterruptStackPointer);
    }

    [Fact]
    public void MoveAbsoluteWordToAliasedPostIncrementReadsBeforeWriting()
    {
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, Code, 0x20F8, 0x0068);
        bus.WriteLong(0x68, 0x87654321);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[0] = 0x68;
        cpu.State.StatusRegister = 0x201F;
        cpu.ExecuteInstruction();
        Assert.Equal(0x87654321u, bus.ReadLong(0x68));
        Assert.Equal(0x6Cu, cpu.State.A[0]);
        Assert.Equal(0x18, cpu.State.StatusRegister & 31);
    }

    [Theory]
    [InlineData(0x36B9, 0x80005AA5u, 0x8000A55Au, 0x18)]
    [InlineData(0x36B9, 0x00005AA5u, 0x0000A55Au, 0x14)]
    [InlineData(0x16B9, 0x805AA55Au, 0x80A5A55Au, 0x18)]
    public void MoveAbsoluteLongToIndirectUsesFullSourceAddressAndSelectedWidth(ushort opcode, uint source, uint expected, int flags)
    {
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, Code, opcode, 0x001E, 0x1234);
        bus.WriteLong(0x1E1234, source);
        bus.WriteLong(0x1234, 0xDEADBEEF);
        bus.WriteLong(0x2000, 0xA5A5A55A);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[3] = 0x2000;
        cpu.State.StatusRegister = 0x201F;
        cpu.ExecuteInstruction();
        Assert.Equal(source, bus.ReadLong(0x1E1234));
        Assert.Equal(0xDEADBEEFu, bus.ReadLong(0x1234));
        Assert.Equal(expected, bus.ReadLong(0x2000));
        Assert.Equal(0x2000u, cpu.State.A[3]);
        Assert.Equal(Code + 6, cpu.State.ProgramCounter);
        Assert.Equal(flags, cpu.State.StatusRegister & 31);
    }

    [Theory]
    [InlineData(M68kCpuModel.M68020, 0xB220)]
    [InlineData(M68kCpuModel.M68030, 0xB220)]
    [InlineData(M68kCpuModel.M68040, 0xB220)]
    [InlineData(M68kCpuModel.M68020, 0x20F8)]
    [InlineData(M68kCpuModel.M68030, 0x20F8)]
    [InlineData(M68kCpuModel.M68040, 0x20F8)]
    public void CapturedFormsRetainSharedModelsAnd040Fallback(M68kCpuModel model, ushort opcode)
    {
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, Code, opcode, 0x0068);
        bus.WriteLong(0x68, 0x12345678);
        bus.WriteWord(0x2000, 0x73A5);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[0] = opcode == 0xB220 ? 0x2001u : 0x2000u;
        cpu.State.D[1] = 0x473;
        cpu.State.StatusRegister = 0x201F;
        cpu.ExecuteInstruction();
        Assert.Equal(opcode == 0xB220 ? 0x2000u : 0x2004u, cpu.State.A[0]);
        Assert.Equal(0x473u, cpu.State.D[1]);
        Assert.Equal(opcode == 0xB220 ? 0x14 : 0x10, cpu.State.StatusRegister & 31);
        Assert.Equal(opcode == 0xB220 ? 0x73A50000u : 0x12345678u, bus.ReadLong(0x2000));
        Assert.Equal(Code + (opcode == 0xB220 ? 2u : 4u), cpu.State.ProgramCounter);
    }

    [Theory]
    [InlineData(0x21D8, 0x0068, 0x87654321u, 0x87654321u, 4u, 0x18)]
    [InlineData(0x31D8, 0xFFF0, 0x80005AA5u, 0x8000A55Au, 2u, 0x18)]
    [InlineData(0x11DF, 0xFFF0, 0x005AA55Au, 0x00A5A55Au, 2u, 0x14)]
    public void MovePostIncrementToAbsoluteWordKeepsSignedDestinationAndSourceStride(ushort opcode, ushort extension, uint source, uint expected, uint stride, int flags)
    {
        var bus = new ZeroWaitCodeBus();
        WriteWords(bus, Code, opcode, extension);
        bus.WriteLong(0x2000, source);
        var destination = unchecked((uint)(int)(short)extension);
        bus.WriteLong(destination, 0xA5A5A55A);
        using var cpu = M68kCoreFactory.Default.CreateA1200Ec020(bus);
        cpu.Reset(Code, 0x2000);
        cpu.State.A[opcode & 7] = 0x2000;
        cpu.State.StatusRegister = 0x201F;
        cpu.ExecuteInstruction();
        Assert.Equal(expected, bus.ReadLong(destination));
        Assert.Equal(source, bus.ReadLong(0x2000));
        Assert.Equal(0x2000u + stride, cpu.State.A[opcode & 7]);
        Assert.Equal(Code + 4, cpu.State.ProgramCounter);
        Assert.Equal(flags, cpu.State.StatusRegister & 31);
        if ((opcode & 7) == 7) Assert.Equal(0x2000u + stride, cpu.State.InterruptStackPointer);
    }

    [Theory]
    [InlineData(M68kCpuModel.M68020, 0x36B9)]
    [InlineData(M68kCpuModel.M68030, 0x36B9)]
    [InlineData(M68kCpuModel.M68040, 0x36B9)]
    [InlineData(M68kCpuModel.M68020, 0x21D8)]
    [InlineData(M68kCpuModel.M68030, 0x21D8)]
    [InlineData(M68kCpuModel.M68040, 0x21D8)]
    [InlineData(M68kCpuModel.M68020, 0xB353)]
    [InlineData(M68kCpuModel.M68030, 0xB353)]
    [InlineData(M68kCpuModel.M68040, 0xB353)]
    public void ContinuationFormsRetainSharedModelsAnd040Fallback(M68kCpuModel model, ushort opcode)
    {
        var bus = new ZeroWaitCodeBus();
        if (opcode == 0x36B9) WriteWords(bus, Code, opcode, 0, 0x2000);
        else WriteWords(bus, Code, opcode, 0x3000);
        bus.WriteLong(0x2000, 0x12345678);
        bus.WriteLong(0x3000, 0xA55A5AA5);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset(Code, 0x4000);
        cpu.State.A[0] = 0x2000;
        cpu.State.A[3] = opcode == 0xB353 ? 0x2000u : 0x3000u;
        cpu.State.D[1] = 0x5555A55A;
        cpu.State.StatusRegister = 0x201F;
        cpu.ExecuteInstruction();
        Assert.Equal(opcode == 0xB353 ? 0xB76E5678u : 0x12345678u, bus.ReadLong(0x2000));
        Assert.Equal(opcode switch { 0x36B9 => 0x12345AA5u, 0x21D8 => 0x12345678u, _ => 0xA55A5AA5u }, bus.ReadLong(0x3000));
        Assert.Equal(opcode == 0x21D8 ? 0x2004u : 0x2000u, cpu.State.A[0]);
        Assert.Equal(opcode == 0xB353 ? 0x2000u : 0x3000u, cpu.State.A[3]);
        Assert.Equal(0x5555A55Au, cpu.State.D[1]);
        Assert.Equal(opcode == 0xB353 ? 0x18 : 0x10, cpu.State.StatusRegister & 31);
        Assert.Equal(Code + (opcode switch { 0x36B9 => 6u, 0x21D8 => 4u, _ => 2u }), cpu.State.ProgramCounter);
    }
}
