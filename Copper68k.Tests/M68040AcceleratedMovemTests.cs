using System.Buffers.Binary;
using Copper68k.Tests.Synthetic;

namespace Copper68k.Tests;

public sealed class M68040AcceleratedMovemTests
{
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public void MovemUsesContiguousRangeOrTransfersEachLong(bool postincrement, int rangeMode)
    {
        var bus = new MovemBus(rangeMode);
        bus.Initialize(MovemBus.Code, 0x2045, 2);     // MOVEA.L D5,A0
        bus.Initialize(MovemBus.Code + 2, postincrement ? 0x4CD8u : 0x4CD0u, 2);
        bus.Initialize(MovemBus.Code + 4, 0x8101, 2); // MOVEM.L memory,D0/A0/A7
        bus.Initialize(MovemBus.Code + 6, 0x60F8, 2); // BRA.S Code
        using var cpu = M68kJitCore.CreateM68040ForTesting(bus, enableV2: true,
            enableUncachedFastRamTraces: true);
        cpu.Reset(MovemBus.Code, 0x7800);
        cpu.State.D[5] = MovemBus.Source;

        Assert.Equal(300, cpu.ExecuteInstructions(300, 10000, new Boundary()));
        Assert.True(cpu.GetJitStatistics().CompiledInstructions > 0);
        Assert.True(bus.WholeRangeProbes > 0);
        Assert.Equal(MovemBus.Code, cpu.State.ProgramCounter);
        Assert.Equal(0x12345678u, cpu.State.D[0]);
        Assert.Equal(postincrement ? MovemBus.Source + 12 : 0x9ABCDEF0u, cpu.State.A[0]);
        Assert.Equal(0x6800u, cpu.State.A[7]);
        Assert.Equal(300L, cpu.State.Cycles);
        if (rangeMode == 0)
            Assert.True(bus.ScalarReads < bus.WholeRangeProbes * 3);
        else
            Assert.Equal(bus.WholeRangeProbes * 3, bus.ScalarReads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FaultableMovemRangeRejectsTheActualLongword(bool contiguous)
    {
        const uint handler = 0x1000;
        var bus = new FaultMovemBus(contiguous ? 0 : 1);
        bus.Initialize(MovemBus.Code, 0x2045, 2); // MOVEA.L D5,A0
        bus.Initialize(MovemBus.Code + 2, 0x4cd8, 2);
        bus.Initialize(MovemBus.Code + 4, 0x0007, 2); // MOVEM.L (A0)+,D0-D2
        bus.Initialize(MovemBus.Code + 6, 0x60f8, 2);
        bus.Initialize(8, handler, 4);
        bus.Initialize(handler, 0x4e73, 2);
        using var cpu = M68kJitCore.CreateM68040ForTesting(bus, enableV2: true, enableUncachedFastRamTraces: true);
        cpu.Reset(MovemBus.Code, 0x7800);
        cpu.State.D[5] = MovemBus.Source;
        Assert.Equal(300, cpu.ExecuteInstructions(300, 10000, new Boundary()));
        Assert.True(cpu.GetJitStatistics().CompiledInstructions > 0);

        cpu.ResetForBenchmark(MovemBus.Code, 0x7800);
        cpu.State.D[0] = 0;
        cpu.State.D[1] = 0xaaaaaaaa;
        cpu.State.D[2] = 0xbbbbbbbb;
        cpu.State.D[5] = MovemBus.Source;
        var scalarReads = bus.ScalarReads;
        var v2Hits = cpu.Counters.V2TraceHits;
        var fallbacks = cpu.Counters.FallbackInstructions;
        bus.RejectAddress = MovemBus.Source + 4;

        Assert.Equal(2, cpu.ExecuteInstructions(2, 10000, new Boundary()));

        Assert.True(cpu.Counters.V2TraceHits > v2Hits);
        Assert.Equal(fallbacks, cpu.Counters.FallbackInstructions);
        Assert.Equal((MovemBus.Source + 4, 4), Assert.Single(bus.Rejected));
        Assert.Equal(handler, cpu.State.ProgramCounter);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(scalarReads + 1, bus.ScalarReads);
        Assert.Equal(0x12345678u, cpu.State.D[0]);
        Assert.Equal(0xaaaaaaaau, cpu.State.D[1]);
        Assert.Equal(0xbbbbbbbbu, cpu.State.D[2]);
        Assert.Equal(MovemBus.Source, cpu.State.A[0]);
        var frame = cpu.State.A[7];
        Assert.Equal(0x7008u, bus.Peek(frame + 6, 2));
        Assert.Equal(MovemBus.Code + 2, bus.Peek(frame + 2, 4));
        Assert.Equal(MovemBus.Source, bus.Peek(frame + 8, 4));
        Assert.Equal(0x1105u, bus.Peek(frame + 12, 2));
        Assert.Equal(MovemBus.Source + 4, bus.Peek(frame + 20, 4));
        Assert.Equal(1, cpu.ExecuteInstructions(1, 10000, new Boundary())); // RTE
        Assert.Equal(MovemBus.Code + 2, cpu.State.ProgramCounter);
        Assert.Equal(1, cpu.ExecuteInstructions(1, 10000, new Boundary())); // Continue MOVEM.
        Assert.Equal(0x9abcdef0u, cpu.State.D[1]);
        Assert.Equal(0x6800u, cpu.State.D[2]);
        Assert.Equal(MovemBus.Source + 12, cpu.State.A[0]);
    }

    private sealed class Boundary : IM68kBusAccessTraceBatchBoundary
    {
        public bool BeforeInstruction() => true;
        public void AfterInstruction(long previous, long current) { }

        public bool TryBeginBusAccessTraceBatch(M68kCpuState state, long target, out long batchTarget)
        {
            batchTarget = target;
            return true;
        }

        public void AfterBusAccessTraceBatch(long previous, long current, int count) { }
    }

    private class MovemBus : SparseRecordingBus, IM68kCodeReader, IM68kJitBus, IM68kJitFastMemoryBus
    {
        internal const uint Code = 0x00500000;
        internal const uint Source = 0x00600000;
        private readonly int _rangeMode;
        private readonly byte[] _data = new byte[12];

        internal MovemBus(int rangeMode)
        {
            _rangeMode = rangeMode;
            BinaryPrimitives.WriteUInt32BigEndian(_data.AsSpan(0, 4), 0x12345678);
            BinaryPrimitives.WriteUInt32BigEndian(_data.AsSpan(4, 4), 0x9ABCDEF0);
            BinaryPrimitives.WriteUInt32BigEndian(_data.AsSpan(8, 4), 0x6800);
            for (int i = 0; i < _data.Length; i++)
                Initialize(Source + (uint)i, _data[i], 1);
        }

        public int WholeRangeProbes { get; private set; }
        public int ScalarReads { get; private set; }
        public event Action<uint, int>? JitCodeRangeWritten { add { } remove { } }
        public bool IsJitCodeAddress(uint address, int count, M68kBusAccessKind kind)
            => address >= Code && (ulong)address + (uint)count <= Code + 0x100;
        public bool IsJitReadOnlyCodeAddress(uint address, int count, M68kBusAccessKind kind) => false;
        public ushort ReadHostWord(uint address) => (ushort)Peek(address, 2);
        public ushort ReadJitCodeWord(uint address) => ReadHostWord(address);
        public uint GetJitCodePageGeneration(uint address) => 0;
        public bool JitCodeRangeGenerationMatches(uint address, int count, uint first, uint last)
            => first == 0 && last == 0;
        public bool TryCaptureJitCodeSnapshot(uint address, int count, out M68kJitCodeSnapshot snapshot)
        {
            snapshot = default;
            return false;
        }

        public bool TryReadJitZeroWaitMemory(uint address, M68kOperandSize size, out uint value)
        {
            value = 0;
            if (size != M68kOperandSize.Long || address < Source || address > Source + 8)
                return false;
            ScalarReads++;
            value = BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan((int)(address - Source), 4));
            return true;
        }

        public bool TryWriteJitZeroWaitMemory(uint address, uint value, M68kOperandSize size) => false;

        public bool TryGetJitZeroWaitReadMemory(uint address, int count, out byte[] memory, out int offset,
            out M68kJitMemoryKind kind)
        {
            memory = _data;
            offset = _rangeMode == 2 ? 1 : 0;
            kind = M68kJitMemoryKind.FastRam;
            if (address != Source || count != _data.Length)
                return false;
            WholeRangeProbes++;
            return _rangeMode != 1;
        }

        public bool TryGetJitZeroWaitWriteMemory(uint address, int count, out byte[] memory, out int offset,
            out M68kJitMemoryKind kind)
        {
            memory = [];
            offset = 0;
            kind = M68kJitMemoryKind.FastRam;
            return false;
        }

        public void CompleteJitZeroWaitWrite(uint address, int count) { }
    }

    private sealed class FaultMovemBus(int rangeMode) : MovemBus(rangeMode), IM68kPhysicalAddressMap
    {
        public uint? RejectAddress { get; set; }
        public List<(uint Address, int Width)> Rejected { get; } = [];

        public bool IsCpuPhysicalAddressMapped(uint address, int count, M68kBusAccessKind kind)
        {
            if (kind != M68kBusAccessKind.CpuDataRead || RejectAddress is not uint rejected ||
                unchecked(rejected - address) >= (uint)count)
                return true;

            RejectAddress = null;
            Rejected.Add((address, count));
            return false;
        }
    }
}
