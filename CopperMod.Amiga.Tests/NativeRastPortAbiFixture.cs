using CopperMod.Amiga.CopperStart.Graphics;
using CopperMod.Amiga.CopperStart.Graphics.Portable;

namespace CopperMod.Amiga.Tests;

internal sealed class NativeRastPortAbiFixture : IDisposable
{
    private const int RastPortBytes = 100;
    private const uint ArenaAddress = 0x00D0_0000;
    private const int ArenaSize = 0x300;
    internal const uint RastPort = ArenaAddress + 0x100;
    private const uint NonArgumentRastPort = ArenaAddress + 0x200;
    private static readonly Lazy<NativeImage> Image = new(() =>
    {
        var code = NativeGraphicsRasterBodies.BuildCode(out var entries, out var fallback);
        return new NativeImage(code, entries, fallback);
    });
    private static readonly Lazy<NativeGraphicsLibraryHunkImage> Hunk = new(() =>
        NativeGraphicsLibraryHunkBuilder.Build(Image.Value.Code, Image.Value.Entries, Image.Value.Fallback));

    private sealed record NativeImage(byte[] Code, IReadOnlyDictionary<GraphicsLvo, int> Entries, int Fallback);
    private const uint FixedCodeAddress = 0x0040_0000;
    private const uint FixedGraphicsBase = 0x0070_0000;
    private const uint FixedResidentAddress = 0x0072_0000;
    private const uint HunkSegmentAddress = 0x0080_0000;
    private const uint HunkResidentAddress = 0x00A8_0000;
    private const uint CallerAddress = 0x00B8_0000;
    private const uint StackAddress = 0x00C7_0000;
    private const uint HighPhysicalAddress = 0x00FF_FF00;
    private const uint StackPointer = StackAddress + 0x300;
    private const uint Data1Canary = 0xD1D1_0101;
    private static readonly uint[] DataCanaries =
    {
        0xD2D2_0202, 0xD3D3_0303, 0xD4D4_0404,
        0xD5D5_0505, 0xD6D6_0606, 0xD7D7_0707
    };
    private static readonly uint[] AddressCanaries =
    {
        0xA2A2_0202, 0xA3A3_0303, 0xA4A4_0404, 0xA5A5_0505
    };
    private readonly AmigaBus _bus = new();
    private readonly IM68kCore _cpu;
    private readonly bool _autoInitEntry;
    private readonly uint _nativeCodeAddress;
    private readonly uint _entry;
    private readonly uint _vectorSlot;
    private readonly uint _functionEntry;
    private readonly uint _residentAddress;
    private readonly int _residentByteCount;

    internal NativeRastPortAbiFixture(GraphicsLvo key, int lvo, int ordinal, bool relocated, bool autoInitEntry)
    {
        Assert.Equal(lvo, (int)key);
        Assert.Equal(ordinal, (-lvo / 6) - 1);
        _autoInitEntry = autoInitEntry;
        Route = key + "/" + (relocated ? "relocated HUNK" : "fixed image") + "/" +
            (autoInitEntry ? "AUTOINIT JSR(A2)" : "public JSR d16(A6)");
        if (relocated)
        {
            var residentByteCount = 0;
            var addresses = new Queue<uint>(new[] { HunkSegmentAddress, HunkResidentAddress });
            var loader = new AmigaHunkProgramLoader(_bus, size =>
            {
                var address = addresses.Dequeue();
                var limit = address == HunkSegmentAddress ? HunkResidentAddress : CallerAddress;
                Assert.True((ulong)address + (uint)size <= limit, "HUNK fixture segments overlap.");
                _bus.MapWritableMemory(address, new byte[size]);
                if (address == HunkResidentAddress) residentByteCount = size;
                return address;
            });
            var program = loader.Load(Hunk.Value.Bytes);
            Assert.Empty(addresses);
            Assert.True(residentByteCount > 0);
            GraphicsBase = program.SegmentBases[0] + (uint)Hunk.Value.VectorOffset;
            _nativeCodeAddress = program.SegmentBases[0] + (uint)Hunk.Value.NativeCodeOffset;
            _residentAddress = program.SegmentBases[1];
            _residentByteCount = residentByteCount;
        }
        else
        {
            var entries = Image.Value.Entries.ToDictionary(item => item.Key, item => FixedCodeAddress + (uint)item.Value);
            var fallback = FixedCodeAddress + (uint)Image.Value.Fallback;
            var library = NativeGraphicsLibraryImageBuilder.Build(FixedGraphicsBase, FixedResidentAddress, fallback, entries, fallback);
            Assert.True((ulong)FixedCodeAddress + (uint)Image.Value.Code.Length <= library.VectorBase);
            _bus.MapWritableMemory(FixedCodeAddress, Image.Value.Code);
            _bus.MapWritableMemory(library.VectorBase, library.VectorBytes);
            _bus.MapWritableMemory(library.LibraryBase, library.PositiveBytes);
            _bus.MapWritableMemory(library.ResidentAddress, library.ResidentBytes);
            GraphicsBase = library.LibraryBase;
            _nativeCodeAddress = FixedCodeAddress;
            _residentAddress = library.ResidentAddress;
            _residentByteCount = library.ResidentBytes.Length;
        }

        _entry = _nativeCodeAddress + (uint)Image.Value.Entries[key];
        _vectorSlot = checked((uint)((long)GraphicsBase + lvo));
        Assert.Equal((ushort)0x4EF9, _bus.ReadWord(_vectorSlot));
        Assert.Equal(_entry, _bus.ReadLong(_vectorSlot + 2));
        Assert.Equal((ushort)0x4AFC, _bus.ReadWord(_residentAddress));
        var functionArray = _bus.ReadLong(_bus.ReadLong(_residentAddress + 0x16) + 4);
        _functionEntry = _bus.ReadLong(functionArray + (uint)ordinal * 4u);
        Assert.Equal(_entry, _functionEntry);

        var arena = Enumerable.Repeat((byte)0xA5, ArenaSize).ToArray();
        arena.AsSpan((int)(RastPort - ArenaAddress), RastPortBytes).Fill(0xD7);
        _bus.MapWritableMemory(ArenaAddress, arena);
        _bus.MapWritableMemory(HighPhysicalAddress, Enumerable.Repeat((byte)0xB7, 0x100).ToArray());
        _bus.MapWritableMemory(StackAddress, Enumerable.Repeat((byte)0x5A, 0x600).ToArray());
        for (var offset = 0; offset < 0x100; offset++) _bus.WriteByte((uint)offset, 0xC3, 0);
        _bus.MapWritableMemory(CallerAddress, Enumerable.Repeat((byte)0x91, 8).ToArray());
        ReturnAddress = CallerAddress + (autoInitEntry ? 2u : 4u);
        if (autoInitEntry)
            _bus.WriteWord(CallerAddress, 0x4E92); // JSR(A2).
        else
        {
            _bus.WriteWord(CallerAddress, 0x4EAE); // Real negative-vector JSR d16(A6).
            _bus.WriteWord(CallerAddress + 2, unchecked((ushort)lvo));
        }
        _bus.WriteWord(ReturnAddress, 0x4E71);
        _cpu = AmigaM68kCoreFactory.Default.Create(M68kBackendKind.AccurateM68000, _bus);
    }

    private string Route { get; }
    private uint GraphicsBase { get; }
    private uint ReturnAddress { get; }

    internal void SeedField(uint pointer, int fieldOffset, byte value)
    {
        // Back the exact physical cell, including the alias of a wrapping
        // field, so no missing guard can hide behind unmapped memory.
        // Read back before entry; never normalize the public A0 argument.
        var physicalField = ((pointer & 0x00FF_FFFFu) + (uint)fieldOffset) & 0x00FF_FFFFu;
        _bus.WriteByte(physicalField, value, 0);
        Assert.Equal(value, _bus.ReadByte(physicalField));
    }

    private byte[] ReadBytes(uint address, int count)
        => Enumerable.Range(0, count).Select(index => _bus.ReadByte(address + (uint)index)).ToArray();

    internal sealed record MemorySnapshot(byte[] Arena, byte[] High, byte[] Low,
        byte[] GraphicsImage, byte[] Resident, byte[] Caller, byte[] StackGuards)
    {
        // Model the 68000's 24-bit bus independently of the unmodified A0 argument.
        internal void ExpectByte(uint pointer, int offset, byte value)
        {
            var address = unchecked(pointer + (uint)offset) & 0x00FF_FFFFu;
            if (address < Low.Length)
                Low[address] = value;
            else if (address >= HighPhysicalAddress)
                High[address - HighPhysicalAddress] = value;
            else
            {
                Assert.InRange(address, ArenaAddress, ArenaAddress + ArenaSize - 1);
                Arena[address - ArenaAddress] = value;
            }
        }
    }

    internal MemorySnapshot CaptureMemory() => new(
        ReadBytes(ArenaAddress, ArenaSize), ReadBytes(HighPhysicalAddress, 0x100), ReadBytes(0, 0x100),
        ReadBytes(GraphicsBase - (uint)NativeGraphicsLibraryImageBuilder.VectorTableSize,
            NativeGraphicsLibraryImageBuilder.VectorTableSize + NativeGraphicsLibraryImageBuilder.PositiveImageSize),
        ReadBytes(_residentAddress, _residentByteCount), ReadBytes(CallerAddress, 8),
        ReadBytes(StackAddress, 0x2C0).Concat(ReadBytes(StackPointer, 0x300)).ToArray());

    internal void AssertCall(uint pointer, uint value, uint expectedD0, MemorySnapshot expected,
        bool expectFallback = false)
    {
        var expectedAddresses = AddressCanaries.ToArray();
        if (_autoInitEntry) expectedAddresses[0] = _functionEntry;
        _cpu.Reset(CallerAddress, StackPointer);
        Assert.Equal(M68kCpuState.ResetStatusRegister, _cpu.State.StatusRegister);
        _cpu.State.D[0] = value;
        _cpu.State.D[1] = Data1Canary;
        Assert.NotEqual(NonArgumentRastPort, pointer);
        _cpu.State.A[0] = pointer;
        _cpu.State.A[1] = NonArgumentRastPort;
        for (var index = 0; index < DataCanaries.Length; index++) _cpu.State.D[index + 2] = DataCanaries[index];
        for (var index = 0; index < expectedAddresses.Length; index++) _cpu.State.A[index + 2] = expectedAddresses[index];
        _cpu.State.A[6] = GraphicsBase;
        _cpu.ExecuteInstruction();
        Assert.Equal(_autoInitEntry ? _functionEntry : _vectorSlot, _cpu.State.ProgramCounter);
        Assert.Equal(StackPointer - 4, _cpu.State.A[7]);
        Assert.Equal(ReturnAddress, _bus.ReadLong(_cpu.State.A[7]));
        if (!_autoInitEntry) _cpu.ExecuteInstruction();
        Assert.Equal(_entry, _cpu.State.ProgramCounter);

        // A0 and D0 carry the arguments at entry. The compiled outline
        // kernels can advance A0 to the field address before returning.
        Assert.Equal(pointer, _cpu.State.A[0]);
        Assert.Equal(NonArgumentRastPort, _cpu.State.A[1]);
        Assert.Equal(value, _cpu.State.D[0]);

        var usedFallback = false;
        var nativeReturnCount = 0;
        for (var instruction = 0; instruction < 10_000; instruction++)
        {
            var pc = _cpu.State.ProgramCounter;
            Assert.True(pc >= _nativeCodeAddress &&
                (ulong)pc < (ulong)_nativeCodeAddress + (uint)Image.Value.Code.Length,
                $"Unexpected execution address 0x{pc:X8}; no host graphics/Exec gateway is installed.");
            usedFallback |= pc == _nativeCodeAddress + (uint)Image.Value.Fallback;
            if (_bus.ReadWord(pc) == 0x4E75)
            {
                nativeReturnCount++;
                // The linker can clone fallback RTS instructions. Observe
                // only terminal result provenance, never internal Bccs.
                usedFallback |= _cpu.State.D[0] == value;
            }
            _cpu.ExecuteInstruction();
            if (_cpu.State.ProgramCounter != ReturnAddress) continue;

            Assert.Equal(1, nativeReturnCount);
            Assert.Equal(expectFallback, usedFallback);
            Assert.Equal(expectedD0, _cpu.State.D[0]);
            if (expectFallback)
            {
                // A declined call must leave the original arguments available.
                Assert.Equal(pointer, _cpu.State.A[0]);
                Assert.Equal(NonArgumentRastPort, _cpu.State.A[1]);
                Assert.Equal(Data1Canary, _cpu.State.D[1]);
            }
            Assert.Equal(StackPointer, _cpu.State.A[7]);
            Assert.Equal(GraphicsBase, _cpu.State.A[6]);
            for (var index = 0; index < DataCanaries.Length; index++)
                Assert.Equal(DataCanaries[index], _cpu.State.D[index + 2]);
            for (var index = 0; index < expectedAddresses.Length; index++)
                Assert.Equal(expectedAddresses[index], _cpu.State.A[index + 2]);

            var after = CaptureMemory();
            Assert.Equal(expected.Arena, after.Arena);
            Assert.Equal(expected.High, after.High);
            Assert.Equal(expected.Low, after.Low);
            Assert.Equal(expected.GraphicsImage, after.GraphicsImage);
            Assert.Equal(expected.Resident, after.Resident);
            Assert.Equal(expected.Caller, after.Caller);
            Assert.Equal(expected.StackGuards, after.StackGuards);
            return;
        }
        throw new InvalidOperationException($"{Route} did not return: PC={_cpu.State.ProgramCounter:X8}, "
            + $"SR={_cpu.State.StatusRegister:X4}, A7={_cpu.State.A[7]:X8}.");
    }

    public void Dispose() => _cpu.Dispose();
}
