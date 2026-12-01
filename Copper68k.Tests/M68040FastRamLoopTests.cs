using System.Buffers.Binary;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using CopperFloat;

namespace Copper68k.Tests;

public sealed class M68040FastRamLoopTests
{
    private const uint Code = 0x00500000;
    private const uint Callee = Code + 0x100;
    private const uint Operand = Code + 0x300;
    private const uint Timer = Operand + 4;
    private const uint Stack = Code + 0x900;
    private const int CallCount = 14;
    private const int LoopLength = 3 + 5 * CallCount;
    private const uint FusionRoot = Code + 0x90;
    private const uint FusionTarget = Code + 0x10;
    private const int FusionLapLength = 8;

    private const uint MappedOperand = Code + 0x4300;
    private const uint MappedStack = Code + 0x5900;
    private const uint RootTable = Code + 0x1000;
    private const uint PointerTable = Code + 0x2000;
    private const uint PageTable = Code + 0x3000;
    private const int FpuPairs = 16;
    private const int FpuLoopLength = 2 * FpuPairs + 3;
    private const uint FpuVectorTable = Code + 0x800;
    private const uint FpuHandler = Code + 0xA00;
    private const int CountedLoopLength = 16;

    [Theory]
    [InlineData(false, 65535u, 65535u, true)]
    [InlineData(true, 65535u, 65535u, true)]
    [InlineData(false, 0xFFFF_FFDBu, 6u, true)]
    [InlineData(true, 37u, 6u, false)]
    public void MappedCountedDivideMatchesAtEveryCutoff(bool cycleLimit, uint dividend, uint divisor, bool signed)
    {
        var controlBus = CreateCountedDivideBus(signed);
        var compiledBus = CreateCountedDivideBus(signed);
        using var control = CreateMappedCpu(controlBus, jit: false);
        using var compiled = CreateMappedCpu(compiledBus, jit: true);
        SetRegisters(0xABCD_FFFF);
        WarmMappedLoop(control, compiled, CountedLoopLength);

        for (var split = 0; split < CountedLoopLength; split++)
        {
            control.State.ProgramCounter = compiled.State.ProgramCounter = Code;
            SetRegisters(0xABCD_0004);
            AssertMappedSlice(control, compiled, 3 * CountedLoopLength + split, cycleLimit);
            AssertSameState(control, controlBus, compiled, compiledBus);
            AssertMappedSlice(control, compiled, 2 * CountedLoopLength - split, cycleLimit);
            AssertSameState(control, controlBus, compiled, compiledBus);
            Assert.Equal(Code + 34, compiled.State.ProgramCounter);
            Assert.Equal(0xABCD_FFFFu, compiled.State.D[7]);
        }

        void SetRegisters(uint counter)
        {
            control.State.D[5] = compiled.State.D[5] = divisor;
            control.State.D[6] = compiled.State.D[6] = dividend;
            control.State.D[7] = compiled.State.D[7] = counter;
            control.State.StatusRegister = compiled.State.StatusRegister = 0x1F;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void MappedCountedDivideDeliversZeroDivisorThroughInterpreter(bool fragment, bool resume)
    {
        var controlBus = CreateCountedDivideBus(signed: true);
        var compiledBus = CreateCountedDivideBus(signed: true);
        using var control = CreateMappedCpu(controlBus, jit: false);
        using var compiled = CreateMappedCpu(compiledBus, jit: true);
        InstallVector(control, controlBus);
        InstallVector(compiled, compiledBus);
        WarmMappedLoop(control, compiled, CountedLoopLength);
        control.State.D[5] = compiled.State.D[5] = 0xA000_0000;
        if (resume)
            AssertMappedSlice(control, compiled, 2, cycleLimit: true);

        var before = compiled.GetJitStatistics().CompiledInstructions;
        var count = resume ? 1 : fragment ? 3 : CountedLoopLength;
        var deadline = control.State.Cycles + count;
        Assert.Equal(control.ExecuteInstructions(count, deadline, new SliceBoundary(true)),
            compiled.ExecuteInstructions(count, deadline, new SliceBoundary(true)));
        Assert.Equal(resume ? 0 : 2, compiled.GetJitStatistics().CompiledInstructions - before);
        AssertSameState(control, controlBus, compiled, compiledBus);
        Assert.Equal(FpuHandler, compiled.State.ProgramCounter);

        static void InstallVector(M68kJitCore cpu, FastRamBus bus)
        {
            cpu.State.M68040Mmu.SupervisorRootPointer = RootTable;
            cpu.State.StatusRegister = M68kCpuState.Supervisor;
            cpu.State.SetActiveStackPointer(MappedStack);
            cpu.State.D[5] = 0xFFFF;
            cpu.State.D[6] = 0xFFFF;
            cpu.State.D[7] = 0xFFFF;
            cpu.State.VectorBaseRegister = FpuVectorTable;
            var cycle = cpu.State.Cycles;
            bus.WriteLong(FpuVectorTable + 5 * 4, FpuHandler, ref cycle, M68kBusAccessKind.CpuDataWrite);
            bus.PatchWord(FpuHandler, 0x60FE);
        }
    }

    private static FastRamBus CreateCountedDivideBus(bool signed)
    {
        var bus = new FastRamBus(mappedFixture: true) { StackObserved = true };
        for (var pc = Code; pc < Code + 30; pc += 6)
        {
            bus.PatchWord(pc, 0x2006); // MOVE.L D6,D0
            bus.PatchWord(pc + 2, 0x2205); // MOVE.L D5,D1
            bus.PatchWord(pc + 4, signed ? (ushort)0x81C1 : (ushort)0x80C1);
        }
        bus.PatchWord(Code + 30, 0x51CF); // DBF D7,Code
        bus.PatchWord(Code + 32, unchecked((ushort)-32));
        return bus;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StacklessMappedFpuLoopMatchesAtEveryCutoff(bool cycleLimit)
    {
        var controlBus = new FastRamBus(mappedFixture: true, fpuFixture: true);
        var compiledBus = new FastRamBus(mappedFixture: true, fpuFixture: true) { StackObserved = true };
        using var control = CreateMappedFpuCpu(controlBus, jit: false);
        using var compiled = CreateMappedFpuCpu(compiledBus, jit: true);
        WarmMappedLoop(control, compiled, FpuLoopLength);

        for (var split = 1; split <= FpuLoopLength; split++)
        {
            control.State.D[7] = compiled.State.D[7] = uint.MaxValue;
            AssertMappedSlice(control, compiled, split, cycleLimit);
            AssertSameState(control, controlBus, compiled, compiledBus);
            Assert.Equivalent(control.State.M68040Fpu, compiled.State.M68040Fpu, strict: true);
            if (split < FpuLoopLength)
            {
                AssertMappedSlice(control, compiled, FpuLoopLength - split, cycleLimit);
                AssertSameState(control, controlBus, compiled, compiledBus);
                Assert.Equivalent(control.State.M68040Fpu, compiled.State.M68040Fpu, strict: true);
            }
        }
        Assert.Equal(Code, compiled.State.ProgramCounter);
        Assert.True(compiled.Counters.NativeM68040FpuIlInstructions > 0);
    }

    [Theory]
    [InlineData(true, 0x0080)] // FMOVE.X
    [InlineData(false, 0x0080)]
    [InlineData(true, 0x00A2)] // FADD.X
    [InlineData(false, 0x00A2)]
    [InlineData(true, 0x00A8)] // FSUB.X
    [InlineData(false, 0x00A8)]
    public void StacklessMappedFpuLoopPreservesQuietNaNPayloadsAtEveryCutoff(bool cycleLimit, ushort firstOperation)
    {
        var controlBus = new FastRamBus(mappedFixture: true, fpuFixture: true);
        var compiledBus = new FastRamBus(mappedFixture: true, fpuFixture: true) { StackObserved = true };
        controlBus.PatchWord(Code + 4, firstOperation);
        compiledBus.PatchWord(Code + 4, firstOperation);
        using var control = CreateMappedFpuCpu(controlBus, jit: false);
        using var compiled = CreateMappedFpuCpu(compiledBus, jit: true);
        WarmMappedLoop(control, compiled, FpuLoopLength);

        var positive = ExtF80.FromBits(0x7FFF, 0xC000_0000_0000_0012);
        var negative = ExtF80.FromBits(0xFFFF, 0xC000_0000_0000_0012);
        var larger = ExtF80.FromBits(0xFFFF, 0xC000_0000_0000_0034);
        var operands = new[] { (positive, negative), (positive, larger), (larger, positive),
            (positive, ExtF80Math.FromInt32(1)), (ExtF80Math.FromInt32(1), negative),
            (ExtF80.FromBits(0xFFFF, 0x4000_0000_0000_0001), positive) };
        foreach (var (source, destination) in operands)
        {
            for (var split = 1; split <= FpuLoopLength; split++)
            {
                foreach (var fpu in new[] { control.State.M68040Fpu, compiled.State.M68040Fpu })
                {
                    fpu.FP[0] = source;
                    fpu.FP[1] = destination;
                    fpu.Fpsr = M68040FpuState.ConditionZero | M68040FpuState.ExceptionDivideByZero |
                        M68040FpuState.AccruedDivideByZero;
                }

                AssertMappedSlice(control, compiled, split, cycleLimit);
                AssertSameState(control, controlBus, compiled, compiledBus);
                Assert.Equivalent(control.State.M68040Fpu, compiled.State.M68040Fpu, strict: true);
                if (split < FpuLoopLength)
                {
                    AssertMappedSlice(control, compiled, FpuLoopLength - split, cycleLimit);
                    AssertSameState(control, controlBus, compiled, compiledBus);
                    Assert.Equivalent(control.State.M68040Fpu, compiled.State.M68040Fpu, strict: true);
                }
            }
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void RepeatedQuietNaNLapsMatchAtEveryFollowingCutoff(bool cycleLimit, bool wrap)
    {
        var controlBus = new FastRamBus(mappedFixture: true, fpuFixture: true);
        var compiledBus = new FastRamBus(mappedFixture: true, fpuFixture: true) { StackObserved = true };
        using var control = CreateMappedFpuCpu(controlBus, jit: false);
        using var compiled = CreateMappedFpuCpu(compiledBus, jit: true);
        WarmMappedLoop(control, compiled, FpuLoopLength);

        var nan = ExtF80.FromBits(0xFFFF, 0xC000_0000_0000_0423);
        for (var split = 0; split < FpuLoopLength; split++)
        {
            control.State.D[7] = compiled.State.D[7] = wrap ? uint.MaxValue - 2 : 123;
            control.State.M68040Fpu.FP[0] = compiled.State.M68040Fpu.FP[0] = nan;
            control.State.M68040Fpu.FP[1] = compiled.State.M68040Fpu.FP[1] = ExtF80.PositiveZero;
            var before = compiled.Counters.NativeM68040FpuIlInstructions;
            AssertMappedSlice(control, compiled, 3 * FpuLoopLength + split, cycleLimit);
            Assert.Equal(3 * FpuPairs + Math.Min(FpuPairs, split / 2), compiled.Counters.NativeM68040FpuIlInstructions - before);
            AssertSameState(control, controlBus, compiled, compiledBus);
            Assert.Equivalent(control.State.M68040Fpu, compiled.State.M68040Fpu, strict: true);
            if (split != 0)
            {
                AssertMappedSlice(control, compiled, FpuLoopLength - split, cycleLimit);
                AssertSameState(control, controlBus, compiled, compiledBus);
                Assert.Equivalent(control.State.M68040Fpu, compiled.State.M68040Fpu, strict: true);
            }
        }
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(FpuLoopLength, false)]
    [InlineData(2, true)]
    public void StacklessFpuLoopLeavesExceptionDeliveryToTheInterpreter(int budget, bool enabledException)
    {
        var controlBus = new FastRamBus(mappedFixture: true, fpuFixture: true);
        var compiledBus = new FastRamBus(mappedFixture: true, fpuFixture: true) { StackObserved = true };
        using var control = CreateMappedFpuCpu(controlBus, jit: false);
        using var compiled = CreateMappedFpuCpu(compiledBus, jit: true);
        WarmMappedLoop(control, compiled, FpuLoopLength);
        uint vector = enabledException ? 54u : 55u;
        InstallException(control, controlBus);
        InstallException(compiled, compiledBus);

        var deadline = control.State.Cycles + budget;
        var before = compiled.GetJitStatistics().CompiledInstructions;
        var count = control.ExecuteInstructions(budget, deadline, new SliceBoundary(true));
        Assert.Equal(count, compiled.ExecuteInstructions(budget, deadline, new SliceBoundary(true)));
        Assert.Equal(enabledException ? 0 : 1, compiled.GetJitStatistics().CompiledInstructions - before);
        Assert.Equal(FpuHandler, compiled.State.ProgramCounter);
        AssertSameState(control, controlBus, compiled, compiledBus);
        Assert.Equivalent(control.State.M68040Fpu, compiled.State.M68040Fpu, strict: true);

        void InstallException(M68kJitCore cpu, FastRamBus bus)
        {
            cpu.State.VectorBaseRegister = FpuVectorTable;
            var cycle = cpu.State.Cycles;
            bus.WriteLong(FpuVectorTable + vector * 4, FpuHandler, ref cycle, M68kBusAccessKind.CpuDataWrite);
            bus.PatchWord(FpuHandler, 0x60FE); // BRA.S to itself.
            cpu.State.M68040Fpu.Fpcr = enabledException ? 0x4000u : 0;
            cpu.State.M68040Fpu.FP[0] = enabledException
                ? ExtF80.FromBits(0x7FFF, 0x8000_0000_0000_0001)
                : ExtF80.FromBits(0x3FFF, 1);
        }
    }

    private static M68kJitCore CreateMappedFpuCpu(FastRamBus bus, bool jit, bool background = false)
    {
        var cpu = CreateMappedCpu(bus, jit, background);
        cpu.State.M68040Mmu.SupervisorRootPointer = RootTable;
        cpu.State.StatusRegister = M68kCpuState.Supervisor;
        cpu.State.SetActiveStackPointer(MappedStack);
        var fpu = cpu.State.M68040Fpu;
        fpu.Fpcr = 0x10; // Round toward zero with extended precision.
        fpu.Fpsr = M68040FpuState.AccruedDivideByZero;
        fpu.FP[0] = ExtF80Math.FromInt32(3);
        fpu.FP[1] = ExtF80Math.FromInt32(1);
        return cpu;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MappedLoopWithDataCacheEnabledMatchesAtEveryCutoff(bool cycleLimit)
    {
        var controlBus = new FastRamBus(mappedFixture: true);
        var compiledBus = new FastRamBus(mappedFixture: true);
        using var control = CreateMappedCpu(controlBus, jit: false);
        using var compiled = CreateMappedCpu(compiledBus, jit: true);
        WarmMappedLoop(control, compiled, warmupLaps: 4);

        for (var split = 1; split <= LoopLength; split++)
        {
            control.State.D[7] = compiled.State.D[7] = uint.MaxValue;
            AssertMappedSlice(control, compiled, split, cycleLimit);
            AssertSameState(control, controlBus, compiled, compiledBus);
            if (split != LoopLength)
            {
                AssertMappedSlice(control, compiled, LoopLength - split, cycleLimit);
                AssertSameState(control, controlBus, compiled, compiledBus);
            }
            Assert.Equal(Code, compiled.State.ProgramCounter);
        }
    }

    [Fact]
    public void BackgroundMappedLoopInstallsAndResumesWithInterpreterParity()
    {
        var controlBus = new FastRamBus(mappedFixture: true);
        var compiledBus = new FastRamBus(mappedFixture: true);
        using var control = CreateMappedCpu(controlBus, jit: false);
        using var compiled = CreateMappedCpu(compiledBus, jit: true, background: true);
        WarmMappedLoop(control, compiled, warmupLaps: 4);

        Assert.True(SpinWait.SpinUntil(() =>
        {
            var deadline = control.State.Cycles + LoopLength;
            Assert.Equal(LoopLength, control.ExecuteInstructions(LoopLength, deadline, new SliceBoundary(true)));
            Assert.Equal(LoopLength, compiled.ExecuteInstructions(LoopLength, deadline, new SliceBoundary(true)));
            return compiled.GetJitStatistics().CompiledInstructions != 0;
        }, TimeSpan.FromSeconds(10)));
        AssertSameState(control, controlBus, compiled, compiledBus);

        AssertMappedSlice(control, compiled, 3, cycleLimit: true);
        AssertSameState(control, controlBus, compiled, compiledBus);
        AssertMappedSlice(control, compiled, LoopLength - 3, cycleLimit: true);
        AssertSameState(control, controlBus, compiled, compiledBus);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SmallMappedLoopCompilesInBackgroundAndMatchesAtEveryCutoff(bool fpu, bool cycleLimit)
    {
        var controlBus = fpu ? new FastRamBus(mappedFixture: true, fpuFixture: true) : CreateCountedDivideBus(signed: true);
        var compiledBus = fpu ? new FastRamBus(mappedFixture: true, fpuFixture: true) : CreateCountedDivideBus(signed: true);
        using var control = fpu ? CreateMappedFpuCpu(controlBus, jit: false) : CreateMappedCpu(controlBus, jit: false);
        using var compiled = fpu ? CreateMappedFpuCpu(compiledBus, jit: true, background: true)
            : CreateMappedCpu(compiledBus, jit: true, background: true);
        var length = fpu ? FpuLoopLength : CountedLoopLength;
        if (!fpu)
        {
            control.State.D[5] = compiled.State.D[5] = 0xFFFF;
            control.State.D[6] = compiled.State.D[6] = 0xFFFF;
            control.State.D[7] = compiled.State.D[7] = 0xABCD_FFFF;
        }

        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var compiler = typeof(M68kJitCore).GetField("_asyncCompiler", fields)!.GetValue(compiled)!;
        var gate = compiler.GetType().GetField("_gate", fields)!.GetValue(compiler)!;
        Task warmup;
        lock (gate)
        {
            // Hold the worker queue across the fourth backedge. Emulation must
            // finish the lap even though the loop cannot be queued yet.
            warmup = Task.Run(() => WarmMappedLoop(control, compiled, length, warmupLaps: 4));
            Assert.True(SpinWait.SpinUntil(() => warmup.IsCompleted, TimeSpan.FromSeconds(10)));
        }
        await warmup;

        var loops = Assert.IsAssignableFrom<IDictionary>(
            typeof(M68kJitCore).GetField("_fastRamLoops", fields)!.GetValue(compiled));
        var loop = loops[Code];
        Assert.NotNull(loop);
        var compilation = Assert.IsAssignableFrom<Task>(
            loop.GetType().GetField("_compilation", fields)!.GetValue(loop));
        Assert.Equal(TaskStatus.Created, compilation.Status);

        var timeout = Stopwatch.StartNew();
        while (!compilation.IsCompleted && timeout.Elapsed < TimeSpan.FromSeconds(10))
        {
            var deadline = control.State.Cycles + length;
            Assert.Equal(length, control.ExecuteInstructions(length, deadline, new SliceBoundary(true)));
            Assert.Equal(length, compiled.ExecuteInstructions(length, deadline, new SliceBoundary(true)));
            AssertParity();
            await Task.Delay(1);
        }
        await compilation.WaitAsync(TimeSpan.FromSeconds(10));

        for (var split = 1; split <= length; split++)
        {
            AssertMappedSlice(control, compiled, split, cycleLimit);
            AssertParity();
            if (split < length)
            {
                AssertMappedSlice(control, compiled, length - split, cycleLimit);
                AssertParity();
            }
        }
        Assert.Equal(Code, compiled.State.ProgramCounter);

        void AssertParity()
        {
            AssertSameState(control, controlBus, compiled, compiledBus);
            if (fpu)
                Assert.Equivalent(control.State.M68040Fpu, compiled.State.M68040Fpu, strict: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStackAtcChangeAtTheDeviceBoundaryFallsBack(bool resume)
    {
        var controlBus = new FastRamBus(mappedFixture: true);
        var compiledBus = new FastRamBus(mappedFixture: true);
        using var control = CreateMappedCpu(controlBus, jit: false);
        using var compiled = CreateMappedCpu(compiledBus, jit: true);
        WarmMappedLoop(control, compiled);
        if (resume)
            AssertMappedSlice(control, compiled, 2, cycleLimit: true); // Inside the first call.

        // The next actual stack write must set M again. A read can fill an ATC
        // entry without setting this bit.
        void InvalidateStack(M68kJitCore cpu, FastRamBus bus)
        {
            var cycle = cpu.State.Cycles;
            var page = MappedStack & ~0xFFFu;
            bus.WriteLong(PageTable + 5 * 4, page | 9, ref cycle, M68kBusAccessKind.CpuDataWrite);
            cpu.State.M68040Mmu.Flush(page, supervisor: false, includeGlobal: true);
            Assert.True(cpu.State.M68040Mmu.TryTranslate(MappedStack - 4, M68kBusAccessKind.CpuDataRead,
                write: false, supervisor: false, address => bus.ReadLong(address, ref cycle, M68kBusAccessKind.CpuDataRead),
                out _, out _, (address, value) => bus.WriteLong(address, value, ref cycle, M68kBusAccessKind.CpuDataWrite)));
        }

        InvalidateStack(control, controlBus);
        var boundary = new SliceBoundary(fixedDeadline: true) { AtBatchEntry = () => InvalidateStack(compiled, compiledBus) };
        var before = compiled.GetJitStatistics().CompiledInstructions;
        var count = resume ? 4 : 2;
        var deadline = control.State.Cycles + count;
        Assert.Equal(count, control.ExecuteInstructions(count, deadline, new SliceBoundary(true)));
        Assert.Equal(count, compiled.ExecuteInstructions(count, deadline, boundary));
        Assert.Null(boundary.AtBatchEntry);
        Assert.Equal(before, compiled.GetJitStatistics().CompiledInstructions);
        AssertSameState(control, controlBus, compiled, compiledBus);
    }

    private static M68kJitCore CreateMappedCpu(FastRamBus bus, bool jit, bool background = false)
    {
        var cpu = background ? M68kJitCore.CreateM68040(bus, enableUncachedFastRamTraces: true)
            : M68kJitCore.CreateM68040ForTesting(bus, enableV2: jit, enableUncachedFastRamTraces: jit);
        cpu.Reset(Code, MappedStack);
        cpu.State.SetUserStackPointer(MappedStack);
        cpu.State.StatusRegister = 0;
        cpu.State.CacheControlRegister = 0x8000_0000;
        cpu.State.M68040Mmu.UserRootPointer = RootTable;
        cpu.State.M68040Mmu.TranslationControl = 0x8000;
        cpu.State.A[0] = MappedOperand;
        cpu.State.A[4] = MappedOperand + 4;
        cpu.State.D[2] = 100;
        return cpu;
    }

    private static void WarmMappedLoop(M68kJitCore control, M68kJitCore compiled, int length = LoopLength, int warmupLaps = 96)
    {
        var count = warmupLaps * length;
        Assert.Equal(count, control.ExecuteInstructions(count, count, new SliceBoundary(true)));
        Assert.Equal(count, compiled.ExecuteInstructions(count, count, new SliceBoundary(true)));
        Assert.Equal(Code, compiled.State.ProgramCounter);
    }

    private static void AssertMappedSlice(M68kJitCore control, M68kJitCore compiled, int count, bool cycleLimit)
    {
        var before = compiled.GetJitStatistics().CompiledInstructions;
        var deadline = control.State.Cycles + (cycleLimit ? count : count + 1);
        var allowance = cycleLimit ? count + 1 : count;
        Assert.Equal(count, control.ExecuteInstructions(allowance, deadline, new SliceBoundary(true)));
        Assert.Equal(count, compiled.ExecuteInstructions(allowance, deadline, new SliceBoundary(true)));
        Assert.Equal(count, compiled.GetJitStatistics().CompiledInstructions - before);
    }

    [Theory]
    [InlineData(M68kBusAccessKind.CpuDataRead, false, 4, false)]
    [InlineData(M68kBusAccessKind.CpuDataRead, false, 4, true)]
    [InlineData(M68kBusAccessKind.CpuDataRead, true, 2, false)]
    [InlineData(M68kBusAccessKind.CpuDataWrite, true, 2, false)]
    [InlineData(M68kBusAccessKind.CpuInstructionFetch, false, 2, false)]
    public void FastRamLoopPreservesFaultsAfterABusMapChange(
        M68kBusAccessKind kind, bool unaligned, int width, bool resume)
    {
        uint stackTop = kind == M68kBusAccessKind.CpuDataWrite ? Stack + 2 : Stack;
        var controlBus = new FastRamBus(stackTop: stackTop);
        var compiledBus = new FastRamBus(stackTop: stackTop);
        using var control = CreateCpu(controlBus, jit: false);
        using var compiled = CreateCpu(compiledBus, jit: true);
        const uint vectors = Code + 0x800;
        const uint handler = Callee + 0x40;
        foreach (var (cpu, bus) in new[] { (control, controlBus), (compiled, compiledBus) })
        {
            cpu.State.VectorBaseRegister = vectors;
            if (kind == M68kBusAccessKind.CpuDataRead && unaligned)
                cpu.State.A[0] = Operand + 2;
            var cycle = cpu.State.Cycles;
            bus.WriteLong(vectors + 8, handler, ref cycle, M68kBusAccessKind.CpuDataWrite);
            bus.PatchWord(handler, 0x4e72); // STOP #$2700
            bus.PatchWord(handler + 2, 0x2700);
        }

        const int warmup = LoopLength * 4;
        Assert.Equal(warmup, control.ExecuteInstructions(warmup, warmup, new SliceBoundary(true)));
        Assert.Equal(warmup, compiled.ExecuteInstructions(warmup, warmup, new SliceBoundary(true)));
        Assert.Equal(Code, control.State.ProgramCounter);
        AssertSameState(control, controlBus, compiled, compiledBus);
        if (!unaligned)
            Assert.True(compiled.Counters.V2BoundLapInstructions > 0, DescribeExecution(compiled));
        if (resume)
        {
            const int count = LoopLength + 2;
            var stopAtCallee = control.State.Cycles + count;
            var partial = new SliceBoundary(true);
            Assert.Equal(count, control.ExecuteInstructions(count, stopAtCallee, new SliceBoundary(true)));
            Assert.Equal(count, compiled.ExecuteInstructions(count, stopAtCallee, partial));
            Assert.Equal(count, partial.LargestBusBatch);
            Assert.Equal(Callee, compiled.State.ProgramCounter);
            AssertSameState(control, controlBus, compiled, compiledBus);
        }

        uint denied = kind switch
        {
            M68kBusAccessKind.CpuInstructionFetch => Callee + 4,
            M68kBusAccessKind.CpuDataWrite => stackTop - 2,
            _ => unaligned ? Operand + 4 : stackTop - 4,
        };
        controlBus.DenyTransfer(denied, width, kind);
        var boundary = new SliceBoundary(true);
        if (unaligned)
            compiledBus.DenyTransfer(denied, width, kind);
        else
            boundary.AtBatchEntry = () => compiledBus.DenyTransfer(denied, width, kind);
        var deadline = control.State.Cycles + LoopLength;
        control.ExecuteInstructions(LoopLength, deadline, new SliceBoundary(true));
        compiled.ExecuteInstructions(LoopLength, deadline, boundary);

        Assert.Null(boundary.AtBatchEntry);
        Assert.Equal(2, control.State.LastExceptionVector);
        Assert.Equal(2, compiled.State.LastExceptionVector);
        Assert.Equal(control.State.LastExceptionStackedProgramCounter, compiled.State.LastExceptionStackedProgramCounter);
        Assert.Equal(control.State.LastExceptionStatusRegister, compiled.State.LastExceptionStatusRegister);
        AssertSameState(control, controlBus, compiled, compiledBus);
    }

    [Fact]
    public void AHotFastRamLoopMatchesTheInterpreterAtTheSameDeadline()
    {
        var controlBus = new FastRamBus();
        var compiledBus = new FastRamBus();
        using var control = CreateCpu(controlBus, jit: false);
        using var compiled = CreateCpu(compiledBus, jit: true);
        AdvanceBoth(control, compiled, LoopLength * 1000);

        Assert.True(compiled.Counters.V2BoundLapInstructions > 0, DescribeExecution(compiled));
        AssertSameState(control, controlBus, compiled, compiledBus);
        var retiredInsideLoop = compiled.Counters.V2BoundLapInstructions;

        // One cycle short of a full iteration. The partial exit includes
        // the last comparison, and must leave the conditional branch intact.
        AdvanceBoth(control, compiled, LoopLength - 1);
        Assert.Equal(retiredInsideLoop, compiled.Counters.V2BoundLapInstructions);
        AssertSameState(control, controlBus, compiled, compiledBus);

        // Repeated partial slices take the ordinary backedge while the
        // already-promoted loop remains bound in the cache.
        for (var slice = 0; slice < 200; slice++)
            AdvanceBoth(control, compiled, LoopLength - 1);
        Assert.Equal(retiredInsideLoop, compiled.Counters.V2BoundLapInstructions);
        AssertSameState(control, controlBus, compiled, compiledBus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APartialIterationUsesTheFixedDeadlineAndPublishesTheActiveStack(bool fixedDeadline)
    {
        var controlBus = new FastRamBus();
        var compiledBus = new FastRamBus();
        using var control = CreateCpu(controlBus, jit: false);
        using var compiled = CreateCpu(compiledBus, jit: true);
        const int warmup = LoopLength * 1000;
        Assert.Equal(warmup, control.ExecuteInstructions(warmup, warmup, new SliceBoundary()));
        Assert.Equal(warmup, compiled.ExecuteInstructions(warmup, warmup, new SliceBoundary(fixedDeadline)));
        var before = compiled.Counters.V2BoundLapInstructions;
        const int count = LoopLength + 2; // Stop after the first BSR in the next iteration.
        var deadline = control.State.Cycles + count;
        var boundary = new SliceBoundary(fixedDeadline);
        Assert.Equal(count, control.ExecuteInstructions(count + 2, deadline, new SliceBoundary()));
        Assert.Equal(count, compiled.ExecuteInstructions(count + 2, deadline, boundary));

        Assert.Equal(fixedDeadline ? count : LoopLength, boundary.LargestBusBatch);
        Assert.Equal(LoopLength, compiled.Counters.V2BoundLapInstructions - before);
        Assert.Equal(Stack - 4, compiled.State.A[7]);
        AssertSameState(control, controlBus, compiled, compiledBus);

        const int remainder = LoopLength - 2;
        deadline += remainder;
        boundary = new SliceBoundary(fixedDeadline);
        Assert.Equal(remainder, control.ExecuteInstructions(remainder + 2, deadline, new SliceBoundary()));
        Assert.Equal(remainder, compiled.ExecuteInstructions(remainder + 2, deadline, boundary));

        if (fixedDeadline)
            Assert.Equal(remainder, boundary.LargestBusBatch);
        Assert.Equal(Stack, compiled.State.A[7]);
        Assert.Equal(LoopLength, compiled.Counters.V2BoundLapInstructions - before);
        AssertSameState(control, controlBus, compiled, compiledBus);
    }

    [Fact]
    public void AChangedReturnAddressIsUsedAfterTheDeviceDeadline()
    {
        var controlBus = new FastRamBus();
        var compiledBus = new FastRamBus();
        using var control = CreateCpu(controlBus, jit: false);
        using var compiled = CreateCpu(compiledBus, jit: true);
        const int firstSlice = LoopLength + 2;
        var boundary = new SliceBoundary(fixedDeadline: true);
        Assert.Equal(firstSlice, control.ExecuteInstructions(firstSlice, firstSlice, new SliceBoundary()));
        Assert.Equal(firstSlice, compiled.ExecuteInstructions(firstSlice, firstSlice, boundary));
        Assert.Equal(firstSlice, boundary.LargestBusBatch);

        // Redirect the next RTS to the start of the loop.
        controlBus.PatchWord(Stack - 2, (ushort)(Code & 0xFFFF));
        compiledBus.PatchWord(Stack - 2, (ushort)(Code & 0xFFFF));
        const int calleeInstructions = 4;
        const int deadline = firstSlice + calleeInstructions;
        Assert.Equal(calleeInstructions, control.ExecuteInstructions(calleeInstructions, deadline, new SliceBoundary()));
        Assert.Equal(calleeInstructions, compiled.ExecuteInstructions(calleeInstructions, deadline, new SliceBoundary(true)));
        Assert.Equal(Code, compiled.State.ProgramCounter);
        Assert.Equal(Stack, compiled.State.A[7]);
        AssertSameState(control, controlBus, compiled, compiledBus);
    }

    [Fact]
    public void WatchedStackAndChangedCodePreventUsingAnOldFastRamLoop()
    {
        var controlBus = new FastRamBus();
        var compiledBus = new FastRamBus();
        using var control = CreateCpu(controlBus, jit: false);
        using var compiled = CreateCpu(compiledBus, jit: true);
        AdvanceBoth(control, compiled, LoopLength * 1000);
        var previouslyBound = compiled.Counters.V2BoundLapInstructions;
        Assert.True(previouslyBound > 0, DescribeExecution(compiled));

        compiledBus.StackObserved = true;
        AdvanceBoth(control, compiled, LoopLength * 3);
        Assert.Equal(previouslyBound, compiled.Counters.V2BoundLapInstructions);
        AssertSameState(control, controlBus, compiled, compiledBus);

        compiledBus.StackObserved = false;
        controlBus.PatchWord(Code, 0x5487); // ADDQ.L #2,D7
        compiledBus.PatchWord(Code, 0x5487);
        AdvanceBoth(control, compiled, LoopLength);
        Assert.Equal(previouslyBound, compiled.Counters.V2BoundLapInstructions);
        AssertSameState(control, controlBus, compiled, compiledBus);

        AdvanceBoth(control, compiled, LoopLength * 2);
        Assert.True(compiled.Counters.V2BoundLapInstructions > previouslyBound, DescribeExecution(compiled));
        AssertSameState(control, controlBus, compiled, compiledBus);
    }

    [Theory]
    [InlineData(0x4280, 0x5280)] // An isolated counter with a repeating state can wrap in a batch.
    [InlineData(0x2007, 0x5280)] // MOVE.L D7,D0 makes the counter observable.
    [InlineData(0x4280, 0x4E71)] // CLR.L preserves the counter's X without the intervening ADDQ.
    [InlineData(0x4280, 0x5281)] // ADDQ.L #1,D1 means the non-counter state does not repeat.
    public void ManyWholeIterationsPreserveRegisterAndFlagStateAtCounterWrap(int finalOperation, int middleOperation)
    {
        var controlBus = new FastRamBus();
        var compiledBus = new FastRamBus();
        foreach (var bus in new[] { controlBus, compiledBus })
        {
            bus.PatchWord(Callee + 2, (ushort)middleOperation);
            bus.PatchWord(Callee + 4, (ushort)finalOperation);
        }
        using var control = CreateCpu(controlBus, jit: false);
        using var compiled = CreateCpu(compiledBus, jit: true);
        AdvanceBoth(control, compiled, LoopLength * 3);
        var previouslyBound = compiled.Counters.V2BoundLapInstructions;

        // Stop at the exact wrap so that a carry that was skipped cannot
        // be overwritten by a later lap.
        AdvanceBoth(control, compiled, LoopLength * 498);
        Assert.True(compiled.Counters.V2BoundLapInstructions > previouslyBound, DescribeExecution(compiled));
        Assert.Equal(0u, compiled.State.D[7]);
        AssertSameState(control, controlBus, compiled, compiledBus);
    }

    [Fact]
    public void AChangeInReadOnlyInputCanEndAPromotedLoop()
    {
        var controlBus = new FastRamBus();
        var compiledBus = new FastRamBus();
        var fallthrough = Code + 2 + CallCount * 4 + 4;
        foreach (var bus in new[] { controlBus, compiledBus })
            bus.PatchWord(fallthrough, 0x60FE); // BRA.S to itself
        using var control = CreateCpu(controlBus, jit: false);
        using var compiled = CreateCpu(compiledBus, jit: true);
        AdvanceBoth(control, compiled, LoopLength * 500);
        var previouslyBound = compiled.Counters.V2BoundLapInstructions;
        var counter = compiled.State.D[7];
        controlBus.PatchWord(Timer + 2, 101);
        compiledBus.PatchWord(Timer + 2, 101);

        AdvanceBoth(control, compiled, LoopLength * 8);
        Assert.Equal(fallthrough, compiled.State.ProgramCounter);
        Assert.Equal(counter + 1, compiled.State.D[7]);
        Assert.Equal(LoopLength, compiled.Counters.V2BoundLapInstructions - previouslyBound);
        AssertSameState(control, controlBus, compiled, compiledBus);
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FusedFastRamEdgeMatchesTheInterpreterAtEveryCutoff(bool cycleLimit)
    {
        var controlBus = new FastRamBus(fusionFixture: true);
        var compiledBus = new FastRamBus(fusionFixture: true);
        using var control = M68kJitCore.CreateM68040ForTesting(controlBus, enableV2: false);
        using var compiled = M68kJitCore.CreateM68040(compiledBus, enableUncachedFastRamTraces: true);
        WarmFusedEdge(compiled);

        for (var split = 1; split <= FusionLapLength; split++)
        {
            ResetFusionCpu(control);
            ResetFusionCpu(compiled);
            ExecuteFusionSlice(control, split, cycleLimit);
            ExecuteFusionSlice(compiled, split, cycleLimit);
            AssertSameState(control, controlBus, compiled, compiledBus);
            if (split < FusionLapLength)
            {
                ExecuteFusionSlice(control, FusionLapLength - split, cycleLimit);
                ExecuteFusionSlice(compiled, FusionLapLength - split, cycleLimit);
                AssertSameState(control, controlBus, compiled, compiledBus);
            }

            Assert.Equal(FusionLapLength, compiled.Counters.PureTraceBatchInstructions);
            Assert.Equal(0, compiled.Counters.V2TraceHandoffExecutions);
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(5, false)]
    [InlineData(5, true)]
    public void ACodeWriteInvalidatesTheFusedInteriorEntry(int split, bool atBatchEntry)
    {
        var controlBus = new FastRamBus(fusionFixture: true);
        var compiledBus = new FastRamBus(fusionFixture: true);
        using var control = M68kJitCore.CreateM68040ForTesting(controlBus, enableV2: false);
        using var compiled = M68kJitCore.CreateM68040(compiledBus, enableUncachedFastRamTraces: true);
        WarmFusedEdge(compiled);
        ResetFusionCpu(control);
        ResetFusionCpu(compiled);

        ExecuteFusionSlice(control, split, cycleLimit: true);
        ExecuteFusionSlice(compiled, split, cycleLimit: true);
        AssertSameState(control, controlBus, compiled, compiledBus);
        var pc = control.State.ProgramCounter;
        const ushort opcode = 0x5681; // ADDQ.L #3,D1
        controlBus.PatchWord(pc, opcode);
        var boundary = new SliceBoundary(fixedDeadline: true);
        if (atBatchEntry)
            boundary.AtBatchEntry = () => compiledBus.PatchWord(pc, opcode);
        else
            compiledBus.PatchWord(pc, opcode);

        ExecuteFusionSlice(control, FusionLapLength - split, cycleLimit: true);
        Assert.Equal(FusionLapLength - split, compiled.ExecuteInstructions(FusionLapLength,
            FusionLapLength, boundary));
        Assert.Null(boundary.AtBatchEntry);
        Assert.True(compiled.GetJitStatistics().Invalidations > 0);
        AssertSameState(control, controlBus, compiled, compiledBus);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FusedFastRamEdgeInvalidatesBothBlocks(bool patchTarget, bool atBatchEntry)
    {
        var controlBus = new FastRamBus(fusionFixture: true);
        var compiledBus = new FastRamBus(fusionFixture: true);
        using var control = M68kJitCore.CreateM68040ForTesting(controlBus, enableV2: false);
        using var compiled = M68kJitCore.CreateM68040(compiledBus, enableUncachedFastRamTraces: true);
        WarmFusedEdge(compiled);
        ResetFusionCpu(control);
        ResetFusionCpu(compiled);

        var pc = patchTarget ? FusionTarget : FusionRoot;
        var opcode = (ushort)(patchTarget ? 0x5681 : 0x5480);
        controlBus.PatchWord(pc, opcode);
        var boundary = new SliceBoundary(fixedDeadline: true);
        if (atBatchEntry)
            boundary.AtBatchEntry = () => compiledBus.PatchWord(pc, opcode);
        else
            compiledBus.PatchWord(pc, opcode);

        ExecuteFusionSlice(control, FusionLapLength, cycleLimit: true);
        Assert.Equal(FusionLapLength, compiled.ExecuteInstructions(FusionLapLength,
            FusionLapLength, boundary));
        Assert.Null(boundary.AtBatchEntry);
        Assert.True(compiled.GetJitStatistics().Invalidations > 0);
        AssertSameState(control, controlBus, compiled, compiledBus);
    }

    private static void WarmFusedEdge(M68kJitCore cpu)
    {
        ResetFusionCpu(cpu);
        var boundary = new SliceBoundary(fixedDeadline: true);
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var before = cpu.GetJitStatistics().CompiledInstructions;
            var handoffs = cpu.Counters.V2TraceHandoffExecutions;
            for (var lap = 0; lap < 64; lap++)
                Assert.Equal(FusionLapLength, cpu.ExecuteInstructions(FusionLapLength,
                    cpu.State.Cycles + FusionLapLength, boundary));
            if (cpu.Counters.V2TierPromotions > 0 &&
                cpu.GetJitStatistics().CompiledInstructions - before == 64 * FusionLapLength &&
                cpu.Counters.V2TraceHandoffExecutions == handoffs)
                return;
            Thread.Sleep(2);
        }
        Assert.Fail("The hot source should retire both blocks in one compiled trace. " + DescribeExecution(cpu));
    }

    private static void ResetFusionCpu(M68kJitCore cpu)
    {
        cpu.ResetForBenchmark(FusionRoot, Stack);
        cpu.State.D[0] = uint.MaxValue;
        cpu.State.D[1] = 0x80000000;
        cpu.State.D[2] = 0x7FFFFFFF;
        cpu.State.StatusRegister = 0x2710;
    }

    private static void ExecuteFusionSlice(M68kJitCore cpu, int instructions, bool cycleLimit)
    {
        var allowance = instructions + (cycleLimit ? 1 : 0);
        var deadline = cpu.State.Cycles + instructions + (cycleLimit ? 0 : 1);
        Assert.Equal(instructions, cpu.ExecuteInstructions(allowance, deadline, new SliceBoundary(true)));
    }

    private static M68kJitCore CreateCpu(FastRamBus bus, bool jit)
    {
        var cpu = M68kJitCore.CreateM68040ForTesting(bus, enableV2: jit, enableUncachedFastRamTraces: jit);
        cpu.Reset(Code, bus.StackTop);
        cpu.State.A[0] = Operand;
        cpu.State.A[4] = Timer;
        cpu.State.D[2] = 100;
        cpu.State.D[7] = uint.MaxValue - 500;
        return cpu;
    }

    private static void AdvanceBoth(M68kJitCore control, M68kJitCore compiled, int count)
    {
        var deadline = control.State.Cycles + count;
        Assert.Equal(count, control.ExecuteInstructions(count, deadline, new SliceBoundary()));
        Assert.Equal(count, compiled.ExecuteInstructions(count, deadline, new SliceBoundary()));
    }

    private static string DescribeExecution(M68kJitCore cpu)
    {
        var counters = cpu.Counters;
        return $"PC {cpu.State.ProgramCounter:X8} D7 {cpu.State.D[7]:X8}, " +
            $"V2 bus batches {counters.V2BusAccessBatchExecutions}, " +
            $"pure batches {counters.PureTraceBatchExecutions}, handoffs {counters.V2TraceHandoffExecutions}.";
    }

    private static void AssertSameState(
        M68kJitCore control, FastRamBus controlBus, M68kJitCore compiled, FastRamBus compiledBus)
    {
        Assert.Equal(control.State.ProgramCounter, compiled.State.ProgramCounter);
        Assert.Equal(control.State.LastInstructionProgramCounter, compiled.State.LastInstructionProgramCounter);
        Assert.Equal(control.State.LastOpcode, compiled.State.LastOpcode);
        Assert.Equal(control.State.Cycles, compiled.State.Cycles);
        Assert.Equal(control.State.StatusRegister, compiled.State.StatusRegister);
        Assert.Equal(control.State.D, compiled.State.D);
        Assert.Equal(control.State.A, compiled.State.A);
        Assert.Equal(control.State.InterruptStackPointer, compiled.State.InterruptStackPointer);
        Assert.Equal(control.State.UserStackPointer, compiled.State.UserStackPointer);
        Assert.Equal(control.State.MasterStackPointer, compiled.State.MasterStackPointer);
        Assert.Equal(controlBus.Memory, compiledBus.Memory);
    }

    private sealed class SliceBoundary(bool fixedDeadline = false) :
        IM68kBusAccessTraceBatchBoundary, IM68kPureCpuTraceBatchBoundary
    {
        public bool PreservesBusDeadlineOnEarlyReturn => fixedDeadline;
        internal int LargestBusBatch { get; private set; }
        internal Action? AtBatchEntry { get; set; }

        public bool BeforeInstruction() => true;
        public void AfterInstruction(long previousCycle, long currentCycle) { }
        public bool TryBeginBusAccessTraceBatch(M68kCpuState state, long target, out long deadline)
        {
            var onEntry = AtBatchEntry;
            AtBatchEntry = null;
            onEntry?.Invoke();
            deadline = target;
            return deadline > state.Cycles;
        }

        public void AfterBusAccessTraceBatch(long previousCycle, long currentCycle, int instructionCount)
            => LargestBusBatch = Math.Max(LargestBusBatch, instructionCount);
        public bool TryBeginPureCpuTraceBatch(M68kCpuState state, long target, out long deadline)
            => TryBeginBusAccessTraceBatch(state, target, out deadline);
        public void AfterPureCpuTraceBatch(long previousCycle, long currentCycle, int instructionCount) { }
    }

    private sealed class FastRamBus
        : IM68kBus, IM68kCodeReader, IM68kJitBus, IM68kJitFastMemoryBus, IM68kStablePhysicalAddressMap
    {
        internal byte[] Memory { get; }
        private readonly uint _stack;
        private (uint Address, int Width, M68kBusAccessKind Kind)? _denied;
        internal uint StackTop => _stack;
        public uint CpuPhysicalAddressMapGeneration { get; private set; }

        internal void DenyTransfer(uint address, int width, M68kBusAccessKind kind)
        {
            _denied = (address, width, kind);
            CpuPhysicalAddressMapGeneration++;
        }

        public bool IsCpuPhysicalAddressMapped(uint address, int byteCount, M68kBusAccessKind kind)
            => _denied is not { } denied || kind != denied.Kind ||
                unchecked(denied.Address - address) >= (uint)byteCount ||
                (byteCount != denied.Width && byteCount < 256);
        internal bool StackObserved { get; set; }
        private readonly uint[] _generations = new uint[16];
        public event Action<uint, int>? JitCodeRangeWritten;

        internal FastRamBus(bool fusionFixture = false, bool mappedFixture = false, uint stackTop = Stack, bool fpuFixture = false)
        {
            Memory = new byte[mappedFixture ? 0x6000 : 0x1000];
            _stack = mappedFixture ? MappedStack : stackTop;
            if (mappedFixture)
            {
                BinaryPrimitives.WriteUInt32BigEndian(At(RootTable, 4), PointerTable | 2);
                BinaryPrimitives.WriteUInt32BigEndian(At(PointerTable + ((Code >> 18) & 127) * 4, 4), PageTable | 2);
                foreach (var page in new uint[] { 0, 4, 5 })
                    BinaryPrimitives.WriteUInt32BigEndian(At(PageTable + page * 4, 4), (Code + (page << 12)) | 0x21);
            }
            if (fusionFixture)
            {
                PatchWord(FusionRoot, 0x5280); // ADDQ.L #1,D0
                PatchWord(FusionRoot + 2, 0xD280); // ADD.L D0,D1
                PatchWord(FusionRoot + 4, 0xB382); // EOR.L D1,D2
                PatchWord(FusionRoot + 6, 0x6000); // BRA.W FusionTarget
                PatchWord(FusionRoot + 8, unchecked((ushort)(FusionTarget - (FusionRoot + 8))));
                PatchWord(FusionTarget, 0x5481); // ADDQ.L #2,D1
                PatchWord(FusionTarget + 2, 0xB181); // EOR.L D0,D1
                PatchWord(FusionTarget + 4, 0x5282); // ADDQ.L #1,D2
                PatchWord(FusionTarget + 6, 0x6000); // BRA.W FusionRoot
                PatchWord(FusionTarget + 8, (ushort)(FusionRoot - (FusionTarget + 8)));
                return;
            }

            PatchWord(Code, 0x5287); // ADDQ.L #1,D7
            var pc = Code + 2;
            if (fpuFixture)
            {
                for (var pair = 0; pair < FpuPairs; pair++, pc += 8)
                {
                    PatchWord(pc, 0xF200);
                    PatchWord(pc + 2, (ushort)((pair % 3) switch
                    {
                        1 => 0x00A2, // FADD.X FP0,FP1
                        2 => 0x00A8, // FSUB.X FP0,FP1
                        _ => 0x0080  // FMOVE.X FP0,FP1
                    }));
                    PatchWord(pc + 4, 0xF280); // FBF.W
                    PatchWord(pc + 6, 0);
                }
                PatchWord(pc, 0xB494); // CMP.L (A4),D2
                PatchWord(pc + 2, 0x6E00); // BGT.W Code
                PatchWord(pc + 4, unchecked((ushort)(Code - (pc + 4))));
                return;
            }
            for (var call = 0; call < CallCount; call++, pc += 4)
            {
                PatchWord(pc, 0x6100); // BSR.W Callee
                PatchWord(pc + 2, (ushort)(Callee - (pc + 2)));
            }
            PatchWord(pc, 0xB494); // CMP.L (A4),D2
            PatchWord(pc + 2, (ushort)(0x6E00 | ((Code - (pc + 4)) & 0xFF))); // BGT.S Code
            PatchWord(Callee, 0x2010); // MOVE.L (A0),D0
            PatchWord(Callee + 2, 0x5280); // ADDQ.L #1,D0
            PatchWord(Callee + 4, 0x4280); // CLR.L D0
            PatchWord(Callee + 6, 0x4E75); // RTS
            BinaryPrimitives.WriteUInt32BigEndian(At(mappedFixture ? MappedOperand : Operand, 4), uint.MaxValue);
        }

        private Span<byte> At(uint address, int size) => Memory.AsSpan((int)(address - Code), size);

        internal void PatchWord(uint address, ushort value)
        {
            BinaryPrimitives.WriteUInt16BigEndian(At(address, 2), value);
            CompleteJitZeroWaitWrite(address, 2);
        }

        public byte ReadByte(uint address, ref long cycle, M68kBusAccessKind kind) => At(address, 1)[0];
        public ushort ReadWord(uint address, ref long cycle, M68kBusAccessKind kind) => ReadJitCodeWord(address);
        public uint ReadLong(uint address, ref long cycle, M68kBusAccessKind kind)
            => BinaryPrimitives.ReadUInt32BigEndian(At(address, 4));

        public void WriteByte(uint address, byte value, ref long cycle, M68kBusAccessKind kind)
        {
            At(address, 1)[0] = value;
            CompleteJitZeroWaitWrite(address, 1);
        }

        public void WriteWord(uint address, ushort value, ref long cycle, M68kBusAccessKind kind)
            => PatchWord(address, value);

        public void WriteLong(uint address, uint value, ref long cycle, M68kBusAccessKind kind)
        {
            BinaryPrimitives.WriteUInt32BigEndian(At(address, 4), value);
            CompleteJitZeroWaitWrite(address, 4);
        }

        public void ResetExternalDevices(long cycle) { }
        public bool IsJitCodeAddress(uint address, int size, M68kBusAccessKind kind)
            => address >= Code && (ulong)address + (uint)size <= Code + 0x200;
        public bool IsJitReadOnlyCodeAddress(uint address, int size, M68kBusAccessKind kind) => false;
        public ushort ReadJitCodeWord(uint address) => BinaryPrimitives.ReadUInt16BigEndian(At(address, 2));
        public ushort ReadHostWord(uint address) => ReadJitCodeWord(address);
        public uint GetJitCodePageGeneration(uint address) => _generations[(address - Code) >> 8];
        public bool JitCodeRangeGenerationMatches(uint address, int size, uint first, uint last)
            => first == GetJitCodePageGeneration(address) && last == GetJitCodePageGeneration(address + (uint)size - 1);

        public bool TryCaptureJitCodeSnapshot(uint address, int size, out M68kJitCodeSnapshot snapshot)
        {
            var length = Math.Min(size, 256 - (int)(address & 255)) & ~1;
            if (length <= 0 || !IsJitCodeAddress(address, length, M68kBusAccessKind.CpuInstructionFetch))
            {
                snapshot = default;
                return false;
            }

            snapshot = new(address, At(address, length).ToArray(),
                new M68kCodeGenerationStamp([address & ~255u], [GetJitCodePageGeneration(address)]), []);
            return true;
        }

        public bool TryReadJitZeroWaitMemory(uint address, M68kOperandSize size, out uint value)
        {
            if (!TryGetJitZeroWaitReadMemory(address, (int)size, out _, out _, out _))
            {
                value = 0;
                return false;
            }

            value = size switch
            {
                M68kOperandSize.Byte => At(address, 1)[0],
                M68kOperandSize.Word => ReadJitCodeWord(address),
                _ => BinaryPrimitives.ReadUInt32BigEndian(At(address, 4))
            };
            return true;
        }

        public bool TryWriteJitZeroWaitMemory(uint address, uint value, M68kOperandSize size) => false;

        public bool TryGetJitZeroWaitReadMemory(
            uint address, int size, out byte[] memory, out int offset, out M68kJitMemoryKind kind)
        {
            memory = Memory;
            offset = (int)(address - Code);
            kind = M68kJitMemoryKind.FastRam;
            return size > 0 && address >= Code && (ulong)address + (uint)size <= Code + (uint)Memory.Length;
        }

        public bool TryGetJitZeroWaitWriteMemory(
            uint address, int size, out byte[] memory, out int offset, out M68kJitMemoryKind kind)
            => TryGetJitZeroWaitReadMemory(address, size, out memory, out offset, out kind);

        public bool CanBindUnwatchedFastRam => true;

        public bool TryGetJitUnwatchedFastRam(uint address, int size, out byte[] memory, out int offset)
        {
            var mapped = TryGetJitZeroWaitWriteMemory(address, size, out memory, out offset, out _);
            return mapped && !StackObserved && address >= _stack - 32 && (ulong)address + (uint)size <= _stack;
        }

        public void CompleteJitZeroWaitWrite(uint address, int size)
        {
            if (!IsJitCodeAddress(address, size, M68kBusAccessKind.CpuDataWrite))
                return;
            _generations[(address - Code) >> 8]++;
            JitCodeRangeWritten?.Invoke(address, size);
        }
    }
}
