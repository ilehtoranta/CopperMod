namespace Copper68k.Tests;

public sealed class M68000MoveIplTests
{
    [Theory]
    [InlineData(0, 0x1019, 0, 0)]
    [InlineData(1, 0x1019, 0, 0)]
    [InlineData(2, 0x1019, 0, 0)]
    [InlineData(0, 0x1019, 8, 0)]
    [InlineData(1, 0x1019, 8, 0)]
    [InlineData(2, 0x1019, 8, 0)]
    [InlineData(0, 0x3019, 8, 0)]
    [InlineData(1, 0x3019, 8, 0)]
    [InlineData(2, 0x3019, 8, 0)]
    [InlineData(0, 0x1019, 8, 1)]
    [InlineData(1, 0x1019, 8, 1)]
    [InlineData(2, 0x1019, 8, 1)]
    public void PostincrementMovePollsAtTheLastDeniedOperandSlot(
        int dispatch, ushort opcode, int wait, int pinDelay)
    {
        var bus = new WaitedWriteBus { DataReadWait = wait };
        bus.Words[0x1000] = 0x6002;
        bus.Words[0x1004] = opcode;
        bus.Words[0x1006] = 0x4E71;
        bus.Words[0x1008] = 0x4E71;
        bus.Words[0x2000] = 0x002A;
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.A[1] = 0x2000;
        cpu.State.StatusRegister = 0x2000;
        cpu.ExecuteInstruction();
        var previousReady = bus.Accesses[^1].Cycle;
        bus.Accesses.Clear();

        cpu.ExecuteInstruction();

        Assert.Equal(new uint[] { 0x2000, 0x1008 }, bus.Accesses.Select(access => access.Address));
        Assert.Equal(0x2Au, cpu.State.D[0]);
        Assert.Equal(opcode == 0x1019 ? 0x2001u : 0x2002u, cpu.State.A[1]);
        var expectedSample = wait == 0 ? previousReady : bus.Accesses[0].Cycle - 4;
        var recognition = (IM68000InterruptRecognition)cpu;
        Assert.Equal(expectedSample, recognition.LastInterruptSampleCycle);
        Assert.Equal(pinDelay == 0, recognition.HasRecognizedInterrupt(3, expectedSample + pinDelay, 0));
    }

    [Theory]
    [InlineData(0, 0x2000, 0)]
    [InlineData(0, 0x2000, 2)]
    [InlineData(0, 0x2002, 2)]
    [InlineData(1, 0x2000, 2)]
    [InlineData(1, 0x2002, 2)]
    [InlineData(2, 0x2000, 2)]
    [InlineData(2, 0x2002, 2)]
    public void LongPostincrementWriteWaitDelaysTheNextDbraIteration(int dispatch, uint waitedAddress, int wait)
    {
        var bus = new WaitedWriteBus
        {
            WaitedAddress = waitedAddress,
            WriteWait = wait,
            PublishInstructionFetchEarly = true
        };
        bus.Words[0x1000] = 0x6002;
        bus.Words[0x1004] = 0x20C2; // MOVE.L D2,(A0)+
        bus.Words[0x1006] = 0x51C8; // DBRA D0,$1004
        bus.Words[0x1008] = 0xFFFC;
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.A[0] = 0x1FFC;
        cpu.State.D[0] = 2;
        cpu.ExecuteInstruction();
        cpu.ExecuteInstruction();
        cpu.ExecuteInstruction();
        bus.Accesses.Clear();

        cpu.ExecuteInstruction();
        cpu.ExecuteInstruction();
        cpu.ExecuteInstruction();

        var highWordWait = waitedAddress == 0x2000 ? wait : 0;
        var firstWriteReadyWithoutWait = bus.Accesses[0].Cycle - highWordWait;
        var timings = bus.Accesses.Select(access => (access.Address, access.Cycle - firstWriteReadyWithoutWait));
        Assert.Equal(new (uint Address, long Cycle)[]
        {
            (0x2000, highWordWait),
            (0x2002, 4 + wait),
            (0x1008, 6 + wait),
            (0x1004, 12 + wait),
            (0x1006, 16 + wait),
            (0x2004, 22 + wait),
            (0x2006, 26 + wait),
            (0x1008, 28 + wait)
        }, timings);
    }

    [Theory]
    [InlineData(0, 0x2080)]
    [InlineData(1, 0x2080)]
    [InlineData(2, 0x2080)]
    [InlineData(0, 0x20C0)]
    [InlineData(1, 0x20C0)]
    [InlineData(2, 0x20C0)]
    public void SamplesBeforeTheLongwordWriteWaits(int dispatch, ushort opcode)
    {
        var bus = new WaitedWriteBus();
        bus.Words[0x1000] = 0x6002;
        bus.Words[0x1004] = opcode;
        bus.Words[0x1006] = 0x4E71;
        bus.Words[0x1008] = 0x60FE;
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.A[0] = 0x2000;
        cpu.State.D[0] = 0x1234ABCD;
        cpu.State.StatusRegister = 0x2000;
        cpu.ExecuteInstruction();
        var ready = bus.Accesses[^1].Cycle;
        bus.Accesses.Clear();

        cpu.ExecuteInstruction();

        Assert.Equal(new uint[] { 0x2000, 0x2002, 0x1008 }, bus.Accesses.Select(a => a.Address));
        Assert.Equal((ushort)0x1234, bus.Words[0x2000]);
        Assert.Equal((ushort)0xABCD, bus.Words[0x2002]);
        Assert.Equal(opcode == 0x20C0 ? 0x2004u : 0x2000u, cpu.State.A[0]);
        var recognition = (IM68000InterruptRecognition)cpu;
        Assert.Equal(ready, recognition.LastInterruptSampleCycle);
        Assert.False(recognition.HasRecognizedInterrupt(6, bus.Accesses[0].Cycle, 0));
    }

    [Theory]
    [InlineData(0, 0x10FC)]
    [InlineData(1, 0x10FC)]
    [InlineData(2, 0x10FC)]
    [InlineData(0, 0x30FC)]
    [InlineData(1, 0x30FC)]
    [InlineData(2, 0x30FC)]
    public void SamplesBeforeOperandRefillAndWaitedWrite(int dispatch, ushort opcode)
    {
        var bus = new WaitedWriteBus();
        bus.Words[0x1000] = 0x6002; // Taken branch fills the target instruction queue.
        bus.Words[0x1004] = opcode;
        bus.Words[0x1006] = 0x0012;
        bus.Words[0x1008] = 0x4E71;
        bus.Words[0x100A] = 0x60FE;
        var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.A[0] = 0x2000;
        cpu.State.StatusRegister = 0x2000;
        cpu.ExecuteInstruction();
        var previousReady = bus.Accesses[^1].Cycle;
        bus.Accesses.Clear();

        cpu.ExecuteInstruction();

        Assert.Equal(new uint[] { 0x1008, 0x2000, 0x100A }, bus.Accesses.Select(a => a.Address));
        Assert.Equal((ushort)0x12, bus.WrittenValue);
        Assert.Equal(opcode == 0x10FC ? 0x2001u : 0x2002u, cpu.State.A[0]);
        Assert.Equal(0x1008u, cpu.State.ProgramCounter);
        var recognition = (IM68000InterruptRecognition)cpu;
        Assert.Equal(previousReady, recognition.LastInterruptSampleCycle);
        Assert.False(recognition.HasRecognizedInterrupt(6, bus.Accesses[0].Cycle, 0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void RecognizesPinChangeTwoClocksBeforeImmediateOperandSample(int dispatch)
    {
        var bus = new WaitedWriteBus();
        bus.Words[0x1000] = 0x6002;
        bus.Words[0x1004] = 0x30FC;
        bus.Words[0x1006] = 0x0012;
        bus.Words[0x1008] = 0x51C8;
        bus.Words[0x100A] = 0xFFFA;
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.A[0] = 0x2000;
        cpu.State.StatusRegister = 0x2000;
        cpu.ExecuteInstruction();
        var operandReady = bus.Accesses[^1].Cycle;

        cpu.ExecuteInstruction();

        var recognition = (IM68000InterruptRecognition)cpu;
        Assert.Equal(operandReady, recognition.LastInterruptSampleCycle);
        Assert.Equal(0x1008u, cpu.State.ProgramCounter);
        var pipeline = (IM68000PipelineStateTransfer)cpu;
        pipeline.ImportM68000PipelineState(pipeline.ExportM68000PipelineState());
        Assert.True(recognition.HasRecognizedInterrupt(3, operandReady - 2, 0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void MoveLongFromPredecrementWaitsBeforeReadingAndPollsBetweenWords(int dispatch)
    {
        var bus = new WaitedWriteBus();
        bus.Words[0x1000] = 0x6002;
        bus.Words[0x1004] = 0x2020; // MOVE.L -(A0),D0
        bus.Words[0x1006] = 0x4E71;
        bus.Words[0x1008] = 0x4E71;
        bus.Words[0x2000] = 0x1234;
        bus.Words[0x2002] = 0xABCD;
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.A[0] = 0x2004;
        cpu.ExecuteInstruction();
        var startCycle = cpu.State.Cycles;
        bus.Accesses.Clear();

        cpu.ExecuteInstruction();

        Assert.Equal(new uint[] { 0x2000, 0x2002, 0x1008 }, bus.Accesses.Select(a => a.Address));
        Assert.Equal(startCycle + 6, bus.Accesses[0].Cycle);
        Assert.Equal(bus.Accesses[0].Cycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
        Assert.Equal(0x1234ABCDu, cpu.State.D[0]);
        Assert.Equal(0x2000u, cpu.State.A[0]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ImmediateWordToDisplacementSamplesAfterOpcodePrefetchBeforeWrite(int dispatch)
    {
        var bus = new WaitedWriteBus();
        bus.Words[0x1000] = 0x6002;
        bus.Words[0x1004] = 0x317C; // MOVE.W #$C060,($9A,A0)
        bus.Words[0x1006] = 0xC060;
        bus.Words[0x1008] = 0x009A;
        bus.Words[0x100A] = 0x317C; // MOVE.W #$8040,($9C,A0)
        bus.Words[0x100C] = 0x8040;
        bus.Words[0x100E] = 0x009C;
        bus.Words[0x1010] = 0x4E71;
        bus.Words[0x1012] = 0x60FE;
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.A[0] = 0x2000;
        cpu.State.StatusRegister = 0x2000;
        cpu.ExecuteInstruction();
        bus.Accesses.Clear();

        cpu.ExecuteInstruction();

        Assert.Equal(new uint[] { 0x1008, 0x100A, 0x209A, 0x100C }, bus.Accesses.Select(a => a.Address));
        Assert.Equal((ushort)0xC060, bus.Words[0x209A]);
        var recognition = (IM68000InterruptRecognition)cpu;
        var pinChange = bus.Accesses[2].Cycle;
        Assert.Equal(bus.Accesses[1].Cycle, recognition.LastInterruptSampleCycle);
        Assert.False(recognition.HasRecognizedInterrupt(3, pinChange, 0));

        cpu.ExecuteInstruction();

        Assert.Equal((ushort)0x8040, bus.Words[0x209C]);
        Assert.True(recognition.HasRecognizedInterrupt(3, pinChange, 0));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public void AbsoluteLongWriteFromRegisterOrImmediateAcceptsIplAtTheSetupBoundary(int dispatch, bool immediate)
    {
        var bus = new WaitedWriteBus { WriteWait = 0 };
        ushort[] program = immediate
            ? [0x23FC, 0x1234, 0xABCD, 0, 0x2000, 0x4E71, 0x4E71]
            : [0x23C0, 0, 0x2000, 0x4E71, 0x4E71];
        bus.Words[0x1000] = 0x6002;
        for (var index = 0; index < program.Length; index++)
            bus.Words[0x1004 + (uint)index * 2] = program[index];

        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.D[0] = 0x1234ABCD;
        cpu.State.StatusRegister = 0x2000;
        cpu.ExecuteInstruction();
        bus.Accesses.Clear();

        cpu.ExecuteInstruction();

        var highWrite = Assert.Single(bus.Accesses, access => access.Address == 0x2000);
        var lowWrite = Assert.Single(bus.Accesses, access => access.Address == 0x2002);
        Assert.Equal(4, lowWrite.Cycle - highWrite.Cycle);
        var recognition = (IM68000InterruptRecognition)cpu;
        Assert.Equal(lowWrite.Cycle, recognition.LastInterruptSampleCycle);

        var transfer = (IM68000PipelineStateTransfer)cpu;
        var pipeline = transfer.ExportM68000PipelineState();
        Assert.True(recognition.HasRecognizedInterrupt(3, highWrite.Cycle, 0));
        transfer.ImportM68000PipelineState(pipeline);
        Assert.False(recognition.HasRecognizedInterrupt(3, lowWrite.Cycle, 0));
    }

    [Fact]
    public void M68010IndirectLongToAbsoluteLongPollsAfterLowWriteBeforeBothRefills()
    {
        var bus = new WaitedWriteBus { WriteWait = 0 };
        bus.Words[0x1000] = 0x6002;
        bus.Words[0x1004] = 0x23D0; // MOVE.L (A0),$2000.L
        bus.Words[0x1006] = 0x0000;
        bus.Words[0x1008] = 0x2000;
        bus.Words[0x100A] = 0x4E71;
        bus.Words[0x100C] = 0x4E71;
        bus.Words[0x2400] = 0x1234;
        bus.Words[0x2402] = 0xABCD;
        using var cpu = new M68010Interpreter(bus);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.A[0] = 0x2400;
        cpu.State.StatusRegister = 0x2000;
        cpu.ExecuteInstruction();
        bus.Accesses.Clear();

        cpu.ExecuteInstruction();

        Assert.Equal(new uint[] { 0x2400, 0x2402, 0x1008, 0x2000, 0x2002, 0x100A, 0x100C },
            bus.Accesses.Select(access => access.Address));
        var recognition = (IM68000InterruptRecognition)cpu;
        var lowWrite = bus.Accesses[4];
        Assert.Equal(lowWrite.Cycle, recognition.LastInterruptSampleCycle);
        Assert.True(recognition.HasRecognizedInterrupt(3, lowWrite.Cycle, 0));
    }

    [Theory]
    [InlineData(0x20BC, false)] // MOVE.L #imm,(A0)
    [InlineData(0x20FC, true)]  // MOVE.L #imm,(A0)+
    public void M68010ImmediateLongToIndirectRefillsAfterBothDestinationWrites(
        ushort opcode, bool postincrement)
    {
        var bus = new WaitedWriteBus { WriteWait = 0 };
        bus.Words[0x1000] = 0x6002;
        bus.Words[0x1004] = opcode;
        bus.Words[0x1006] = 0x1234;
        bus.Words[0x1008] = 0xABCD;
        bus.Words[0x100A] = 0x4E71;
        bus.Words[0x100C] = 0x4E71;
        using var cpu = new M68010Interpreter(bus);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.A[0] = 0x2000;
        cpu.State.StatusRegister = M68kCpuState.Supervisor;
        cpu.ExecuteInstruction();
        bus.Accesses.Clear();

        cpu.ExecuteInstruction();

        Assert.Equal(new uint[] { 0x1008, 0x100A, 0x2000, 0x2002, 0x100C },
            bus.Accesses.Select(access => access.Address));
        Assert.Equal((ushort)0x1234, bus.Words[0x2000]);
        Assert.Equal((ushort)0xABCD, bus.Words[0x2002]);
        Assert.Equal(postincrement ? 0x2004u : 0x2000u, cpu.State.A[0]);
    }

    [Theory]
    [InlineData(0, 0x156B)]
    [InlineData(1, 0x156B)]
    [InlineData(2, 0x156B)]
    [InlineData(0, 0x356B)]
    [InlineData(1, 0x356B)]
    [InlineData(2, 0x356B)]
    [InlineData(0, 0x1540)]
    [InlineData(1, 0x3540)]
    [InlineData(1, 0x157C)]
    public void ShortMoveToDisplacementSamplesBeforeTheWaitedWrite(int dispatch, ushort opcode)
    {
        var byteMove = (opcode >> 12) == 1;
        var registerSource = (opcode & 0x3F) == 0;
        var immediateSource = (opcode & 0x3F) == 0x3C;
        var displacement = byteMove ? (ushort)5 : (ushort)4;
        var destination = 0x2000u + displacement;
        var successor = registerSource ? 0x1008u : 0x100Au;
        var bus = new WaitedWriteBus { WaitedAddress = destination };
        bus.Words[0x1000] = 0x6002; // Taken branch fills the opcode queue.
        bus.Words[0x1004] = opcode;
        bus.Words[0x1006] = registerSource ? displacement : immediateSource ? (ushort)0x55 : (ushort)2;
        if (!registerSource)
            bus.Words[0x1008] = displacement;
        bus.Words[successor] = 0x4E71;
        bus.Words[successor + 2] = 0x4E71;
        bus.Words[successor + 4] = 0x4E71;
        bus.Words[0x2102] = 0x0055;
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.A[2] = 0x2000;
        cpu.State.A[3] = 0x2100;
        cpu.State.D[0] = 0x55;
        cpu.State.StatusRegister = M68kCpuState.Supervisor;
        cpu.ExecuteInstruction();
        bus.Accesses.Clear();

        cpu.ExecuteInstruction();

        var fetch = Assert.Single(bus.Accesses, access => access.Address == successor);
        var write = Assert.Single(bus.Accesses, access => access.Address == destination);
        var pinChange = fetch.Cycle + 1;
        Assert.True(pinChange < write.Cycle);
        Assert.Equal((ushort)0x55, bus.Words[destination]);
        var recognition = (IM68000InterruptRecognition)cpu;
        Assert.Equal(fetch.Cycle, recognition.LastInterruptSampleCycle);
        Assert.False(recognition.HasRecognizedInterrupt(1, pinChange, 0));

        cpu.ExecuteInstruction();

        Assert.True(recognition.HasRecognizedInterrupt(1, pinChange, 0));
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(0, 2, 0)]
    [InlineData(0, 20, 0)]
    [InlineData(1, 20, 0)]
    [InlineData(2, 20, 0)]
    [InlineData(1, 20, 2)]
    public void IndexedLongToIndirectSamplesIplDuringWaitedLowWrite(
        int dispatch, int writeWait, int pinDelay)
    {
        const uint destination = 0x2000;
        var bus = new WaitedWriteBus { WaitedAddress = destination + 2, WriteWait = writeWait };
        bus.Words[0x1000] = 0x6002; // Taken branch fills the opcode queue.
        bus.Words[0x1004] = 0x2CB0; // MOVE.L (A0,D1.L),(A6)
        bus.Words[0x1006] = 0x1800;
        bus.Words[0x1008] = 0x4E71;
        bus.Words[0x100A] = 0x4E71;
        bus.Words[0x2104] = 0x017D;
        bus.Words[0x2106] = 0xBC16;
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x3000);
        cpu.State.A[0] = 0x2100;
        cpu.State.D[1] = 4;
        cpu.State.A[6] = destination;
        cpu.State.StatusRegister = M68kCpuState.Supervisor;
        cpu.ExecuteInstruction();
        bus.Accesses.Clear();

        cpu.ExecuteInstruction();

        var highWrite = Assert.Single(bus.Accesses, access => access.Address == destination);
        var lowWrite = Assert.Single(bus.Accesses, access => access.Address == destination + 2);
        var refill = Assert.Single(bus.Accesses, access => access.Address == 0x100A);
        Assert.Equal((ushort)0x017D, bus.Words[destination]);
        Assert.Equal((ushort)0xBC16, bus.Words[destination + 2]);
        Assert.Equal(highWrite.Cycle + 4 + writeWait, lowWrite.Cycle);
        Assert.True(lowWrite.Cycle < refill.Cycle);
        var sample = writeWait == 0 ? highWrite.Cycle : lowWrite.Cycle - 4;
        var recognition = (IM68000InterruptRecognition)cpu;
        Assert.Equal(sample, recognition.LastInterruptSampleCycle);
        Assert.Equal(pinDelay == 0, recognition.HasRecognizedInterrupt(3, sample + pinDelay, 0));
    }

    private sealed class WaitedWriteBus : IM68kBus, IM68000BusCycleTiming
    {
        internal Dictionary<uint, ushort> Words { get; } = [];
        internal List<(uint Address, long Cycle)> Accesses { get; } = [];
        internal uint? WaitedAddress { get; init; }
        internal int WriteWait { get; init; } = 12;
        internal int DataReadWait { get; init; }
        internal bool PublishInstructionFetchEarly { get; init; }
        internal ushort WrittenValue { get; private set; }
        public int M68000BusCycleStartDelay => 2;
        public bool RequiresExactM68000PipelineFallback => true;

        public M68000BusAccessTiming GetM68000BusAccessTiming(
            uint address, M68kOperandSize size, M68kBusAccessKind kind, bool write, long requested, long completed)
            => new(completed, completed + (PublishesEarly(kind) ? 4 : 2));

        private bool PublishesEarly(M68kBusAccessKind kind)
            => PublishInstructionFetchEarly && kind == M68kBusAccessKind.CpuInstructionFetch;

        public ushort ReadWord(uint address, ref long cycle, M68kBusAccessKind kind)
        {
            if (!PublishesEarly(kind))
                cycle += 2;
            if (kind == M68kBusAccessKind.CpuDataRead)
                cycle += DataReadWait;
            Accesses.Add((address, cycle));
            return Words.GetValueOrDefault(address);
        }

        public byte ReadByte(uint address, ref long cycle, M68kBusAccessKind kind)
            => (byte)ReadWord(address, ref cycle, kind);

        public uint ReadLong(uint address, ref long cycle, M68kBusAccessKind kind)
            => ((uint)ReadWord(address, ref cycle, kind) << 16) | ReadWord(address + 2, ref cycle, kind);

        public void WriteByte(uint address, byte value, ref long cycle, M68kBusAccessKind kind)
            => WriteWord(address, value, ref cycle, kind);

        public void WriteWord(uint address, ushort value, ref long cycle, M68kBusAccessKind kind)
        {
            cycle += 2;
            if (WaitedAddress is null || address == WaitedAddress)
                cycle += WriteWait;
            Accesses.Add((address, cycle));
            WrittenValue = value;
            Words[address] = value;
        }

        public void WriteLong(uint address, uint value, ref long cycle, M68kBusAccessKind kind)
        {
            WriteWord(address, (ushort)(value >> 16), ref cycle, kind);
            cycle += 2;
            WriteWord(address + 2, (ushort)value, ref cycle, kind);
        }

        public void ResetExternalDevices(long cycle) { }
    }
}
