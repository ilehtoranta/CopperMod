namespace Copper68k.Tests;

public sealed class M68000MovemStorePrefetchTests
{
    public static TheoryData<int, ushort, int> Cases => new()
    {
        { 0, 0x0000, 0 }, { 1, 0x0000, 0 }, { 2, 0x0000, 0 },
        { 0, 0x0001, 0 }, { 1, 0x0001, 0 }, { 2, 0x0001, 0 },
        { 0, 0x007F, 0 }, { 1, 0x007F, 0 }, { 2, 0x007F, 0 },
        { 0, 0x0001, 12 }, { 1, 0x0001, 12 }, { 2, 0x0001, 12 },
        { 0, 0x007F, 12 }, { 1, 0x007F, 12 }, { 2, 0x007F, 12 }
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void IndirectLongStoreFinishesItsFinalPrefetchAfterWaitedWrites(
        int dispatch, ushort mask, int wait)
    {
        // Jorge Cwik, Instruction prefetch on the Motorola 68000, MOVEM:
        // extension prefetches, register stores, then the final prefetch.
        // https://pasti.fxatari.com/68kdocs/68kPrefetch.html
        // A late DTACK cannot turn that final transfer into an optional fetch.
        var bus = new WaitedWriteBus(wait);
        bus.Words[0x1000] = 0x6002; // Prime IR/IRC through a taken branch.
        bus.Words[0x1002] = 0x4E71;
        bus.Words[0x1004] = 0x48D0; // MOVEM.L D0-D6,(A0)
        bus.Words[0x1006] = mask;
        bus.Words[0x1008] = 0x4CE9; // MOVEM.L $1C(A1),D0-D6
        bus.Words[0x100A] = 0x007F;
        bus.Words[0x100C] = 0x001C;
        bus.Words[0x100E] = 0x4E71;
        bus.Words[0x1010] = 0x4E71;
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x6000);
        cpu.State.A[0] = 0x2000;
        cpu.State.A[1] = 0x3000;
        cpu.State.StatusRegister = 0x271F;
        for (var i = 0; i < 7; i++) cpu.State.D[i] = 0x12340000u + (uint)i;
        cpu.ExecuteInstruction();
        bus.Accesses.Clear();

        cpu.ExecuteInstruction();

        Assert.Equal(0x1008u, cpu.State.ProgramCounter);
        Assert.Equal(0x271F, cpu.State.StatusRegister);
        var final = Assert.Single(bus.Accesses.Where(a => a.Address == 0x100A));
        Assert.Equal(M68kBusAccessKind.CpuInstructionFetch, final.Kind);
        Assert.Equal(bus.Accesses[^1], final);
        Assert.All(bus.Accesses.Where(a => a.Write), a => Assert.True(a.Cycle < final.Cycle));
        var pipeline = ((IM68000PipelineStateTransfer)cpu).ExportM68000PipelineState();
        Assert.Equal(2, pipeline.PrefetchCount);

        bus.Accesses.Clear();
        cpu.ExecuteInstruction();
        var firstOperand = bus.Accesses.FindIndex(a => a.Kind == M68kBusAccessKind.CpuDataRead);
        var ignoredRead = bus.Accesses.FindLastIndex(a => a.Address == 0x3038);
        var successorExtension = bus.Accesses.FindIndex(a => a.Address == 0x1010);
        Assert.True(firstOperand >= 0);
        Assert.True(ignoredRead > firstOperand);
        Assert.True(successorExtension > ignoredRead);
    }

    private sealed class WaitedWriteBus(int wait) : IM68kBus, IM68000BusCycleTiming
    {
        internal Dictionary<uint, ushort> Words { get; } = [];
        internal List<(uint Address, long Cycle, M68kBusAccessKind Kind, bool Write)> Accesses { get; } = [];
        public int M68000BusCycleStartDelay => 2;
        public bool RequiresExactM68000PipelineFallback => true;
        public M68000BusAccessTiming GetM68000BusAccessTiming(uint a, M68kOperandSize s,
            M68kBusAccessKind k, bool w, long requested, long completed) => new(completed, completed + 2);
        public ushort ReadWord(uint a, ref long c, M68kBusAccessKind k)
        { c += 2; Accesses.Add((a, c, k, false)); return Words.GetValueOrDefault(a); }
        public uint ReadLong(uint a, ref long c, M68kBusAccessKind k)
            => ((uint)ReadWord(a, ref c, k) << 16) | ReadWord(a + 2, ref c, k);
        public void WriteWord(uint a, ushort v, ref long c, M68kBusAccessKind k)
        { c += wait + 2; Accesses.Add((a, c, k, true)); Words[a] = v; }
        public void WriteLong(uint a, uint v, ref long c, M68kBusAccessKind k)
        { WriteWord(a, (ushort)(v >> 16), ref c, k); WriteWord(a + 2, (ushort)v, ref c, k); }
        public byte ReadByte(uint a, ref long c, M68kBusAccessKind k) => throw new InvalidOperationException();
        public void WriteByte(uint a, byte v, ref long c, M68kBusAccessKind k) => throw new InvalidOperationException();
        public void ResetExternalDevices(long cycle) { }
    }
}
