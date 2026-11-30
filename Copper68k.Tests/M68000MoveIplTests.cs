namespace Copper68k.Tests;

public sealed class M68000MoveIplTests
{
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

    private sealed class WaitedWriteBus : IM68kBus, IM68000BusCycleTiming
    {
        internal Dictionary<uint, ushort> Words { get; } = [];
        internal List<(uint Address, long Cycle)> Accesses { get; } = [];
        internal ushort WrittenValue { get; private set; }
        public int M68000BusCycleStartDelay => 2;
        public bool RequiresExactM68000PipelineFallback => true;

        public M68000BusAccessTiming GetM68000BusAccessTiming(
            uint address, M68kOperandSize size, M68kBusAccessKind kind, bool write, long requested, long completed)
            => new(completed, completed + 2);

        public ushort ReadWord(uint address, ref long cycle, M68kBusAccessKind kind)
        {
            cycle += 2;
            Accesses.Add((address, cycle));
            return Words.GetValueOrDefault(address);
        }

        public byte ReadByte(uint address, ref long cycle, M68kBusAccessKind kind)
            => throw new InvalidOperationException("Unexpected byte read.");

        public uint ReadLong(uint address, ref long cycle, M68kBusAccessKind kind)
            => ((uint)ReadWord(address, ref cycle, kind) << 16) | ReadWord(address + 2, ref cycle, kind);

        public void WriteByte(uint address, byte value, ref long cycle, M68kBusAccessKind kind)
            => WriteWord(address, value, ref cycle, kind);

        public void WriteWord(uint address, ushort value, ref long cycle, M68kBusAccessKind kind)
        {
            cycle += 14;
            Accesses.Add((address, cycle));
            WrittenValue = value;
            Words[address] = value;
        }

        public void WriteLong(uint address, uint value, ref long cycle, M68kBusAccessKind kind)
        {
            WriteWord(address, (ushort)(value >> 16), ref cycle, kind);
            WriteWord(address + 2, (ushort)value, ref cycle, kind);
        }

        public void ResetExternalDevices(long cycle) { }
    }
}
