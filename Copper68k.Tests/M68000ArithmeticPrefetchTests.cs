namespace Copper68k.Tests;

public sealed class M68000ArithmeticPrefetchTests
{
    public static TheoryData<int, ushort, int, bool> WaitedRefills => new()
    {
        // Register shifts, ADD/SUB, ADDA, and immediate MULU.
        { 0, 0xE248, 4, false }, { 1, 0xE248, 4, false }, { 2, 0xE248, 4, false },
        { 0, 0xD4C0, 4, false }, { 1, 0xD4C0, 4, false }, { 2, 0xD4C0, 4, false },
        { 0, 0x9084, 4, false }, { 1, 0x9084, 4, false }, { 2, 0x9084, 4, false },
        { 0, 0xD283, 4, false }, { 1, 0xD283, 4, false }, { 2, 0xD283, 4, false },
        { 0, 0xD08E, 4, false }, { 1, 0xD08E, 4, false }, { 2, 0xD08E, 4, false },
        { 0, 0x9288, 4, false }, { 1, 0x9288, 4, false }, { 2, 0x9288, 4, false },
        { 0, 0xCCFC, 36, true }, { 1, 0xCCFC, 36, true }, { 2, 0xCCFC, 36, true }
    };

    [Theory]
    [MemberData(nameof(WaitedRefills))]
    public void PreservesInternalCyclesAfterAWaitedFinalRefill(
        int dispatch, ushort opcode, int internalCycles, bool immediate)
    {
        var finalAddress = immediate ? 0x100Au : 0x1008u;
        var bus = new WaitedFetchBus(finalAddress)
        {
            Words =
            {
                [0x1000] = 0x6002, // Prime the target queue through a taken branch.
                [0x1004] = opcode,
                [0x1006] = immediate ? (ushort)2 : (ushort)0x4E71,
                [0x1008] = 0x4E71,
                [0x100A] = 0x4E71
            }
        };
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.ExecuteInstruction();

        cpu.ExecuteInstruction();

        var finalFetch = bus.Fetches[^1];
        Assert.Equal(finalAddress, finalFetch.Address);
        Assert.Equal(finalFetch.ReadyCycle + internalCycles, cpu.State.Cycles);
        var recognition = (IM68000InterruptRecognition)cpu;
        Assert.Equal(bus.Fetches[^2].ReadyCycle, recognition.LastInterruptSampleCycle);
    }

    [Theory]
    [InlineData(0, 0xB1FC)]
    [InlineData(1, 0xB1FC)]
    [InlineData(2, 0xB1FC)]
    [InlineData(0, 0xB5C9)]
    [InlineData(1, 0xB5C9)]
    [InlineData(2, 0xB5C9)]
    [InlineData(0, 0xB5C0)]
    [InlineData(1, 0xB5C0)]
    [InlineData(2, 0xB5C0)]
    public void CompareAddressLongKeepsItsTwoClocksAfterAWaitedRefill(int dispatch, ushort opcode)
    {
        var immediate = opcode == 0xB1FC;
        var refill = immediate ? 0x100Cu : 0x1008u;
        var bus = new WaitedFetchBus(refill)
        {
            Words =
            {
                [0x1000] = 0x6002,
                [0x1004] = opcode,
                [0x1006] = immediate ? (ushort)0x0006 : (ushort)0x66F6,
                [0x1008] = immediate ? (ushort)0x19EC : (ushort)0x4E71,
                [0x100A] = 0x66F6,
                [0x100C] = 0x4E71,
            }
        };
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.A[0] = 0x619EC;
        cpu.State.A[1] = cpu.State.A[2] = 0x619EC;
        cpu.State.D[0] = 0x619EC;
        cpu.ExecuteInstruction();
        var queuedSuccessorReady = bus.Fetches[^1].ReadyCycle;
        bus.Fetches.Clear();

        cpu.ExecuteInstruction();

        uint[] expectedFetches = immediate ? [0x1008, 0x100A, 0x100C] : [0x1008];
        Assert.Equal(expectedFetches, bus.Fetches.Select(fetch => fetch.Address));
        Assert.Equal(bus.Fetches[^1].ReadyCycle + 2, cpu.State.Cycles);
        var sample = immediate ? bus.Fetches[^2].ReadyCycle : queuedSuccessorReady;
        Assert.Equal(sample, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
        Assert.True(cpu.State.GetFlag(M68kCpuState.Zero));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ClearLongKeepsItsTwoClocksAfterTheFinalRefill(int dispatch)
    {
        var bus = new WaitedFetchBus(0x1008)
        {
            Words =
            {
                [0x1000] = 0x6002,
                [0x1004] = 0x4280, // CLR.L D0
                [0x1006] = 0x4E71,
                [0x1008] = 0x4E71
            }
        };
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.D[0] = 0x89ABCDEF;
        cpu.ExecuteInstruction();
        var startCycle = cpu.State.Cycles;

        cpu.ExecuteInstruction();

        var finalFetch = bus.Fetches[^1];
        Assert.Equal(0x1008u, finalFetch.Address);
        Assert.Equal(startCycle + bus.M68000BusCycleStartDelay, finalFetch.RequestedCycle);
        var recognition = (IM68000InterruptRecognition)cpu;
        Assert.Equal(startCycle, recognition.LastInterruptSampleCycle);
        Assert.Equal(finalFetch.ReadyCycle + 2, cpu.State.Cycles);
        Assert.Equal(0u, cpu.State.D[0]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void UnsignedDivideWaitsForTheArithmeticBeforeTheFinalRefill(int dispatch)
    {
        const uint dividend = 0x1234;
        const ushort divisor = 17;
        var bus = new WaitedFetchBus(0x1008)
        {
            Words =
            {
                [0x1000] = 0x6002,
                [0x1004] = 0x86C2, // DIVU.W D2,D3
                [0x1006] = 0x4E71,
                [0x1008] = 0x4E71
            }
        };
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.D[2] = divisor;
        cpu.State.D[3] = dividend;
        cpu.ExecuteInstruction();
        var startCycle = cpu.State.Cycles;
        var divideClocks = M68kIntegerSemantics.GetDivideCoreCycles(dividend, divisor, signed: false);

        cpu.ExecuteInstruction();

        var finalFetch = bus.Fetches[^1];
        Assert.Equal(0x1008u, finalFetch.Address);
        Assert.Equal(startCycle + divideClocks + bus.M68000BusCycleStartDelay, finalFetch.RequestedCycle);
        Assert.Equal(startCycle + divideClocks, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
        Assert.Equal(((dividend % divisor) << 16) | (dividend / divisor), cpu.State.D[3]);
    }

    [Theory]
    [InlineData(0, 0x0684, 0x12347878)]
    [InlineData(1, 0x0684, 0x12347878)]
    [InlineData(2, 0x0684, 0x12347878)]
    [InlineData(0, 0x0484, 0x123433B8)]
    [InlineData(1, 0x0484, 0x123433B8)]
    [InlineData(2, 0x0484, 0x123433B8)]
    public void ImmediateLongArithmeticKeepsFourClocksAfterTheFinalRefill(
        int dispatch, ushort opcode, uint expectedResult)
    {
        var bus = new WaitedFetchBus(0x100C)
        {
            Words =
            {
                [0x1000] = 0x6002,
                [0x1004] = opcode,
                [0x1006] = 0,
                [0x1008] = 0x2260,
                [0x100A] = 0x4E71,
                [0x100C] = 0x4E71
            }
        };
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.D[4] = 0x12345618;
        cpu.ExecuteInstruction();

        cpu.ExecuteInstruction();

        var finalFetch = bus.Fetches[^1];
        Assert.Equal(0x100Cu, finalFetch.Address);
        Assert.Equal(finalFetch.ReadyCycle + 4, cpu.State.Cycles);
        Assert.Equal(bus.Fetches[^3].ReadyCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
        Assert.Equal(expectedResult, cpu.State.D[4]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ImmediateRegisterBitTestKeepsTwoClocksAfterTheFinalRefill(int dispatch)
    {
        var bus = new WaitedFetchBus(0x100A)
        {
            Words =
            {
                [0x1000] = 0x6002,
                [0x1004] = 0x0800, // BTST #1,D0
                [0x1006] = 1,
                [0x1008] = 0x4E71,
                [0x100A] = 0x4E71
            }
        };
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.D[0] = 2;
        cpu.State.StatusRegister = 0x271F;
        cpu.ExecuteInstruction();
        var readyBeforeImmediate = bus.Fetches[^1].ReadyCycle;

        cpu.ExecuteInstruction();

        var finalFetch = bus.Fetches[^1];
        Assert.Equal(0x100Au, finalFetch.Address);
        Assert.Equal(finalFetch.ReadyCycle + 2, cpu.State.Cycles);
        Assert.Equal(readyBeforeImmediate, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
        Assert.Equal(0x271B, cpu.State.StatusRegister);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void PcRelativeWordAddRefillsImmediatelyAfterTheWaitedOperand(int dispatch)
    {
        var bus = new WaitedFetchBus(0x2000, waitedDataRead: true)
        {
            Words =
            {
                [0x1000] = 0x6002,
                [0x1004] = 0xD27A, // ADD.W ($0FFA,PC),D1
                [0x1006] = 0x0FFA,
                [0x1008] = 0x4E71,
                [0x100A] = 0x4E71,
                [0x2000] = 7
            }
        };
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.D[1] = 0x12340003;
        cpu.ExecuteInstruction();

        cpu.ExecuteInstruction();

        var operandCycle = Assert.IsType<long>(bus.OperandReadyCycle);
        var finalFetch = bus.Fetches[^1];
        Assert.Equal(0x100Au, finalFetch.Address);
        Assert.Equal(operandCycle + bus.M68000BusCycleStartDelay, finalFetch.RequestedCycle);
        Assert.Equal(bus.Fetches[^2].ReadyCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
        Assert.Equal(0x1234000Au, cpu.State.D[1]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void MoveImmediateToCcrRefetchesTheFollowingOpcodeAfterTheInternalClocks(int dispatch)
    {
        var bus = new WaitedFetchBus(0x1008)
        {
            Words =
            {
                [0x1000] = 0x6002,
                [0x1004] = 0x44FC, // MOVE #$10,CCR
                [0x1006] = 0x0010,
                [0x1008] = 0x4E71,
                [0x100A] = 0x4E71
            }
        };
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.ExecuteInstruction();
        var begin = bus.Fetches.Count;

        cpu.ExecuteInstruction();

        var reads = bus.Fetches.Skip(begin).ToArray();
        Assert.Equal(new uint[] { 0x1008, 0x1008, 0x100A }, reads.Select(fetch => fetch.Address));
        Assert.Equal(reads[0].ReadyCycle + 4 + bus.M68000BusCycleStartDelay, reads[1].RequestedCycle);
        Assert.Equal(reads[1].ReadyCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
        Assert.Equal(reads[2].ReadyCycle, cpu.State.Cycles);
        Assert.Equal(0x10, cpu.State.StatusRegister & 0x1F);
    }

    [Theory]
    [InlineData(0, 0x1008)]
    [InlineData(1, 0x1008)]
    [InlineData(2, 0x1008)]
    [InlineData(0, 0x100A)]
    [InlineData(1, 0x100A)]
    [InlineData(2, 0x100A)]
    public void TrueDbccCompletesBothFallthroughReadsWhenPrefetchWaits(int dispatch, uint waitedAddress)
    {
        var bus = new WaitedFetchBus(waitedAddress)
        {
            Words =
            {
                [0x1000] = 0x6002, // Fill the opcode queue with a taken BRA.
                [0x1004] = 0x5AC9, // DBPL D1. The condition is true.
                [0x1006] = 0x0003,
                [0x1008] = 0x6B02, // The following BMI must also fall through.
                [0x100A] = 0x4E71,
                [0x100C] = 0x4E71
            }
        };
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.StatusRegister = M68kCpuState.Supervisor;
        cpu.State.D[1] = 2;
        cpu.ExecuteInstruction();
        var start = bus.Fetches.Count;

        cpu.ExecuteInstruction();

        Assert.Equal(0x1008u, cpu.State.ProgramCounter);
        Assert.Equal(2u, cpu.State.D[1]);
        var reads = bus.Fetches.Skip(start).ToArray();
        Assert.Equal(new uint[] { 0x1008, 0x100A }, reads.Select(read => read.Address));
        Assert.Equal(reads[0].ReadyCycle + bus.M68000BusCycleStartDelay, reads[1].RequestedCycle);
        Assert.Equal(reads[0].ReadyCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
        Assert.Equal(reads[1].ReadyCycle, cpu.State.Cycles);
        cpu.ExecuteInstruction();
        Assert.Equal(0x100Au, cpu.State.ProgramCounter);
    }

    [Theory]
    [InlineData(0xC3F1, 0x3000, 4, 66)]
    [InlineData(0xC2F1, 0x3000, 4, 50)]
    [InlineData(0xC3FB, 0x3800, 4, 66)]
    [InlineData(0xC2FB, 0x3800, 4, 50)]
    [InlineData(0xC3E1, 0x4E71, 4, 66)]
    [InlineData(0xC2E1, 0x4E71, 4, 50)]
    [InlineData(0xC3E9, 0, 2, 66)]
    [InlineData(0xC2E9, 0, 2, 50)]
    public void WordMultiplyPlacesEffectiveAddressClocksBeforeTheFirstTransfer(
        ushort opcode, ushort extension, int firstTransferDelay, int internalTail)
    {
        const uint operandAddress = 0x2000;
        var predecrement = extension == 0x4E71;
        var pcIndexed = extension == 0x3800;
        var bus = new WaitedFetchBus(operandAddress, waitedDataRead: true)
        {
            Words =
            {
                [0x1000] = 0x6002,
                [0x1004] = opcode,
                [0x1006] = extension,
                [0x1008] = 0x4E71,
                [0x100A] = 0x4E71,
                [operandAddress] = 0x5555
            }
        };
        using var cpu = new M68kInterpreter(bus);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.A[1] = predecrement ? operandAddress + 2 : operandAddress;
        cpu.State.D[1] = 3;
        cpu.State.D[3] = pcIndexed ? operandAddress - 0x1006 : 0;
        cpu.ExecuteInstruction();
        var queuedWordReady = bus.Fetches[^1].ReadyCycle;

        cpu.ExecuteInstruction();

        var operandRequest = Assert.IsType<long>(bus.OperandRequestedCycle);
        var operandReady = Assert.IsType<long>(bus.OperandReadyCycle);
        var refill = bus.Fetches[^1];
        if (predecrement)
        {
            Assert.Equal(queuedWordReady + firstTransferDelay, operandRequest);
            Assert.Equal(0x1008u, refill.Address);
            Assert.Equal(operandAddress, cpu.State.A[1]);
        }
        else
        {
            var successor = bus.Fetches[^2];
            Assert.Equal(0x1008u, successor.Address);
            Assert.Equal(queuedWordReady + firstTransferDelay, successor.RequestedCycle);
            Assert.Equal(successor.ReadyCycle + bus.M68000BusCycleStartDelay, operandRequest);
            Assert.Equal(0x100Au, refill.Address);
        }
        Assert.Equal(operandReady + bus.M68000BusCycleStartDelay, refill.RequestedCycle);
        Assert.Equal(refill.ReadyCycle + internalTail, cpu.State.Cycles);
        Assert.Equal(0xFFFFu, cpu.State.D[1]);
    }

    [Theory]
    [InlineData(0, 0xB231, 0x3000, 0)]
    [InlineData(0, 0xB271, 0x3000, 0)]
    [InlineData(1, 0xB271, 0x3000, 0)]
    [InlineData(2, 0xB271, 0x3000, 0)]
    [InlineData(0, 0xB23B, 0x3800, 0)]
    [InlineData(0, 0xB27B, 0x3800, 0)]
    [InlineData(0, 0xB221, 0x4E71, 0)]
    [InlineData(0, 0xB261, 0x4E71, 0)]
    [InlineData(0, 0xB2F1, 0x3000, 2)]
    [InlineData(0, 0xB2FB, 0x3800, 2)]
    [InlineData(0, 0xB2E1, 0x4E71, 2)]
    public void MemoryComparePlacesEffectiveAddressClocksBeforeTheFirstTransfer(
        int dispatch, ushort opcode, ushort queuedWord, int internalTail)
    {
        const uint operandAddress = 0x2000;
        var predecrement = (opcode & 0x38) == 0x20;
        var pcIndexed = (opcode & 0x3F) == 0x3B;
        var operandSize = (opcode & 0xC0) == 0 ? 1u : 2u;
        var bus = new WaitedFetchBus(operandAddress, waitedDataRead: true)
        {
            Words =
            {
                [0x1000] = 0x6002, // Prime the opcode and next word in the queue.
                [0x1004] = opcode,
                [0x1006] = queuedWord,
                [0x1008] = 0x4E71,
                [0x100A] = 0x4E71,
                [operandAddress] = 7
            }
        };
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.A[1] = predecrement ? operandAddress + operandSize : operandAddress;
        cpu.State.D[1] = 7;
        cpu.State.D[3] = pcIndexed ? operandAddress - 0x1006 : 0;
        cpu.State.StatusRegister |= M68kCpuState.Extend;
        cpu.ExecuteInstruction();
        var queuedWordReady = bus.Fetches[^1].ReadyCycle;

        cpu.ExecuteInstruction();

        var operandRequest = Assert.IsType<long>(bus.OperandRequestedCycle);
        var operandReady = Assert.IsType<long>(bus.OperandReadyCycle);
        var firstTransfer = queuedWordReady + bus.M68000BusCycleStartDelay + 2;
        var refill = bus.Fetches[^1];
        if (predecrement)
        {
            Assert.Equal(firstTransfer, operandRequest);
            Assert.Equal(0x1008u, refill.Address);
        }
        else
        {
            var successor = bus.Fetches[^2];
            Assert.Equal(0x1008u, successor.Address);
            Assert.Equal(firstTransfer, successor.RequestedCycle);
            Assert.Equal(successor.ReadyCycle + bus.M68000BusCycleStartDelay, operandRequest);
            Assert.Equal(0x100Au, refill.Address);
        }
        Assert.Equal(operandReady + bus.M68000BusCycleStartDelay, refill.RequestedCycle);
        Assert.Equal(refill.ReadyCycle + internalTail, cpu.State.Cycles);
        Assert.Equal(operandAddress, cpu.State.A[1]);
        Assert.Equal(7u, cpu.State.D[1]);
        Assert.Equal(internalTail == 0, cpu.State.GetFlag(M68kCpuState.Zero));
        Assert.True(cpu.State.GetFlag(M68kCpuState.Extend));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public void NotByteRegisterSamplesIplBeforeAWaitedFinalRefill(int dispatch, bool batch)
    {
        var bus = new WaitedFetchBus(0x1008)
        {
            Words =
            {
                [0x1000] = 0x6002, // Prime the queue at $1004.
                [0x1004] = 0x4606, // NOT.B D6
                [0x1006] = 0x4E71,
                [0x1008] = 0x4E71,
                [0x100A] = 0x4E71
            }
        };
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.StatusRegister = 0x2010;
        cpu.State.D[6] = 0x12345600;
        cpu.ExecuteInstruction();
        var startCycle = cpu.State.Cycles;
        var pinRise = startCycle + 4;

        if (batch)
        {
            var boundary = new TraceBatchBoundary();
            Assert.Equal(1, ((IM68kBatchCore)cpu).ExecuteInstructions(2, pinRise, boundary));
            Assert.Equal(1, boundary.BatchedInstructions);
        }
        else
        {
            cpu.ExecuteInstruction();
        }

        var refill = bus.Fetches[^1];
        var interrupt = (IM68000InterruptRecognition)cpu;
        Assert.Equal(0x1008u, refill.Address);
        Assert.True(refill.RequestedCycle < pinRise && pinRise < refill.ReadyCycle);
        Assert.Equal(startCycle, interrupt.LastInterruptSampleCycle);
        Assert.False(interrupt.HasRecognizedInterrupt(3, pinRise, interruptMask: 0));
        Assert.Equal(refill.ReadyCycle, cpu.State.Cycles);
        Assert.Equal(0x123456FFu, cpu.State.D[6]);
        Assert.True(cpu.State.GetFlag(M68kCpuState.Extend));

        cpu.ExecuteInstruction();

        Assert.True(interrupt.HasRecognizedInterrupt(3, pinRise, interruptMask: 0));
    }

    [Theory]
    [InlineData(0, 0x4EF0)]
    [InlineData(1, 0x4EF0)]
    [InlineData(2, 0x4EF0)]
    [InlineData(0, 0x4EFB)]
    [InlineData(1, 0x4EFB)]
    [InlineData(2, 0x4EFB)]
    public void IndexedJumpSpendsSixClocksBeforeRefillingOnlyTheTarget(int dispatch, ushort opcode)
    {
        const uint target = 0x1020;
        var bus = new WaitedFetchBus(target + 2)
        {
            Words =
            {
                [0x1000] = 0x6002, // Prime the queue at $1004.
                [0x1004] = opcode,
                [0x1006] = 0x1004, // 4(An,D1.W) or 4(PC,D1.W)
                [0x1008] = 0x4E71,
                [target] = 0x4E71,
                [target + 2] = 0x4E71
            }
        };
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.A[0] = 0x1006;
        cpu.State.D[1] = 0x0016;
        cpu.ExecuteInstruction();
        var startCycle = cpu.State.Cycles;
        bus.Fetches.Clear();

        cpu.ExecuteInstruction();

        Assert.Equal(target, cpu.State.ProgramCounter);
        Assert.Equal(new[] { target, target + 2 }, bus.Fetches.Select(fetch => fetch.Address));
        Assert.Equal(startCycle + 6 + bus.M68000BusCycleStartDelay, bus.Fetches[0].RequestedCycle);
        Assert.Equal(bus.Fetches[1].ReadyCycle, cpu.State.Cycles);
        Assert.Equal(bus.Fetches[0].ReadyCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
    }

    private sealed class TraceBatchBoundary : IM68kBusAccessTraceBatchBoundary, IM68kPureCpuTraceBatchBoundary
    {
        internal int BatchedInstructions { get; private set; }

        public bool BeforeInstruction() => true;
        public void AfterInstruction(long previousCycle, long currentCycle) { }

        public bool TryBeginBusAccessTraceBatch(M68kCpuState state, long targetCycle, out long batchTargetCycle)
        {
            batchTargetCycle = targetCycle;
            return true;
        }

        public void AfterBusAccessTraceBatch(long previousCycle, long currentCycle, int instructionCount)
            => BatchedInstructions += instructionCount;

        public bool TryBeginPureCpuTraceBatch(M68kCpuState state, long targetCycle, out long batchTargetCycle)
        {
            batchTargetCycle = targetCycle;
            return false;
        }

        public void AfterPureCpuTraceBatch(long previousCycle, long currentCycle, int instructionCount) { }
    }

    private sealed class WaitedFetchBus(uint finalAddress, bool waitedDataRead = false)
        : IM68kBus, IM68000BusCycleTiming, IM68kFixedPlanRunBus
    {
        internal Dictionary<uint, ushort> Words { get; } = [];
        internal List<(uint Address, long RequestedCycle, long ReadyCycle)> Fetches { get; } = [];
        internal long? OperandRequestedCycle { get; private set; }
        internal long? OperandReadyCycle { get; private set; }
        public int M68000BusCycleStartDelay => 2;
        public bool RequiresExactM68000PipelineFallback => true;

        public bool TryGetFixedPlanRunWindow(uint address, out M68kFixedPlanRunWindow window)
        {
            window = default;
            return false;
        }

        public M68000BusAccessTiming GetM68000BusAccessTiming(
            uint address, M68kOperandSize size, M68kBusAccessKind kind, bool write, long requested, long completed)
            => new(completed, completed + 2);

        public ushort ReadWord(uint address, ref long cycle, M68kBusAccessKind kind)
        {
            if (waitedDataRead && address == finalAddress)
            {
                return ReadWaitedOperand(address, ref cycle, kind);
            }

            Assert.Equal(M68kBusAccessKind.CpuInstructionFetch, kind);
            var requestedCycle = cycle;
            cycle += address == finalAddress ? 20 : 2;
            Fetches.Add((address, requestedCycle, cycle));
            return Words.GetValueOrDefault(address);
        }

        public byte ReadByte(uint address, ref long cycle, M68kBusAccessKind kind)
        {
            Assert.True(waitedDataRead && address == finalAddress);
            return (byte)ReadWaitedOperand(address, ref cycle, kind);
        }

        private ushort ReadWaitedOperand(uint address, ref long cycle, M68kBusAccessKind kind)
        {
            Assert.Equal(M68kBusAccessKind.CpuDataRead, kind);
            OperandRequestedCycle = cycle;
            cycle += 20;
            OperandReadyCycle = cycle;
            return Words[address];
        }

        public uint ReadLong(uint address, ref long cycle, M68kBusAccessKind kind)
            => throw new InvalidOperationException("Unexpected longword read.");

        public void WriteByte(uint address, byte value, ref long cycle, M68kBusAccessKind kind)
            => throw new InvalidOperationException("Unexpected byte write.");

        public void WriteWord(uint address, ushort value, ref long cycle, M68kBusAccessKind kind)
            => throw new InvalidOperationException("Unexpected word write.");

        public void WriteLong(uint address, uint value, ref long cycle, M68kBusAccessKind kind)
            => throw new InvalidOperationException("Unexpected longword write.");

        public void ResetExternalDevices(long cycle) { }
    }
}
