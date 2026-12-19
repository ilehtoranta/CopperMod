using System.Buffers.Binary;
using Amiga;
using CopperMod.Amiga.CopperStart.Exec;
using CopperMod.Amiga.CopperStart.Graphics;
using CopperMod.Amiga.CopperStart.Graphics.Portable;
using ExecApi = global::Amiga.Exec;
using PortableExec = global::CopperStart.Exec;

namespace CopperMod.Amiga.Tests;

public sealed class NativeGraphicsUCopperListExecAbiTests
{
    private const uint NextBlock = HeapAddress + 0x400, NextStorage = HeapAddress + 0x500;
    private const uint CopListBytes = 54;
    private const uint InstructionBytes = 6;
    private const uint HeapAddress = 0x00D0_0000;
    private const int HeapSize = 0x1000;
    private const uint MockCopList = HeapAddress + 0x100;
    private const uint MockInstructions = HeapAddress + 0x200;
    private const uint OwnerMemoryAddress = 0x00D2_0000;
    private const int OwnerMemorySize = 0x100;
    private const uint UserList = OwnerMemoryAddress + 0x40;
    private const uint AllocationFlags = (uint)(ExecApi.MemoryFlags.Clear);
    private static readonly Lazy<NativeImage> Image = new(() =>
    {
        var code = NativeGraphicsRasterBodies.BuildCode(out var entries, out var fallback);
        return new NativeImage(code, entries, fallback);
    });
    private static readonly Lazy<NativeGraphicsLibraryHunkImage> Hunk = new(() =>
        NativeGraphicsLibraryHunkBuilder.Build(Image.Value.Code, Image.Value.Entries, Image.Value.Fallback));

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void LastCompleteAllocationRetainsLogicalPointers(bool relocated, bool lastHeader)
    {
        using var f = new Fixture(relocated);
        uint header = lastHeader ? 0xFFFF_FFCA : MockCopList;
        uint instructions = lastHeader ? MockInstructions : 0xFFFF_FFFA;
        const uint physical = 0x00FF_FFC8;
        f.Bus.MapWritableMemory(physical, Enumerable.Repeat((byte)0xA5, 56).ToArray());
        f.Header = header;
        f.Storage = instructions;
        AssertReturn(f.Invoke(GraphicsLvo.UCopperListInit, UserList), header, false);
        AssertOwner(f.CaptureMemory(), header);
        Assert.Equal(ExpectedCopList(instructions), Enumerable.Range(0, (int)CopListBytes)
            .Select(i => f.Bus.ReadByte((header & 0x00FF_FFFF) + (uint)i)));
        AssertReturn(f.Invoke(GraphicsLvo.CMove, UserList, 0x180, 0x456), null, false);
        uint address = instructions & 0x00FF_FFFF;
        Assert.Equal((ushort)0, f.Bus.ReadWord(address));
        Assert.Equal(0x01800456u, f.Bus.ReadLong(address + 2));
        Assert.Equal((ushort)0xA5A5, f.Bus.ReadWord(physical));
        AssertReturn(f.Invoke(GraphicsLvo.FreeCopList, header), null, false);
        Assert.Equal(new[] { (instructions, InstructionBytes), (header, CopListBytes) }, f.Frees);
    }

    public static IEnumerable<object[]> Capacities()
    {
        foreach (bool relocated in new[] { false, true })
        foreach (int capacity in new[] { 1, 2, 3, 16, 17, 32 })
        foreach (int fail in new[] { 0, 1, 2 })
            yield return new object[] { relocated, capacity, fail };
    }

    [Theory, MemberData(nameof(Capacities))]
    public void ConstructorPublishesOnlyAfterBothAllocations(bool relocated, int capacity, int fail)
    {
        using var f = new Fixture(relocated) { FailAllocationNumber = fail };
        uint bytes = (uint)capacity * InstructionBytes;
        var before = f.CaptureMemory();
        var result = f.Invoke(GraphicsLvo.UCopperListInit, UserList, (uint)capacity);
        AssertReturn(result, fail == 0 ? MockCopList : 0, false);
        Assert.Equal(fail == 1 ? 1 : 2, f.Allocations.Count);
        Assert.Equal((fail == 1 ? 0u : MockCopList, CopListBytes, AllocationFlags), f.Allocations[0]);
        AssertMemoryEqual(before, f.MemoryAtAllocations[0]);
        if (fail != 1)
        {
            Assert.Equal((fail == 2 ? 0u : MockInstructions, bytes, 0u), f.Allocations[1]);
            AssertMemoryEqual(WithHeapBytes(before, MockCopList, new byte[CopListBytes]), f.MemoryAtAllocations[1]);
        }
        if (fail != 0)
        {
            AssertOwner(f.CaptureMemory(), 0);
            Assert.Equal(fail == 2 ? new[] { (MockCopList, CopListBytes) } : Array.Empty<(uint, uint)>(), f.Frees);
            return;
        }

        // Only the header is cleared. AllocMem supplies uninitialized instruction bytes.
        var published = WithOwnerLinks(WithHeapBytes(before, MockCopList,
            ExpectedCopList(MockInstructions, (ushort)capacity)), MockCopList);
        AssertMemoryEqual(published, f.CaptureMemory());
        Assert.Empty(f.Frees);
        AssertReturn(f.Invoke(GraphicsLvo.FreeCopList, MockCopList), null, false);
        Assert.Equal(new[] { (MockInstructions, bytes), (MockCopList, CopListBytes) }, f.Frees);
        AssertSnapshots(new[] { published, published }, f.MemoryAtFrees);
        AssertMemoryEqual(published, f.CaptureMemory());
    }

    public static IEnumerable<object[]> BlockCases()
    {
        foreach (bool relocated in new[] { false, true })
        foreach (bool wait in new[] { false, true })
        foreach (int capacity in new[] { 1, 2, 16 })
        foreach (int fail in new[] { 0, 3, 4 })
            yield return new object[] { relocated, wait, capacity, fail };
    }

    [Theory, MemberData(nameof(BlockCases))]
    public void BumpMovesLastInstructionOrRollsBackCount(bool relocated, bool wait, int capacity, int fail)
    {
        using var f = new Fixture(relocated) { FailAllocationNumber = fail };
        var bus = f.Bus;
        AssertReturn(f.Invoke(GraphicsLvo.UCopperListInit, UserList, (uint)capacity), MockCopList, false);
        uint last = MockInstructions + (uint)(capacity - 1) * InstructionBytes;
        for (int i = 0; i < capacity; i++)
        {
            uint slot = MockInstructions + (uint)i * InstructionBytes;
            Assert.Equal(slot, bus.ReadLong(MockCopList + 16));
            AssertReturn(f.Invoke(wait ? GraphicsLvo.CWait : GraphicsLvo.CMove,
                UserList, 0xCAFE0180, 0xBEEF0123), null, false);
            Assert.Equal((ushort)(wait ? 1 : 0), bus.ReadWord(slot));
            Assert.Equal(0x01800123u, bus.ReadLong(slot + 2));
            Assert.Equal((ushort)i, bus.ReadWord(MockCopList + 28));
            AssertReturn(f.Invoke(GraphicsLvo.CBump, UserList), null, false);
        }
        Assert.Equal(MockCopList, bus.ReadLong(UserList + 4));
        Assert.Equal((fail == 3 ? 0u : NextBlock, CopListBytes, 1u), f.Allocations[2]);
        if (fail != 3) Assert.Equal((fail == 4 ? 0u : NextStorage, 96u, 1u), f.Allocations[3]);
        if (fail != 0)
        {
            Assert.Equal(MockCopList, bus.ReadLong(UserList + 8));
            Assert.Equal(0u, bus.ReadLong(MockCopList));
            Assert.Equal((ushort)(capacity - 1), bus.ReadWord(MockCopList + 28));
            Assert.Equal(last + InstructionBytes, bus.ReadLong(MockCopList + 16));
            Assert.Equal(0x01800123u, bus.ReadLong(last + 2));
            Assert.Equal(fail == 4 ? new[] { (NextBlock, CopListBytes) } : Array.Empty<(uint, uint)>(), f.Frees);
            return;
        }
        Assert.Equal(NextBlock, bus.ReadLong(UserList + 8));
        Assert.Equal(NextBlock, bus.ReadLong(MockCopList));
        Assert.Equal((ushort)2, bus.ReadWord(last));
        Assert.Equal(NextBlock, bus.ReadLong(last + 2));
        Assert.Equal(NextStorage, bus.ReadLong(NextBlock + 12));
        Assert.Equal(NextStorage + 6, bus.ReadLong(NextBlock + 16));
        Assert.Equal(0x00010010u, bus.ReadLong(NextBlock + 28));
        Assert.Equal((ushort)(wait ? 1 : 0), bus.ReadWord(NextStorage));
        Assert.Equal(0x01800123u, bus.ReadLong(NextStorage + 2));
        Assert.Equal((byte)0xA5, bus.ReadByte(NextStorage + 6));
        AssertReturn(f.Invoke(GraphicsLvo.FreeCopList, MockCopList), null, false);
        Assert.Equal(new[] { (MockInstructions, (uint)capacity * 6), (MockCopList, CopListBytes),
            (NextStorage, 96u), (NextBlock, CopListBytes) }, f.Frees);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NullFreeAndImplicitInitializationUsePublicVectors(bool relocated)
    {
        using var f = new Fixture(relocated);
        AssertReturn(f.Invoke(GraphicsLvo.FreeCopList, 0), null, false);
        Assert.Empty(f.Frees);
        AssertReturn(f.Invoke(GraphicsLvo.CWait, UserList, 0xFF, 0xFE), null, false);
        AssertOwner(f.CaptureMemory(), MockCopList);
        Assert.Equal((ushort)16, f.Bus.ReadWord(MockCopList + 30));
        Assert.Equal(0x00FF00FEu, f.Bus.ReadLong(MockInstructions + 2));
        AssertReturn(f.Invoke(GraphicsLvo.UCopperListInit, UserList, 3), MockCopList, false);
        Assert.Equal(2, f.Allocations.Count);
        Assert.Equal(MockInstructions, f.Bus.ReadLong(MockCopList + 16));
        Assert.Equal((ushort)0, f.Bus.ReadWord(MockCopList + 28));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UserCopperListsRoundtripThroughProductionExecAndReturnBothClassicHeapChunks(bool relocated)
    {
        using var fixture = new Fixture(relocated, productionExec: true);
        var copList = fixture.FirstFreeChunk;
        var instructions = copList + 56; // request54 occupies56; request6 occupies8
        var initialFreeBytes = fixture.FreeBytes;
        var before = fixture.CaptureMemory();
        var allocated = fixture.Invoke(GraphicsLvo.UCopperListInit, UserList);

        AssertReturn(allocated, copList, expectFallback: false);
        Assert.Equal(new[]
        {
            (copList, CopListBytes, AllocationFlags), (instructions, InstructionBytes, 0u)
        }, fixture.Allocations);
        Assert.Empty(fixture.Frees);
        Assert.Equal(2, fixture.MemoryAtAllocations.Count);
        AssertMemoryEqual(before, fixture.MemoryAtAllocations[0]);
        var beforeSecondAllocation = fixture.MemoryAtAllocations[1];
        Assert.Equal(new byte[CopListBytes], HeapBytes(beforeSecondAllocation, copList, (int)CopListBytes));
        AssertOwner(beforeSecondAllocation, 0);
        AssertFreeChunk(beforeSecondAllocation, instructions, initialFreeBytes - 56);
        AssertNonHeapMemoryEqual(before, beforeSecondAllocation);

        fixture.AssertPublishedList(copList, instructions);
        fixture.AssertSingleFreeChunk(copList + 64, initialFreeBytes - 64);
        var published = fixture.CaptureMemory();
        AssertOwner(published, copList);
        AssertNonHeapMemoryEqual(WithOwnerLinks(before, copList), published);
        for (var index = 54u; index < 56; index++)
            Assert.Equal((byte)0xA5, fixture.Bus.ReadByte(copList + index));
        // This tiny allocation starts on a free-chunk header. Its two
        // unrequested padding bytes retain metadata from before AllocMem,
        // rather than the arena's original A5 pattern.
        for (var index = 6u; index < 8; index++)
            Assert.Equal(beforeSecondAllocation.Heap[checked((int)(instructions + index - HeapAddress))],
                fixture.Bus.ReadByte(instructions + index));

        // These are real ExecMemoryServices calls with real A1/D0. Incorrect
        // arguments are never repaired, skipped, or redirected to a mock.
        var freed = fixture.Invoke(GraphicsLvo.FreeCopList, allocated.Value);
        AssertReturn(freed, null, expectFallback: false);
        Assert.Equal(new[] { (instructions, InstructionBytes), (copList, CopListBytes) }, fixture.Frees);
        Assert.Equal(2, fixture.Allocations.Count);
        Assert.Equal(2, fixture.MemoryAtFrees.Count);
        AssertMemoryEqual(published, fixture.MemoryAtFrees[0]);
        var beforeSecondFree = fixture.MemoryAtFrees[1];
        AssertOwner(beforeSecondFree, copList); // FreeCopList only receives the chain head.
        Assert.Equal(ExpectedCopList(instructions), HeapBytes(beforeSecondFree, copList, (int)CopListBytes));
        AssertFreeChunk(beforeSecondFree, instructions, initialFreeBytes - 56);
        AssertNonHeapMemoryEqual(published, beforeSecondFree);
        fixture.AssertSingleFreeChunk(copList, initialFreeBytes);
        AssertNonHeapMemoryEqual(published, fixture.CaptureMemory());
        // Freed bytes now belong to the classic MemChunk lists. Their
        // metadata changes are legitimate; the caller-owned UCopList is not.
    }

    private static byte[] ExpectedCopList(uint instructions, ushort capacity = 1)
    {
        Assert.Equal((int)CopListBytes, GraphicsLayouts.CopListSize);
        Assert.Equal((int)InstructionBytes, GraphicsLayouts.CopInsSize);
        Assert.Equal(12, GraphicsLayouts.UCopListSize);
        var header = new byte[CopListBytes];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(GraphicsLayouts.CopListCopIns), instructions);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(GraphicsLayouts.CopListCopPtr), instructions);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(GraphicsLayouts.CopListMaxCount), capacity);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(GraphicsLayouts.CopListSlRepeat), 1);
        return header; // Count, every unconsumed pointer, and reserved words remain clear.
    }

    private static MemorySnapshot WithHeapBytes(MemorySnapshot source, uint address, byte[] bytes)
    {
        var heap = source.Heap.ToArray();
        bytes.CopyTo(heap, checked((int)(address - HeapAddress)));
        return source with { Heap = heap };
    }

    private static MemorySnapshot WithOwnerLinks(MemorySnapshot source, uint copList)
    {
        var owner = source.Owner.ToArray();
        var fields = owner.AsSpan((int)(UserList - OwnerMemoryAddress), GraphicsLayouts.UCopListSize);
        fields.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(fields[GraphicsLayouts.UCopListFirstCopList..], copList);
        BinaryPrimitives.WriteUInt32BigEndian(fields[GraphicsLayouts.UCopListCopList..], copList);
        return source with { Owner = owner };
    }

    private static byte[] HeapBytes(MemorySnapshot snapshot, uint address, int size)
        => snapshot.Heap.AsSpan(checked((int)(address - HeapAddress)), size).ToArray();

    private static void AssertOwner(MemorySnapshot snapshot, uint copList)
        => Assert.Equal(WithOwnerLinks(snapshot, copList).Owner, snapshot.Owner);

    private static void AssertFreeChunk(MemorySnapshot snapshot, uint address, uint bytes)
    {
        Assert.Equal(address, BinaryPrimitives.ReadUInt32BigEndian(snapshot.Heap.AsSpan((int)ExecLayout.MemHeader.First)));
        Assert.Equal(bytes, BinaryPrimitives.ReadUInt32BigEndian(snapshot.Heap.AsSpan((int)ExecLayout.MemHeader.Free)));
        var chunk = snapshot.Heap.AsSpan(checked((int)(address - HeapAddress)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32BigEndian(chunk[(int)ExecLayout.MemChunk.Next..]));
        Assert.Equal(bytes, BinaryPrimitives.ReadUInt32BigEndian(chunk[(int)ExecLayout.MemChunk.Bytes..]));
    }

    private static void AssertSnapshots(IReadOnlyList<MemorySnapshot> expected, IReadOnlyList<MemorySnapshot> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var index = 0; index < expected.Count; index++)
            AssertMemoryEqual(expected[index], actual[index]);
    }

    private static void AssertNonHeapMemoryEqual(MemorySnapshot expected, MemorySnapshot actual)
    {
        Assert.Equal(expected.Owner, actual.Owner);
        Assert.Equal(expected.Low, actual.Low);
        Assert.Equal(expected.GraphicsImage, actual.GraphicsImage);
    }

    private static void AssertMemoryEqual(MemorySnapshot expected, MemorySnapshot actual)
    {
        Assert.Equal(expected.Heap, actual.Heap);
        AssertNonHeapMemoryEqual(expected, actual);
    }

    private static void AssertReturn(CallResult result, uint? expectedD0, bool expectFallback)
    {
        if (expectedD0.HasValue) Assert.Equal(expectedD0.Value, result.Value);
        Assert.Equal(expectFallback, result.UsedFallback);
        Assert.Equal(result.CallerReturnAddress, result.ProgramCounter);
        Assert.Equal(result.CallerStackPointer, result.StackPointer);
    }

    private sealed record NativeImage(byte[] Code, IReadOnlyDictionary<GraphicsLvo, int> Entries, int Fallback);
    private sealed record MemorySnapshot(byte[] Heap, byte[] Owner, byte[] Low, byte[] GraphicsImage);
    private sealed record CallResult(uint Value, bool UsedFallback, uint ProgramCounter, uint StackPointer,
        uint CallerReturnAddress, uint CallerStackPointer);

    private sealed class Fixture : IDisposable
    {
        private const uint FixedCodeAddress = 0x0040_0000;
        private const uint FixedGraphicsBase = 0x0070_0000;
        private const uint FixedResidentAddress = 0x0072_0000;
        private const uint HunkSegmentAddress = 0x0080_0000;
        private const uint HunkResidentAddress = 0x00A8_0000;
        private const uint ExecBase = 0x0077_0000;
        private const uint CallerAddress = 0x00B8_0000;
        private const uint ReturnAddress = CallerAddress + 4;
        private const uint StackAddress = 0x00C7_0000;
        private const uint StackPointer = StackAddress + 0x300;
        private readonly IM68kCore _cpu;
        private readonly uint _graphicsBase;
        private readonly uint _nativeCodeAddress;
        private AmigaBusExecMemoryPlatform _platform;

        internal Fixture(bool relocated, bool productionExec = false)
        {
            if (relocated)
            {
                var addresses = new Queue<uint>(new[] { HunkSegmentAddress, HunkResidentAddress });
                var loader = new AmigaHunkProgramLoader(Bus, size =>
                {
                    var address = addresses.Dequeue();
                    var limit = address == HunkSegmentAddress ? HunkResidentAddress : CallerAddress;
                    Assert.True((ulong)address + (uint)size <= limit, "HUNK fixture segments overlap.");
                    Bus.MapWritableMemory(address, new byte[size]);
                    return address;
                });
                var program = loader.Load(Hunk.Value.Bytes);
                Assert.Empty(addresses);
                _graphicsBase = program.SegmentBases[0] + (uint)NativeGraphicsLibraryImageBuilder.VectorTableSize;
                _nativeCodeAddress = program.SegmentBases[0] + (uint)Hunk.Value.NativeCodeOffset;
            }
            else
            {
                var entries = Image.Value.Entries.ToDictionary(item => item.Key,
                    item => FixedCodeAddress + (uint)item.Value);
                var fallback = FixedCodeAddress + (uint)Image.Value.Fallback;
                var library = NativeGraphicsLibraryImageBuilder.Build(
                    FixedGraphicsBase, FixedResidentAddress, fallback, entries, fallback);
                Assert.True((ulong)FixedCodeAddress + (uint)Image.Value.Code.Length <= library.VectorBase);
                Bus.MapWritableMemory(FixedCodeAddress, Image.Value.Code);
                Bus.MapWritableMemory(library.VectorBase, library.VectorBytes);
                Bus.MapWritableMemory(library.LibraryBase, library.PositiveBytes);
                Bus.MapWritableMemory(library.ResidentAddress, library.ResidentBytes);
                _graphicsBase = library.LibraryBase;
                _nativeCodeAddress = FixedCodeAddress;
            }
            Assert.True(_nativeCodeAddress >= 0x0020_0000);
            Assert.True(_graphicsBase - (uint)NativeGraphicsLibraryImageBuilder.VectorTableSize >= 0x0020_0000);
            Assert.NotEqual(ExecBase, _graphicsBase);
            MapCanaries(HeapAddress, HeapSize);
            MapCanaries(OwnerMemoryAddress, OwnerMemorySize);
            Bus.ClearMemory(UserList, GraphicsLayouts.UCopListSize);
            for (var index = 0; index < 0x100; index++)
                Bus.WriteByte((uint)index, 0xA5, 0);
            Bus.WriteLong(4, ExecBase);
            Bus.MapWritableMemory(CallerAddress, new byte[8]);
            Bus.MapWritableMemory(StackAddress, new byte[0x600]);
            if (productionExec)
                InstallProductionExec();
            else
                InstallMockExec();
            _cpu = AmigaM68kCoreFactory.Default.Create(M68kBackendKind.AccurateM68000, Bus);
        }

        internal AmigaBus Bus { get; } = new();
        internal uint Header { get; set; } = MockCopList;
        internal uint Storage { get; set; } = MockInstructions;
        internal int FailAllocationNumber { get; set; }
        internal List<(uint Address, uint Size, uint Flags)> Allocations { get; } = new();
        internal List<(uint Address, uint Size)> Frees { get; } = new();
        internal List<MemorySnapshot> MemoryAtAllocations { get; } = new();
        internal List<MemorySnapshot> MemoryAtFrees { get; } = new();
        internal uint FirstFreeChunk => Bus.ReadLong(HeapAddress + (uint)ExecLayout.MemHeader.First);
        internal uint FreeBytes => Bus.ReadLong(HeapAddress + (uint)ExecLayout.MemHeader.Free);

        private void MapCanaries(uint address, int count)
        {
            var bytes = new byte[count];
            Array.Fill(bytes, (byte)0xA5);
            Bus.MapWritableMemory(address, bytes);
        }

        private void InstallMockExec()
        {
            Bus.RegisterHostGateway(ExecBase - 198, state =>
            {
                Assert.Equal(ExecBase, state.A[6]);
                var number = Allocations.Count + 1;
                var result = number == FailAllocationNumber ? 0u : number switch
                {
                    1 => Header,
                    2 => Storage,
                    3 => NextBlock,
                    4 => NextStorage,
                    _ => 0u
                };
                var size = state.D[0];
                var flags = state.D[1];
                Allocations.Add((result, size, flags));
                MemoryAtAllocations.Add(CaptureMemory());
                if (result != 0)
                {
                    Assert.InRange(size, 1u, 256u);
                    Assert.True((ulong)result + size <= 0x1_0000_0000UL);
                    if ((flags & (uint)ExecApi.MemoryFlags.Clear) != 0)
                        Bus.ClearMemory(result & 0x00FF_FFFF, checked((int)size));
                }
                state.D[0] = result;
                PoisonVolatile(state, preserveD0: true);
            });
            Bus.RegisterHostGateway(ExecBase - 210, state =>
            {
                Assert.Equal(ExecBase, state.A[6]);
                Frees.Add((state.A[1], state.D[0]));
                MemoryAtFrees.Add(CaptureMemory());
                PoisonVolatile(state, preserveD0: false);
            });
        }

        private void InstallProductionExec()
        {
            Bus.MapWritableMemory(ExecBase, new byte[0x1000]);
            _platform = new AmigaBusExecMemoryPlatform(Bus, () => 0, ThrowAlert, null,
                (_, _, _, _, _) => MemoryHandlerResult.DidNothing, _ => { });
            PortableExec.ExecListCore.Initialize(ref _platform, ExecBase + (uint)ExecLayout.ExecBase.MemList);
            PortableExec.ExecMemoryCore.AddMemList<AmigaBusExecMemoryPlatform, PortableExec.ClassicPolicy>(
                ref _platform, ExecBase, (uint)HeapSize, ExecApi.MemoryFlags.Public, 0, HeapAddress, APTR.Null);
            var context = new ExecMemoryContext(
                bus: Bus,
                allocate: Allocate,
                allocateAbsolute: (_, _) => throw new InvalidOperationException("Unexpected AllocAbs."),
                free: Free,
                available: flags => PortableExec.ExecMemoryCore.AvailMem<AmigaBusExecMemoryPlatform, PortableExec.ClassicPolicy>(
                    ref _platform, ExecBase, (ExecApi.MemoryFlags)flags),
                allocateFromHeader: (_, _, _) => throw new InvalidOperationException("Unexpected Allocate."),
                deallocateToHeader: (_, _, _) => throw new InvalidOperationException("Unexpected Deallocate."),
                typeOfMemory: _ => throw new InvalidOperationException("Unexpected TypeOfMem."),
                recordAlloc: (size, flags, address) => Allocations.Add((address, checked((uint)size), flags)),
                recordAllocAbs: (_, _, _) => throw new InvalidOperationException("Unexpected AllocAbs record."),
                recordFree: (_, _) => { },
                getExecBase: () => ExecBase,
                allocator: PortableExec.ExecMemoryAllocatorKind.Classic,
                getCurrentTask: () => 0,
                alert: ThrowAlert,
                invokeMemoryHandler: (_, _, _, _, _) => MemoryHandlerResult.DidNothing,
                expungeLibraries: _ => { },
                setActiveState: _ => { });
            var services = new ExecMemoryServices(context);
            Bus.RegisterHostGateway(ExecBase - 198, state =>
            {
                Assert.Equal(ExecBase, state.A[6]);
                MemoryAtAllocations.Add(CaptureMemory());
                services.AllocMem(state);
                PoisonVolatile(state, preserveD0: true);
            });
            Bus.RegisterHostGateway(ExecBase - 210, state =>
            {
                Assert.Equal(ExecBase, state.A[6]);
                Frees.Add((state.A[1], state.D[0]));
                MemoryAtFrees.Add(CaptureMemory());
                services.FreeMem(state);
                PoisonVolatile(state, preserveD0: false);
            });
        }

        private uint Allocate(int size, uint flags)
            => PortableExec.ExecMemoryCore.AllocMem<AmigaBusExecMemoryPlatform, PortableExec.ClassicPolicy>(
                ref _platform, ExecBase, checked((uint)size), (ExecApi.MemoryFlags)flags).Raw;
        private void Free(uint address, int size)
            => PortableExec.ExecMemoryCore.FreeMem<AmigaBusExecMemoryPlatform, PortableExec.ClassicPolicy>(
                ref _platform, ExecBase, address, checked((uint)size));
        private static void ThrowAlert(uint alert)
            => throw new InvalidOperationException($"Unexpected Exec alert 0x{alert:X8}.");

        internal void AssertSingleFreeChunk(uint address, uint bytes)
        {
            Assert.Equal(address, FirstFreeChunk);
            Assert.Equal(bytes, FreeBytes);
            Assert.Equal(0u, Bus.ReadLong(address + (uint)ExecLayout.MemChunk.Next));
            Assert.Equal(bytes, Bus.ReadLong(address + (uint)ExecLayout.MemChunk.Bytes));
        }

        internal void AssertPublishedList(uint copList, uint instructions)
        {
            Assert.Equal(ExpectedCopList(instructions), ReadBytes(copList, (int)CopListBytes));
            AssertOwner(CaptureMemory(), copList);
        }

        private byte[] ReadBytes(uint address, int count)
            => Enumerable.Range(0, count).Select(index => Bus.ReadByte(address + (uint)index)).ToArray();
        internal MemorySnapshot CaptureMemory()
            => new(ReadBytes(HeapAddress, HeapSize), ReadBytes(OwnerMemoryAddress, OwnerMemorySize),
                ReadBytes(0, 0x100), ReadBytes(_graphicsBase - (uint)NativeGraphicsLibraryImageBuilder.VectorTableSize,
                    NativeGraphicsLibraryImageBuilder.VectorTableSize + NativeGraphicsLibraryImageBuilder.PositiveImageSize));

        private static void PoisonVolatile(M68kCpuState state, bool preserveD0)
        {
            if (!preserveD0)
                state.D[0] = 0xD0D0_D0D0;
            state.D[1] = 0xD1D1_D1D1;
            state.A[0] = 0xA0A0_A0A1;
            state.A[1] = 0xA1A1_A1A1;
        }

        internal CallResult Invoke(GraphicsLvo vector, uint list, uint first = 1, uint second = 0xD1D1_0101)
        {
            var entry = _nativeCodeAddress + (uint)Image.Value.Entries[vector];
            var vectorAddress = checked((uint)((long)_graphicsBase + (int)vector));
            Assert.Equal((ushort)0x4EF9, Bus.ReadWord(vectorAddress));
            Assert.Equal(entry, Bus.ReadLong(vectorAddress + 2));
            Bus.WriteWord(CallerAddress, 0x4EAE); // actual public JSR d16(A6)
            Bus.WriteWord(CallerAddress + 2, unchecked((ushort)(short)vector));
            Bus.WriteWord(ReturnAddress, 0x4E71);
            _cpu.Reset(CallerAddress, StackPointer);
            Assert.Equal(M68kCpuState.ResetStatusRegister, _cpu.State.StatusRegister);
            bool usesA1 = vector is GraphicsLvo.CMove or GraphicsLvo.CWait or GraphicsLvo.CBump;
            _cpu.State.D[0] = first;
            _cpu.State.D[1] = second;
            _cpu.State.A[0] = usesA1 ? 0xA0A0_A0A0 : list;
            _cpu.State.A[1] = usesA1 ? list : 0xA1A1_A1A1;
            for (int i = 2; i < 8; i++) _cpu.State.D[i] = 0xD0000000 + (uint)i;
            for (int i = 2; i < 6; i++) _cpu.State.A[i] = 0xA0000000 + (uint)i;
            _cpu.State.A[6] = _graphicsBase;
            var savedD = _cpu.State.D.Skip(2).ToArray();
            var savedA = _cpu.State.A.Skip(2).ToArray();
            _cpu.ExecuteInstruction();
            Assert.Equal(vectorAddress, _cpu.State.ProgramCounter);
            Assert.Equal(StackPointer - 4, _cpu.State.A[7]);
            Assert.Equal(ReturnAddress, Bus.ReadLong(_cpu.State.A[7]));
            var usedFallback = false;
            var enteredBody = false;
            for (var instruction = 0; instruction < 8192; instruction++)
            {
                var pc = _cpu.State.ProgramCounter;
                enteredBody |= pc == entry;
                usedFallback |= pc == _nativeCodeAddress + (uint)Image.Value.Fallback;
                _cpu.ExecuteInstruction();
                if (_cpu.State.ProgramCounter != ReturnAddress)
                    continue;
                Assert.Equal(savedD, _cpu.State.D.Skip(2));
                Assert.Equal(savedA, _cpu.State.A.Skip(2));
                Assert.True(enteredBody, "The public vector did not enter its requested native body.");
                return new CallResult(_cpu.State.D[0], usedFallback, _cpu.State.ProgramCounter,
                    _cpu.State.A[7], ReturnAddress, StackPointer);
            }
            throw new InvalidOperationException(
                $"{vector} did not return: PC={_cpu.State.ProgramCounter:X8}, " +
                $"SR={_cpu.State.StatusRegister:X4}, A7={_cpu.State.A[7]:X8}.");
        }

        public void Dispose() => _cpu.Dispose();
    }
}
