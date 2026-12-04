namespace Copper68k.Tests;

public sealed class M68000IndexedMoveTimingTests
{
    public static IEnumerable<object[]> Cases()
    {
        foreach (var dispatch in new[] { 0, 1, 2 })
        foreach (var wait in new[] { 0, 20 })
        foreach (var sourceMode in new[] { 2, 3, 4, 5, 6 })
            yield return new object[] { dispatch, wait, sourceMode };
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void WordMoveCalculatesDestinationIndexAfterTheCompletedSourceRead(int dispatch, int wait, int sourceMode)
    {
        // MC68000UM table 8-2: indexed-to-indexed MOVE.W is 24 clocks (4 reads/1 write).
        // CE000 op_31b0 independently places two index clocks before each extension refill.
        // https://datasheets.chipdb.org/Motorola/68000/MC68000UM.9.pdf#page=118
        // https://github.com/tonioni/WinUAE/blob/master/cpuemu_13.cpp
        // A nominal instruction floor alone loses the destination clocks after a waited read.
        var bus = new IndexedMoveBus(wait, sourceMode);
        using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
        cpu.Reset(0x1000, 0x4000);
        cpu.State.A[3] = sourceMode == 4 ? 0x2002u : 0x2000u;
        cpu.State.A[2] = 0x3000;
        cpu.State.D[5] = 0;
        cpu.State.D[7] = 0;
        cpu.State.StatusRegister = 0x271F;
        cpu.ExecuteInstruction(); // Taken branch primes both instruction words.
        var start = cpu.State.Cycles;
        bus.Transfers.Clear();

        cpu.ExecuteInstruction();

        uint[] expectedAddresses = sourceMode >= 5
            ? [0x1008, 0x2000, 0x100A, 0x3000, 0x100C]
            : [0x2000, 0x1008, 0x3000, 0x100A];
        Assert.Equal(expectedAddresses,
            bus.Transfers.Select(transfer => transfer.Address));
        var sourceIndex = sourceMode >= 5 ? 1 : 0;
        var source = bus.Transfers[sourceIndex];
        var destinationRefill = bus.Transfers[sourceIndex + 1];
        Assert.Equal(source.Ready + 2 + bus.M68000BusCycleStartDelay, destinationRefill.Requested);
        var nominalClocks = sourceMode switch { 2 or 3 => 18, 4 => 20, 5 => 22, _ => 24 };
        Assert.Equal(start + nominalClocks + wait, cpu.State.Cycles);
        Assert.Equal(0x1234, bus.Stored);
        Assert.Equal(sourceMode >= 5 ? 0x100Au : 0x1008u, cpu.State.ProgramCounter);
        Assert.Equal(0x2710, cpu.State.StatusRegister);
        Assert.Equal(sourceMode == 3 ? 0x2002u : 0x2000u, cpu.State.A[3]);
        Assert.Equal(0x3000u, cpu.State.A[2]);
    }

    private sealed class IndexedMoveBus(int wait, int sourceMode) : IM68kBus, IM68000BusCycleTiming
    {
        internal List<(uint Address, long Requested, long Ready)> Transfers { get; } = [];
        internal ushort Stored { get; private set; }
        public int M68000BusCycleStartDelay => 2;
        public bool RequiresExactM68000PipelineFallback => true;
        public M68000BusAccessTiming GetM68000BusAccessTiming(uint address, M68kOperandSize size,
            M68kBusAccessKind kind, bool write, long requested, long completed)
            => new(completed, completed + 2);

        public ushort ReadWord(uint address, ref long cycle, M68kBusAccessKind kind)
        {
            Assert.Equal(address == 0x2000 ? M68kBusAccessKind.CpuDataRead : M68kBusAccessKind.CpuInstructionFetch, kind);
            var requested = cycle;
            cycle += 2 + (address == 0x2000 ? wait : 0);
            Transfers.Add((address, requested, cycle));
            return address switch
            {
                0x1000 => 0x6002,
                0x1004 => (ushort)(0x3583 | (sourceMode << 3)),
                0x1006 => sourceMode >= 5 ? sourceMode == 6 ? (ushort)0x5000 : (ushort)0 : (ushort)0x7000,
                0x1008 => sourceMode >= 5 ? (ushort)0x7000 : (ushort)0x4E71,
                0x2000 => 0x1234,
                _ => 0x4E71
            };
        }

        public void WriteWord(uint address, ushort value, ref long cycle, M68kBusAccessKind kind)
        {
            Assert.Equal(0x3000u, address);
            Assert.Equal(M68kBusAccessKind.CpuDataWrite, kind);
            var requested = cycle;
            cycle += 2;
            Transfers.Add((address, requested, cycle));
            Stored = value;
        }
        public byte ReadByte(uint address, ref long cycle, M68kBusAccessKind kind) => throw new InvalidOperationException();
        public uint ReadLong(uint address, ref long cycle, M68kBusAccessKind kind) => throw new InvalidOperationException();
        public void WriteByte(uint address, byte value, ref long cycle, M68kBusAccessKind kind) => throw new InvalidOperationException();
        public void WriteLong(uint address, uint value, ref long cycle, M68kBusAccessKind kind) => throw new InvalidOperationException();
        public void ResetExternalDevices(long cycle) { }
    }
}
