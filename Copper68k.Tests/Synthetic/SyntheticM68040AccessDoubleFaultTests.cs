using Copper68k;
using CopperFloat;
using Xunit.Abstractions;

namespace Copper68k.Tests.Synthetic;

// MC68040UM 7.6.3, 8.2.1: faults while stacking or fetching the access-error
// vector halt until external reset. The partially constructed frame is opaque;
// its write ordering/SP are not hardware-qualified by this semantic fixture.
public sealed class SyntheticM68040AccessDoubleFaultTests(ITestOutputHelper output)
{
    private const uint Handler = 0x9020;
    private static readonly ushort[] Traces = [0, 0x8000, 0x4000]; // C000 is undefined.

    [Theory]
    [InlineData(false, 0)] [InlineData(true, 0)]
    [InlineData(false, 1)] [InlineData(true, 1)]
    [InlineData(false, 2)] [InlineData(true, 2)]
    public void CompiledLongwordFaultKeepsFormat7AndRetiredInstructions(bool v2, int form)
    {
        bool write = form != 0;
        bool memorySource = form == 2;
        var memory = new FaultBus();
        memory.Initialize(0x2000, 0x72ff, 2); // MOVEQ #-1,D1
        memory.Initialize(0x2002, form switch
        {
            0 => 0x2010u, // MOVE.L (A0),D0
            1 => 0x20c0u, // MOVE.L D0,(A0)+
            _ => 0x20d9u, // MOVE.L (A1)+,(A0)+
        }, 2);
        memory.Initialize(0x2004, 0x60fa, 2);
        memory.Initialize(8, Handler, 4);
        memory.Initialize(Handler, 0x4e73, 2);
        var bus = new ImmutableCodeBus(memory, loopEnd: 0x2006);
        using var cpu = M68kJitCore.CreateM68040ForTesting(bus, v2);
        cpu.Reset(0x2000, 0x4700);
        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.A[0] = 0x4200;
        cpu.State.A[1] = 0x6200;
        for (var n = 0; n < 150; n++)
            cpu.ExecuteInstructions(3, cpu.State.Cycles + 1000, new Boundary());

        cpu.ResetForBenchmark(0x2000, 0x4700);
        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.A[0] = 0x4200;
        cpu.State.A[1] = 0x6200;
        cpu.State.D[0] = 0x12345678;
        cpu.State.D[1] = 0;
        cpu.State.StatusRegister = (ushort)(M68kCpuState.ResetStatusRegister | 0x10);
        memory.Initialize(0x6200, 0x89abcdef, 4);
        memory.Accesses.Clear();
        var sequence = cpu.State.ExceptionSequence;
        var fallbackInstructions = cpu.Counters.FallbackInstructions;
        var v2Hits = cpu.Counters.V2TraceHits;
        var sideExits = cpu.Counters.SideExits;
        var boundary = new Boundary(() => cpu.State.ExceptionSequence == sequence);
        memory.Arm(0x4200, write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead);

        var executed = cpu.ExecuteInstructions(2, cpu.State.Cycles + 1000, boundary);

        Assert.Equal(fallbackInstructions, cpu.Counters.FallbackInstructions);
        Assert.Equal(v2, cpu.Counters.V2TraceHits > v2Hits);
        Assert.True(cpu.Counters.SideExits > sideExits);
        Assert.Equal(Handler, cpu.State.ProgramCounter);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Single(memory.Rejected);
        var frame = cpu.State.A[7];
        Assert.True(memory.Peek(frame + 6, 2) == 0x7008 && executed == 2 &&
                    boundary.Instructions == 2 && cpu.State.D[1] == uint.MaxValue,
            $"frame={memory.Peek(frame + 6, 2):X4} executed={executed} callbacks={boundary.Instructions} D1={cpu.State.D[1]:X8}");
        Assert.Equal(write ? 0x2004u : 0x2002u, memory.Peek(frame + 2, 4));
        Assert.Equal(write ? (memorySource ? 0x18u : 0x10u) : 0x18u, memory.Peek(frame, 2) & 0x1f);
        Assert.Equal(write ? 0x0005u : 0x0105u, memory.Peek(frame + 12, 2));
        Assert.Equal(0x4200u, memory.Peek(frame + 20, 4));
        Assert.Equal(write ? 0x4204u : 0x4200u, cpu.State.A[0]);
        Assert.Equal(memorySource ? 0x6204u : 0x6200u, cpu.State.A[1]);
        Assert.Equal(memorySource ? 1 : 0, memory.Accesses.Count(a => !a.Write && a.Address == 0x6200));
        if (write)
        {
            Assert.Equal(0x85u, memory.Peek(frame + 18, 2));
            Assert.Equal(0x4200u, memory.Peek(frame + 40, 4));
            Assert.Equal(memorySource ? 0x89abcdefu : 0x12345678u, memory.Peek(frame + 44, 4));
        }
        Execute(cpu);
        Assert.Equal(write ? 0x2004u : 0x2002u, cpu.State.ProgramCounter);
        Assert.Equal(0x4700u, cpu.State.A[7]);
        Assert.Equal(memorySource ? 1 : 0, memory.Accesses.Count(a => !a.Write && a.Address == 0x6200));
    }

    [Theory]
    [InlineData(false, false)] [InlineData(true, false)]
    [InlineData(false, true)] [InlineData(true, true)]
    public void CompiledMovemLongFaultKeepsContinuationAndAcceptedTransfers(bool v2, bool write)
    {
        var memory = new FaultBus();
        memory.Initialize(0x2000, 0x72ff, 2); // MOVEQ #-1,D1
        memory.Initialize(0x2002, write ? 0x48e0u : 0x4cd0u, 2);
        memory.Initialize(0x2004, write ? 0xa000u : 0x0300u, 2); // D0/D2,-(A0) or (A0),A0-A1
        memory.Initialize(0x2006, 0x60f8, 2);
        memory.Initialize(8, Handler, 4);
        memory.Initialize(Handler, 0x4e73, 2);
        memory.Initialize(0x4200, 0x4200, 4);
        using var cpu = M68kJitCore.CreateM68040ForTesting(new ImmutableCodeBus(memory, 0x2008), v2);
        cpu.Reset(0x2000, 0x4700);
        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.A[0] = write ? 0x4208u : 0x4200u;
        for (var n = 0; n < 150; n++)
            cpu.ExecuteInstructions(3, cpu.State.Cycles + 1000, new Boundary());

        cpu.ResetForBenchmark(0x2000, 0x4700);
        cpu.State.CacheControlRegister = 0x8000;
        var effectiveAddress = write ? 0x4208u : 0x4200u;
        var faultAddress = write ? 0x4200u : 0x4204u;
        cpu.State.A[0] = effectiveAddress;
        cpu.State.A[1] = 0x6100;
        cpu.State.D[0] = 0x12345678;
        cpu.State.D[1] = 0;
        cpu.State.D[2] = 0x87654321;
        memory.Initialize(0x4200, 0x6200, 4);
        memory.Initialize(0x4204, 0xcafebabe, 4);
        memory.Accesses.Clear();
        var sequence = cpu.State.ExceptionSequence;
        var fallbacks = cpu.Counters.FallbackInstructions;
        var v2Hits = cpu.Counters.V2TraceHits;
        var boundary = new Boundary(() => cpu.State.ExceptionSequence == sequence);
        memory.Arm(faultAddress, write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead);

        var executed = cpu.ExecuteInstructions(2, cpu.State.Cycles + 1000, boundary);

        Assert.Equal(fallbacks, cpu.Counters.FallbackInstructions);
        Assert.Equal(v2, cpu.Counters.V2TraceHits > v2Hits);
        Assert.Equal(Handler, cpu.State.ProgramCounter);
        Assert.Single(memory.Rejected);
        Assert.Equal(write ? effectiveAddress : 0x6200u, cpu.State.A[0]);
        Assert.Equal(0x6100u, cpu.State.A[1]);
        Assert.Equal(write ? 0x87654321u : 0xcafebabeu, memory.Peek(0x4204, 4));
        Assert.Equal(0x6200u, memory.Peek(0x4200, 4));
        uint acceptedAddress = write ? 0x4204u : 0x4200u;
        Assert.Single(memory.Accesses.Where(access => access.Address == acceptedAddress && access.Write == write));
        var frame = cpu.State.A[7];
        Assert.True(memory.Peek(frame + 6, 2) == 0x7008 && executed == 2 &&
                    boundary.Instructions == 2 && cpu.State.D[1] == uint.MaxValue,
            $"frame={memory.Peek(frame + 6, 2):X4} executed={executed} callbacks={boundary.Instructions} D1={cpu.State.D[1]:X8}");
        Assert.Equal(0x2002u, memory.Peek(frame + 2, 4));
        Assert.Equal(effectiveAddress, memory.Peek(frame + 8, 4));
        Assert.Equal(write ? 0x1005u : 0x1105u, memory.Peek(frame + 12, 2));
        Assert.Equal(faultAddress, memory.Peek(frame + 20, 4));
        Assert.Equal(write ? 0x85u : 0u, memory.Peek(frame + 18, 2));
        if (write)
        {
            Assert.Equal(faultAddress, memory.Peek(frame + 40, 4));
            Assert.Equal(0x12345678u, memory.Peek(frame + 44, 4));
            memory.Initialize(faultAddress, memory.Peek(frame + 44, 4), 4); // Software completes WB1.
        }
        Execute(cpu); // RTE
        Assert.Equal(0x2002u, cpu.State.ProgramCounter);
        Execute(cpu); // Continue from the EA in the frame, even after a load to A0.
        Assert.Equal(0x2006u, cpu.State.ProgramCounter);
        Assert.Equal(0x4700u, cpu.State.A[7]);
        Assert.Equal(write ? 0x4200u : 0x6200u, cpu.State.A[0]);
        Assert.Equal(write ? 0x6100u : 0xcafebabeu, cpu.State.A[1]);
        Assert.Equal(write ? 0x12345678u : 0x6200u, memory.Peek(0x4200, 4));
    }

    [Theory]
    [InlineData(false, 0xd098, false)] [InlineData(true, 0xd098, false)] // ADD.L (A0)+,D0
    [InlineData(false, 0xb198, false)] [InlineData(true, 0xb198, false)] // EOR.L D0,(A0)+
    [InlineData(false, 0x2018, false)] [InlineData(true, 0x2018, false)] // MOVE.L (A0)+,D0
    [InlineData(false, 0x2020, false)] [InlineData(true, 0x2020, false)] // MOVE.L -(A0),D0
    [InlineData(false, 0xb388, false)] // CMPM.L (A0)+,(A1)+, first read
    [InlineData(false, 0xb388, true)] // CMPM.L (A0)+,(A1)+, second read
    [InlineData(false, 0xb188, true)] // CMPM.L (A0)+,(A0)+, second read
    public void CompiledLongReadFaultKeepsFormat7AndRestartsTheOperand(bool v2, ushort opcode, bool secondOperand)
    {
        var memory = new FaultBus();
        memory.Initialize(0x2000, 0x72ff, 2); // MOVEQ #-1,D1
        memory.Initialize(0x2002, opcode, 2);
        memory.Initialize(0x2004, 0x60fa, 2);
        memory.Initialize(8, Handler, 4);
        memory.Initialize(Handler, 0x4e73, 2);
        using var cpu = M68kJitCore.CreateM68040ForTesting(new ImmutableCodeBus(memory, 0x2006), v2);
        cpu.Reset(0x2000, 0x4700);
        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.A[0] = 0x4200;
        cpu.State.A[1] = 0x6200;
        for (var n = 0; n < 150; n++)
            cpu.ExecuteInstructions(3, cpu.State.Cycles + 1000, new Boundary());

        cpu.ResetForBenchmark(0x2000, 0x4700);
        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.StatusRegister = (ushort)(M68kCpuState.ResetStatusRegister | 0x10);
        cpu.State.A[0] = 0x4200;
        cpu.State.A[1] = 0x6200;
        var originalA0 = opcode == 0x2020 ? 0x4204u : 0x4200u;
        cpu.State.A[0] = originalA0;
        cpu.State.D[0] = 0x12345678;
        cpu.State.D[1] = 0;
        memory.Initialize(0x4200, 0x01020304, 4);
        memory.Accesses.Clear();
        var sequence = cpu.State.ExceptionSequence;
        var fallbacks = cpu.Counters.FallbackInstructions;
        var v2Hits = cpu.Counters.V2TraceHits;
        var boundary = new Boundary(() => cpu.State.ExceptionSequence == sequence);
        bool sameRegister = opcode == 0xb188;
        uint destination = sameRegister ? 0x4204u : 0x6200u;
        memory.Initialize(destination, 0x01020304, 4);
        uint faultAddress = secondOperand ? destination : 0x4200u;
        memory.Arm(faultAddress, M68kBusAccessKind.CpuDataRead);

        var executed = cpu.ExecuteInstructions(2, cpu.State.Cycles + 1000, boundary);

        Assert.Equal(fallbacks, cpu.Counters.FallbackInstructions);
        Assert.Equal(v2, cpu.Counters.V2TraceHits > v2Hits);
        Assert.Equal(Handler, cpu.State.ProgramCounter);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Single(memory.Rejected);
        uint frame = cpu.State.A[7];
        Assert.True(memory.Peek(frame + 6, 2) == 0x7008 && executed == 2 && boundary.Instructions == 2 &&
                    cpu.State.A[0] == originalA0 && cpu.State.A[1] == 0x6200u,
            $"frame={memory.Peek(frame + 6, 2):X4} executed={executed} callbacks={boundary.Instructions} A0={cpu.State.A[0]:X8} A1={cpu.State.A[1]:X8}");
        Assert.Equal(uint.MaxValue, cpu.State.D[1]);
        Assert.Equal(0x12345678u, cpu.State.D[0]);
        Assert.Equal(0x18u, memory.Peek(frame, 2) & 0x1f);
        Assert.Equal(0x2002u, memory.Peek(frame + 2, 4));
        Assert.Equal(0x0105u, memory.Peek(frame + 12, 2));
        Assert.Equal(faultAddress, memory.Peek(frame + 20, 4));
        Assert.Equal(secondOperand ? 1 : 0, memory.Accesses.Count(access => !access.Write && access.Address == 0x4200));
        Assert.DoesNotContain(memory.Accesses, access => access.Write && access.Address is 0x4200 or 0x6200);

        if (opcode == 0x2020)
        {
            cpu.ExecuteInstruction(); // RTE
            Assert.Equal(0x2002u, cpu.State.ProgramCounter);
            cpu.ExecuteInstruction();
            Assert.Equal(0x2004u, cpu.State.ProgramCounter);
            Assert.Equal(0x4200u, cpu.State.A[0]);
            Assert.Equal(0x01020304u, cpu.State.D[0]);
        }

        if (opcode is 0xb388 or 0xb188)
        {
            cpu.ExecuteInstruction(); // RTE
            Assert.Equal(0x2002u, cpu.State.ProgramCounter);
            cpu.ExecuteInstruction();
            Assert.Equal(0x2004u, cpu.State.ProgramCounter);
            Assert.Equal(sameRegister ? 0x4208u : 0x4204u, cpu.State.A[0]);
            Assert.Equal(sameRegister ? 0x6200u : 0x6204u, cpu.State.A[1]);
            Assert.Equal(0x14, cpu.State.StatusRegister & 0x1f);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WarmM68040JitPreservesPostincrementMoveLongWritebackAfterDestinationPageFault(bool v2)
    {
        const uint stack = 0x4700;
        const uint value = 0x12345678;
        var memory = new FaultBus();
        memory.Initialize(0x2000, 0x22d8, 2); // MOVE.L (A0)+,(A1)+
        memory.Initialize(0x2002, 0x60fc, 2); // BRA.S $2000
        memory.Initialize(8, Handler, 4);
        memory.Initialize(Handler, 0x246f0020, 4); // MOVEA.L 32(A7),A2
        memory.Initialize(Handler + 4, 0x24af0024, 4); // MOVE.L 36(A7),(A2)
        memory.Initialize(Handler + 8, 0x4e73, 2); // RTE
        memory.Initialize(0x4000, 0x4202, 4);
        memory.Initialize(0x4200, 0x4402, 4);
        memory.Initialize(0x4400, 1, 4); // Vector table
        memory.Initialize(0x4410, 0x4001, 4); // Supervisor stack
        memory.Initialize(0x4414, 0xb001, 4); // MOVE source
        memory.Initialize(0x4418, 0xc001, 4); // MOVE destination
        using var cpu = M68kJitCore.CreateM68040ForTesting(new ImmutableCodeBus(memory), enableV2: v2);
        cpu.Reset(0x2000, stack);
        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.A[0] = 0x5000;
        cpu.State.A[1] = 0x6000;
        for (var n = 0; n < 150; n++)
            cpu.ExecuteInstructions(2, cpu.State.Cycles + 1000, new Boundary());
        Assert.True(cpu.Counters.TraceHits > 0);
        Assert.Equal(v2, cpu.Counters.V2TraceHits > 0);
        cpu.State.ProgramCounter = 0x2000;
        cpu.State.A[0] = 0x5000;
        cpu.State.A[1] = 0x6000;
        memory.Initialize(0xb000, value, 4);
        memory.Initialize(0x4418, 0, 4);
        cpu.State.M68040Mmu.SupervisorRootPointer = 0x4000;
        cpu.State.M68040Mmu.InstructionTransparentTranslation0 = 0xa000;
        cpu.State.M68040Mmu.TranslationControl = 0x8000;
        var fallbacks = cpu.Counters.FallbackInstructions;

        cpu.ExecuteInstruction();

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(Handler, cpu.State.ProgramCounter);
        Assert.True(cpu.Counters.FallbackInstructions > fallbacks);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, memory.Peek(frame + 6, 2));
        Assert.Equal(0x2002u, memory.Peek(frame + 2, 4));
        Assert.Equal(0x85u, memory.Peek(frame + 16, 2));
        Assert.Equal(0x6000u, memory.Peek(frame + 20, 4));
        Assert.Equal(0x6000u, memory.Peek(frame + 32, 4));
        Assert.Equal(value, memory.Peek(frame + 36, 4));
        Assert.Equal(0x5004u, cpu.State.A[0]);
        Assert.Equal(0x6004u, cpu.State.A[1]);

        memory.Initialize(0x4418, 0xc001, 4);
        cpu.State.M68040Mmu.Flush();
        cpu.ExecuteInstruction(); // Read WB2A.
        cpu.ExecuteInstruction(); // Complete WB2.
        cpu.ExecuteInstruction(); // RTE.
        Assert.Equal(0x2002u, cpu.State.ProgramCounter);
        Assert.Equal(0x5004u, cpu.State.A[0]);
        Assert.Equal(0x6004u, cpu.State.A[1]);
        Assert.Equal(value, memory.Peek(0xc000, 4));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true,  false)]
    [InlineData(true,  true)]
    public void CompiledMisalignedM68040LongwordReportsTheFailedBusFragment(bool v2, bool write)
    {
        const uint address = 0x4201;
        const uint value = 0x12345678;
        var memory = new FaultBus();
        memory.Initialize(0x2000, write ? 0x2080u : 0x2010u, 2); // MOVE.L D0,(A0) or (A0),D0.
        memory.Initialize(0x2002, 0x60fc, 2);
        memory.Initialize(8, Handler, 4);
        memory.Initialize(Handler, 0x4e73, 2);
        using var cpu = M68kJitCore.CreateM68040ForTesting(new ImmutableCodeBus(memory), enableV2: v2);
        cpu.Reset(0x2000, 0x4700);
        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.A[0] = address;
        for (var n = 0; n < 150; n++)
            cpu.ExecuteInstructions(2, cpu.State.Cycles + 1000, new Boundary());

        cpu.ResetForBenchmark(0x2000, 0x4700);
        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.A[0] = address;
        cpu.State.D[0] = write ? value : 0x89abcdefu;
        memory.Initialize(address, write ? 0u : value, 4);
        memory.Accesses.Clear();
        var kind = write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead;
        memory.Arm(address + 1, kind);
        var fallbacks = cpu.Counters.FallbackInstructions;
        var v2Hits = cpu.Counters.V2TraceHits;

        Execute(cpu);

        Assert.Equal(Handler, cpu.State.ProgramCounter);
        Assert.Equal(fallbacks, cpu.Counters.FallbackInstructions);
        Assert.Equal(v2, cpu.Counters.V2TraceHits > v2Hits);
        var rejected = Assert.Single(memory.Rejected);
        Assert.Equal((address + 1, 2, kind), (rejected.Address, rejected.Width, rejected.Kind));
        var first = Assert.Single(memory.Accesses.Where(a => a.Kind == kind && unchecked(a.Address - address) < 4));
        Assert.Equal((address, 1, 0x12u), (first.Address, first.Width, first.Value));
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, memory.Peek(frame + 6, 2));
        Assert.Equal(write ? 0x2002u : 0x2000u, memory.Peek(frame + 2, 4));
        Assert.Equal(address, memory.Peek(frame + 20, 4));
        if (write)
        {
            Assert.Equal(address, memory.Peek(frame + 40, 4));
            Assert.Equal(0x78123456u, memory.Peek(frame + 44, 4));
        }
        else
            Assert.Equal(0x89abcdefu, cpu.State.D[0]);
    }

    [Fact]
    public void CompiledM68040ClrLongWritesWithoutReadingItsDestination()
    {
        var memory = new FaultBus();
        memory.Initialize(0x2000, 0x4298, 2); // CLR.L (A0)+
        memory.Initialize(0x2002, 0x60fc, 2);
        memory.Initialize(8, Handler, 4);
        memory.Initialize(Handler, 0x4e73, 2);
        using var cpu = M68kJitCore.CreateM68040ForTesting(new ImmutableCodeBus(memory), enableV2: true);
        cpu.Reset(0x2000, 0x4700);
        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.A[0] = 0x4200;
        for (var n = 0; n < 150; n++)
            cpu.ExecuteInstructions(2, cpu.State.Cycles + 1000, new Boundary());

        cpu.ResetForBenchmark(0x2000, 0x4700);
        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.StatusRegister = (ushort)(M68kCpuState.ResetStatusRegister | 0x1b);
        cpu.State.A[0] = 0x4200;
        memory.Initialize(0x4200, 0x01020304, 4);
        memory.Accesses.Clear();
        memory.Arm(0x4200, M68kBusAccessKind.CpuDataRead);
        var sequence = cpu.State.ExceptionSequence;
        var fallbacks = cpu.Counters.FallbackInstructions;
        var v2Hits = cpu.Counters.V2TraceHits;

        Execute(cpu);

        Assert.Equal(fallbacks, cpu.Counters.FallbackInstructions);
        Assert.True(cpu.Counters.V2TraceHits > v2Hits);
        Assert.Empty(memory.Rejected);
        Assert.Equal(sequence, cpu.State.ExceptionSequence);
        Assert.Equal(0x2002u, cpu.State.ProgramCounter);
        Assert.Equal(0x4204u, cpu.State.A[0]);
        Assert.Equal(0x14, cpu.State.StatusRegister & 0x1f);
        var access = Assert.Single(memory.Accesses.Where(access => access.Address == 0x4200));
        Assert.True(access.Write);
        Assert.Equal(0u, memory.Peek(0x4200, 4));
    }

    [Theory]
    [InlineData("interpreter", 0xd198, 0x7fffffffu, 0x80000000u, 0x0a)] // ADD.L D0,(A0)+
    [InlineData("v1", 0xd198, 0x7fffffffu, 0x80000000u, 0x0a)]
    [InlineData("v2", 0xd198, 0x7fffffffu, 0x80000000u, 0x0a)]
    [InlineData("interpreter", 0xb198, 1u, 0u, 0x14)] // EOR.L D0,(A0)+
    [InlineData("v1", 0xb198, 1u, 0u, 0x14)]
    [InlineData("v2", 0xb198, 1u, 0u, 0x14)]
    [InlineData("interpreter", 0x4298, 0x01020304u, 0u, 0x14)] // CLR.L (A0)+
    [InlineData("v1", 0x4298, 0x01020304u, 0u, 0x14)]
    [InlineData("v2", 0x4298, 0x01020304u, 0u, 0x14)]
    [InlineData("interpreter", 0x0698, 0xffffffffu, 0u, 0x15)] // ADDI.L #1,(A0)+
    [InlineData("v1", 0x0698, 0xffffffffu, 0u, 0x15)]
    [InlineData("interpreter", 0x04a8, 0x80000000u, 0x7fffffffu, 0x02)] // SUBI.L #1,(0,A0)
    [InlineData("v1", 0x04a8, 0x80000000u, 0x7fffffffu, 0x02)]
    [InlineData("interpreter", 0x4098, 0u, 0xffffffffu, 0x19)] // NEGX.L (A0)+ with X=1
    [InlineData("v1", 0x4098, 0u, 0xffffffffu, 0x19)]
    public void LongIntegerBusWriteFaultKeepsResultFlagsAndContinuation(
        string engine, ushort opcode, uint initial, uint result, uint ccr)
    {
        const uint instructionPc = 0x2002;
        const uint destination = 0x4200;
        var memory = new FaultBus();
        memory.Initialize(0x2000, 0x72ff, 2); // MOVEQ #-1,D1
        memory.Initialize(instructionPc, opcode, 2);
        uint nextPc = instructionPc + 2;
        if (opcode is 0x0698 or 0x04a8)
        {
            memory.Initialize(nextPc, 1, 4);
            nextPc += 4;
            if (opcode == 0x04a8)
            {
                memory.Initialize(nextPc, 0, 2);
                nextPc += 2;
            }
        }
        memory.Initialize(nextPc, 0x6000u | ((0x2000u - nextPc - 2) & 0xff), 2);
        memory.Initialize(8, Handler, 4);
        memory.Initialize(Handler, 0x4e73, 2);
        var bus = new ImmutableCodeBus(memory, nextPc + 2);
        using var cpu = engine == "interpreter"
            ? M68kCoreFactory.Default.Create(M68kCpuModel.M68040, bus)
            : M68kJitCore.CreateM68040ForTesting(bus, enableV2: engine == "v2");
        if (cpu is M68kJitCore warm)
        {
            warm.Reset(0x2000, 0x4700);
            warm.State.CacheControlRegister = 0x8000;
            warm.State.A[0] = destination;
            for (var n = 0; n < 150; n++)
                warm.ExecuteInstructions(3, warm.State.Cycles + 1000, new Boundary());
            warm.ResetForBenchmark(0x2000, 0x4700);
        }
        else
            cpu.Reset(0x2000, 0x4700);

        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.StatusRegister = (ushort)(M68kCpuState.ResetStatusRegister | 0x10);
        cpu.State.A[0] = destination;
        cpu.State.D[0] = 1;
        memory.Initialize(destination, initial, 4);
        memory.Accesses.Clear();
        var sequence = cpu.State.ExceptionSequence;
        var boundary = new Boundary(() => cpu.State.ExceptionSequence == sequence);
        memory.Arm(destination, M68kBusAccessKind.CpuDataWrite);

        if (cpu is M68kJitCore jit)
        {
            var fallbacks = jit.Counters.FallbackInstructions;
            var v2Hits = jit.Counters.V2TraceHits;
            int executed = jit.ExecuteInstructions(2, jit.State.Cycles + 1000, boundary);
            Assert.Equal(fallbacks, jit.Counters.FallbackInstructions);
            Assert.Equal(engine == "v2", jit.Counters.V2TraceHits > v2Hits);
            Assert.Equal(2, executed);
            Assert.Equal(2, boundary.Instructions);
        }
        else
        {
            Execute(cpu);
            Execute(cpu);
        }

        Assert.Equal(Handler, cpu.State.ProgramCounter);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Single(memory.Rejected);
        Assert.Equal(initial, memory.Peek(destination, 4));
        Assert.Equal(opcode == 0x4298 ? 0 : 1,
            memory.Accesses.Count(access => !access.Write && access.Address == destination));
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, memory.Peek(frame + 6, 2));
        Assert.Equal(nextPc, memory.Peek(frame + 2, 4));
        Assert.Equal(ccr, memory.Peek(frame, 2) & 0x1f);
        Assert.Equal(0x0005u, memory.Peek(frame + 12, 2));
        Assert.Equal(0x0085u, memory.Peek(frame + 18, 2));
        Assert.Equal(destination, memory.Peek(frame + 20, 4));
        Assert.Equal(destination, memory.Peek(frame + 40, 4));
        Assert.Equal(result, memory.Peek(frame + 44, 4));
        Assert.Equal(opcode == 0x04a8 ? destination : destination + 4, cpu.State.A[0]);

        memory.Initialize(destination, result, 4); // Guest handler completes WB1.
        Execute(cpu);
        Assert.Equal(nextPc, cpu.State.ProgramCounter);
        Assert.Equal(0x4700u, cpu.State.A[7]);
        Assert.Equal(ccr, (uint)(cpu.State.StatusRegister & 0x1f));
        Assert.Equal(result, memory.Peek(destination, 4));
        Assert.Equal(opcode == 0x4298 ? 0 : 1,
            memory.Accesses.Count(access => !access.Write && access.Address == destination));
    }

    [Theory]
    [InlineData(0xd189, 0xfffffffeu, 0x15u)] // ADDX.L -(A1),-(A0)
    [InlineData(0x9189, 2u, 0x04u)] // SUBX.L -(A1),-(A0)
    public void ExtendLongWriteFaultRetainsStickyFlagsAndBothAcceptedReads(ushort opcode, uint destination, uint ccr)
    {
        var memory = new FaultBus();
        memory.Initialize(0x2000, opcode, 2);
        memory.Initialize(8, Handler, 4);
        memory.Initialize(Handler, 0x4e73, 2);
        memory.Initialize(0x4200, destination, 4);
        memory.Initialize(0x6200, 1, 4);
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68040, new ImmutableCodeBus(memory));
        cpu.Reset(0x2000, 0x4700);
        cpu.State.StatusRegister |= 0x14; // Incoming X and sticky Z.
        cpu.State.A[0] = 0x4204;
        cpu.State.A[1] = 0x6204;
        memory.Arm(0x4200, M68kBusAccessKind.CpuDataWrite);

        Execute(cpu);

        Assert.Equal(Handler, cpu.State.ProgramCounter);
        Assert.Single(memory.Rejected);
        Assert.Equal(0x4200u, cpu.State.A[0]);
        Assert.Equal(0x6200u, cpu.State.A[1]);
        Assert.Equal(new uint[] { 0x6200, 0x4200 }, memory.Accesses
            .Where(access => !access.Write && access.Address is 0x4200 or 0x6200).Select(access => access.Address));
        var frame = cpu.State.A[7];
        Assert.Equal(0x7008u, memory.Peek(frame + 6, 2));
        Assert.Equal(0x2002u, memory.Peek(frame + 2, 4));
        Assert.Equal(ccr, memory.Peek(frame, 2) & 0x1f);
        Assert.Equal(0x85u, memory.Peek(frame + 18, 2));
        Assert.Equal(0x4200u, memory.Peek(frame + 20, 4));
        Assert.Equal(0x4200u, memory.Peek(frame + 40, 4));
        Assert.Equal(0u, memory.Peek(frame + 44, 4));
    }

    [Theory]
    [InlineData("interpreter", 0x613c, 0)] // BSR.S
    [InlineData("interpreter", 0x6100, 0x4000)] // BSR.W with trace on change of flow
    [InlineData("interpreter", 0x61ff, 0)] // BSR.L
    [InlineData("interpreter", 0x4eb9, 0)] // JSR absolute long
    [InlineData("interpreter", 0x4eb7, 0x4000)] // JSR (A7,D0.L)
    [InlineData("v1", 0x613c, 0)]
    [InlineData("v1", 0x4eb9, 0)]
    [InlineData("v2", 0x613c, 0)]
    [InlineData("v2", 0x4eb9, 0)]
    public void CallLongwordFaultRetainsReturnAddressAndResolvedTarget(string engine, ushort opcode, ushort trace)
    {
        const uint instructionPc = 0x2002;
        const uint target = 0x2040;
        const uint stack = 0x4700;
        const uint traceHandler = Handler + 0x40;
        var memory = new FaultBus();
        memory.Initialize(0x2000, 0x72ff, 2); // MOVEQ #-1,D1
        memory.Initialize(instructionPc, opcode, 2);
        var returnPc = instructionPc + 2;
        if (opcode is 0x61ff or 0x4eb9)
        {
            memory.Initialize(returnPc, opcode == 0x4eb9 ? target : target - returnPc, 4);
            returnPc += 4;
        }
        else if (opcode is 0x6100 or 0x4eb7)
        {
            memory.Initialize(returnPc, opcode == 0x4eb7 ? 0x0800u : target - returnPc, 2);
            returnPc += 2;
        }
        memory.Initialize(returnPc, 0x6000u | (unchecked(0x2000u - returnPc - 2) & 0xff), 2);
        memory.Initialize(target, 0x4e75, 2); // RTS
        memory.Initialize(8, Handler, 4);
        memory.Initialize(9 * 4, traceHandler, 4);
        memory.Initialize(Handler, 0x4e73, 2); // RTE
        memory.Initialize(traceHandler, 0x4e71, 2);
        var bus = new ImmutableCodeBus(memory, target + 2);
        using var cpu = engine == "interpreter"
            ? M68kCoreFactory.Default.Create(M68kCpuModel.M68040, bus)
            : M68kJitCore.CreateM68040ForTesting(bus, enableV2: engine == "v2");
        if (cpu is M68kJitCore warm)
        {
            warm.Reset(0x2000, stack);
            warm.State.CacheControlRegister = 0x8000;
            for (var n = 0; n < 150; n++)
                warm.ExecuteInstructions(4, warm.State.Cycles + 1000, new Boundary());
            warm.ResetForBenchmark(0x2000, stack);
        }
        else
            cpu.Reset(instructionPc, stack);

        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.StatusRegister |= trace;
        cpu.State.D[0] = unchecked(target - stack);
        cpu.State.D[1] = 0;
        memory.Initialize(stack - 4, 0, 4);
        memory.Accesses.Clear();
        var sequence = cpu.State.ExceptionSequence;
        var boundary = new Boundary(() => cpu.State.ExceptionSequence == sequence);
        memory.Arm(stack - 4, M68kBusAccessKind.CpuDataWrite);
        int executed = 1;
        int fallbacks = 0;
        long v2Hits = 0;
        if (cpu is M68kJitCore jit)
        {
            fallbacks = (int)jit.Counters.FallbackInstructions;
            v2Hits = jit.Counters.V2TraceHits;
            executed = jit.ExecuteInstructions(2, jit.State.Cycles + 1000, boundary);
        }
        else
            Execute(cpu);

        Assert.Equal(Handler, cpu.State.ProgramCounter);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        var rejected = Assert.Single(memory.Rejected);
        Assert.Equal((stack - 4, 4), (rejected.Address, rejected.Width));
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, memory.Peek(frame + 6, 2));
        Assert.Equal(stack - 4 - 60, frame);
        Assert.Equal(target, memory.Peek(frame + 2, 4));
        Assert.Equal(trace != 0 ? instructionPc : 0, memory.Peek(frame + 8, 4));
        Assert.Equal(trace != 0 ? 0x2005u : 5u, memory.Peek(frame + 12, 2));
        Assert.Equal(0x85u, memory.Peek(frame + 18, 2));
        Assert.Equal(stack - 4, memory.Peek(frame + 20, 4));
        Assert.Equal(stack - 4, memory.Peek(frame + 40, 4));
        Assert.Equal(returnPc, memory.Peek(frame + 44, 4));
        Assert.Equal(0u, memory.Peek(stack - 4, 4));
        if (cpu is M68kJitCore compiled)
        {
            Assert.Equal(fallbacks, compiled.Counters.FallbackInstructions);
            Assert.Equal(engine == "v2", compiled.Counters.V2TraceHits > v2Hits);
            Assert.Equal(2, executed);
            Assert.Equal(2, boundary.Instructions);
            Assert.Equal(uint.MaxValue, cpu.State.D[1]);
        }

        memory.Initialize(stack - 4, returnPc, 4); // Guest handler completes WB1.
        Execute(cpu);
        if (trace != 0)
        {
            Assert.Equal(9, cpu.State.LastExceptionVector);
            Assert.Equal(traceHandler, cpu.State.ProgramCounter);
            Assert.Equal(target, memory.Peek(cpu.State.A[7] + 2, 4));
        }
        else
        {
            Assert.Equal(target, cpu.State.ProgramCounter);
            Assert.Equal(stack - 4, cpu.State.A[7]);
            Execute(cpu);
            Assert.Equal(returnPc, cpu.State.ProgramCounter);
            Assert.Equal(stack, cpu.State.A[7]);
        }
    }

    [Theory]
    [InlineData("interpreter", 0x4857)] // PEA (A7)
    [InlineData("v1", 0x4857)]
    [InlineData("v2", 0x4857)]
    [InlineData("interpreter", 0x4e56)] // LINK.W A6,#-32
    [InlineData("interpreter", 0x480f)] // LINK.L A7,#-32
    public void StackLongwordWriteFaultPreservesPeaAndLinkResults(string engine, ushort opcode)
    {
        const uint instructionPc = 0x2002;
        const uint stack = 0x4700;
        const uint writeAddress = stack - 4;
        const uint oldA6 = 0x12345678;
        var memory = new FaultBus();
        memory.Initialize(0x2000, 0x2e45, 2); // MOVEA.L D5,A7
        memory.Initialize(instructionPc, opcode, 2);
        uint nextPc = instructionPc + 2;
        if (opcode == 0x4e56)
        {
            memory.Initialize(nextPc, 0xffe0, 2);
            nextPc += 2;
        }
        else if (opcode == 0x480f)
        {
            memory.Initialize(nextPc, 0xffffffe0, 4);
            nextPc += 4;
        }
        memory.Initialize(nextPc, 0x60fa, 2); // BRA.S code for the PEA warmup
        memory.Initialize(8, Handler, 4);
        memory.Initialize(Handler, 0x4e73, 2);
        var bus = new ImmutableCodeBus(memory, nextPc + 2);
        using var cpu = engine == "interpreter"
            ? M68kCoreFactory.Default.Create(M68kCpuModel.M68040, bus)
            : M68kJitCore.CreateM68040ForTesting(bus, enableV2: engine == "v2");
        if (cpu is M68kJitCore warm)
        {
            warm.Reset(0x2000, stack);
            warm.State.CacheControlRegister = 0x8000;
            warm.State.D[5] = stack;
            for (var n = 0; n < 150; n++)
                warm.ExecuteInstructions(3, warm.State.Cycles + 1000, new Boundary());
            warm.ResetForBenchmark(0x2000, stack + 0x100);
        }
        else
            cpu.Reset(instructionPc, stack);

        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.StatusRegister |= 0x15;
        cpu.State.D[5] = stack;
        cpu.State.A[6] = oldA6;
        memory.Initialize(writeAddress, 0, 4);
        memory.Accesses.Clear();
        memory.Arm(writeAddress, M68kBusAccessKind.CpuDataWrite);
        var sequence = cpu.State.ExceptionSequence;
        var boundary = new Boundary(() => cpu.State.ExceptionSequence == sequence);
        int executed = 1;
        long fallbacks = 0;
        long v2Hits = 0;
        if (cpu is M68kJitCore jit)
        {
            fallbacks = jit.Counters.FallbackInstructions;
            v2Hits = jit.Counters.V2TraceHits;
            executed = jit.ExecuteInstructions(2, jit.State.Cycles + 1000, boundary);
        }
        else
            Execute(cpu);

        Assert.Equal(Handler, cpu.State.ProgramCounter);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        var rejected = Assert.Single(memory.Rejected);
        Assert.Equal((writeAddress, 4), (rejected.Address, rejected.Width));
        var frame = cpu.State.A[7];
        Assert.Equal(0x7008u, memory.Peek(frame + 6, 2));
        uint resumedStack = opcode == 0x4857 ? writeAddress : writeAddress - 32;
        uint writeback = opcode == 0x4857 ? stack : opcode == 0x4e56 ? oldA6 : writeAddress;
        Assert.Equal(resumedStack - 60, frame);
        Assert.Equal(nextPc, memory.Peek(frame + 2, 4));
        Assert.Equal(0x15u, memory.Peek(frame, 2) & 0x1f);
        Assert.Equal(0x0005u, memory.Peek(frame + 12, 2));
        Assert.Equal(0x85u, memory.Peek(frame + 18, 2));
        Assert.Equal(writeAddress, memory.Peek(frame + 20, 4));
        Assert.Equal(writeAddress, memory.Peek(frame + 40, 4));
        Assert.Equal(writeback, memory.Peek(frame + 44, 4));
        Assert.Equal(0u, memory.Peek(writeAddress, 4));
        Assert.Equal(opcode == 0x4e56 ? writeAddress : oldA6, cpu.State.A[6]);
        if (cpu is M68kJitCore compiled)
        {
            Assert.Equal(fallbacks, compiled.Counters.FallbackInstructions);
            Assert.Equal(engine == "v2", compiled.Counters.V2TraceHits > v2Hits);
            Assert.Equal(2, executed);
            Assert.Equal(2, boundary.Instructions);
        }

        memory.Initialize(writeAddress, writeback, 4); // Guest handler completes WB1.
        Execute(cpu);
        Assert.Equal(nextPc, cpu.State.ProgramCounter);
        Assert.Equal(resumedStack, cpu.State.A[7]);
        Assert.Equal(writeback, memory.Peek(writeAddress, 4));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FullIndexedPeaDistinguishesPointerReadAndStackWriteFault(bool readFault)
    {
        const uint stack = 0x4700;
        const uint effectiveAddress = 0xf1234567;
        var memory = new FaultBus();
        memory.Initialize(0x2000, 0x48770151, 4); // PEA ([A7])
        memory.Initialize(8, Handler, 4);
        memory.Initialize(Handler, 0x4e73, 2);
        memory.Initialize(stack, effectiveAddress, 4);
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68040, memory);
        cpu.Reset(0x2000, stack);
        var faultAddress = readFault ? stack : stack - 4;
        memory.Arm(faultAddress, readFault ? M68kBusAccessKind.CpuDataRead : M68kBusAccessKind.CpuDataWrite);

        Execute(cpu);

        Assert.Equal(Handler, cpu.State.ProgramCounter);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Single(memory.Rejected);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, memory.Peek(frame + 6, 2));
        Assert.Equal(readFault ? stack - 60 : stack - 4 - 60, frame);
        Assert.Equal(readFault ? 0x2000u : 0x2004u, memory.Peek(frame + 2, 4));
        Assert.Equal(readFault ? 0x0105u : 0x0005u, memory.Peek(frame + 12, 2));
        Assert.Equal(faultAddress, memory.Peek(frame + 20, 4));
        Assert.Equal(readFault ? 0u : 0x85u, memory.Peek(frame + 18, 2));
        Assert.Equal(readFault ? 0u : effectiveAddress, memory.Peek(frame + 44, 4));
        Assert.Equal(readFault ? 0 : 1, memory.Accesses.Count(access => !access.Write && access.Address == stack));
    }

    [Theory]
    [InlineData(false, 0x4000u)]
    [InlineData(false, 0x4200u)]
    [InlineData(false, 0x4408u)]
    [InlineData(true, 0x4000u)]
    [InlineData(true, 0x4200u)]
    [InlineData(true, 0x4408u)]
    [InlineData(false, 0xa000u)]
    [InlineData(true, 0xa000u)]
    [InlineData(false, 0x2000u)]
    [InlineData(true, 0x2000u)]
    public void JitProbePreservesTimedBusFaultBeforeLongImmediateMove(bool v2, uint rejectedAddress)
    {
        const uint instruction = 0x2000;
        bool paged = rejectedAddress != instruction;
        uint physicalInstruction = paged ? 0xa000u : instruction;
        const uint stack = 0x4700;
        var memory = new FaultBus();
        memory.Initialize(physicalInstruction, 0x203c, 2); // MOVE.L #$12345678,D0
        memory.Initialize(physicalInstruction + 2, 0x12345678, 4);
        memory.Initialize(8, Handler, 4);
        memory.Initialize(Handler, 0x4e73, 2); // RTE
        memory.Initialize(0x4000, 0x4202, 4);
        memory.Initialize(0x4200, 0x4402, 4);
        memory.Initialize(0x4400, 1, 4); // Vector table.
        memory.Initialize(0x4408, physicalInstruction | 1, 4);
        memory.Initialize(0x4410, 0x4001, 4); // Stack page.
        memory.Initialize(0x4424, 0x9001, 4); // Handler page.
        var bus = new ImmutableCodeBus(memory, 0x2008);
        using var cpu = M68kJitCore.CreateM68040ForTesting(bus, enableV2: v2);
        cpu.Reset(instruction, stack);
        cpu.State.CacheControlRegister = 0x8000;
        if (paged)
        {
            cpu.State.M68040Mmu.SupervisorRootPointer = 0x4000;
            cpu.State.M68040Mmu.TranslationControl = 0x8000;
        }
        bool descriptor = rejectedAddress != physicalInstruction;
        var kind = descriptor ? M68kBusAccessKind.CpuDataRead : M68kBusAccessKind.CpuInstructionFetch;
        memory.Arm(rejectedAddress, kind);

        Execute(cpu);

        Assert.Equal(Handler, cpu.State.ProgramCounter);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0u, cpu.State.D[0]);
        uint frame = cpu.State.A[7];
        Assert.Equal(stack - 60, frame);
        Assert.Equal(instruction, memory.Peek(frame + 2, 4));
        Assert.Equal(0x7008u, memory.Peek(frame + 6, 2));
        Assert.Equal(descriptor ? 0x0506u : 0x0106u, memory.Peek(frame + 12, 2) & ~0x60u);
        Assert.Equal(instruction, memory.Peek(frame + 20, 4));
        var rejected = Assert.Single(memory.Rejected);
        Assert.Equal((rejectedAddress, descriptor ? 4 : 2, kind),
            (rejected.Address, rejected.Width, rejected.Kind));
        Assert.DoesNotContain(memory.Accesses, access => unchecked(access.Address - physicalInstruction) < 6);

        Execute(cpu); // RTE
        Assert.Equal(instruction, cpu.State.ProgramCounter);
        Execute(cpu);
        Assert.Equal(instruction + 6, cpu.State.ProgramCounter);
        Assert.Equal(0x12345678u, cpu.State.D[0]);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void CachedTraceRaisesTimedFetchFaultBeforeItsFirstLongMove(bool v2, bool memorySource, bool vectorFault)
    {
        const uint instruction = 0x2000;
        const uint stack = 0x4700;
        const uint data = 0x4200;
        const uint expected = 0x12345678;
        uint nextPc = instruction + (memorySource ? 2u : 6u);
        var memory = new FaultBus();
        memory.Initialize(instruction, memorySource ? 0x2010u : 0x203cu, 2); // MOVE.L (A0) or immediate,D0
        memory.Initialize(data, expected, 4);
        if (!memorySource)
            memory.Initialize(instruction + 2, expected, 4);
        memory.Initialize(nextPc, memorySource ? 0x60fcu : 0x60f8u, 2); // BRA.S $2000
        memory.Initialize(8, Handler, 4);
        memory.Initialize(Handler, 0x4e73, 2); // RTE
        var bus = new ImmutableCodeBus(memory, nextPc + 2);
        using var cpu = M68kJitCore.CreateM68040ForTesting(bus, enableV2: v2);
        cpu.Reset(instruction, stack);
        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.A[0] = data;
        for (int n = 0; n < 150; n++)
            Assert.Equal(2, cpu.ExecuteInstructions(2, cpu.State.Cycles + 1000, new Boundary()));
        Assert.True(cpu.Counters.TraceHits > 0);
        Assert.Equal(v2, cpu.Counters.V2TraceHits > 0);

        cpu.ResetForBenchmark(instruction, stack); // Keep the trace, clear the CPU cache.
        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.A[0] = data;
        memory.Accesses.Clear();
        memory.Arm(instruction, M68kBusAccessKind.CpuInstructionFetch);
        if (vectorFault)
            memory.Arm(10, M68kBusAccessKind.CpuDataRead);
        Assert.Equal(0, cpu.ExecuteInstructions(2, cpu.State.Cycles + 1000, new RefusingInstructionBoundary()));
        Assert.Empty(memory.Rejected);
        Assert.Empty(memory.Accesses);

        var sequence = cpu.State.ExceptionSequence;
        var boundary = new Boundary(() => cpu.State.ExceptionSequence == sequence, singleBatch: true);
        Assert.Equal(1, cpu.ExecuteInstructions(2, cpu.State.Cycles + 1000, boundary));
        Assert.Equal(1, boundary.Instructions);
        Assert.Equal(0, cpu.Counters.FallbackInstructions);
        if (v2)
        {
            Assert.Equal(memorySource ? 1 : 0, boundary.BusBatchInstructions);
            Assert.Equal(memorySource ? 0 : 1, boundary.PureBatchInstructions);
        }
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(0u, cpu.State.D[0]);
        uint frame = cpu.State.A[7];
        Assert.Equal(stack - 60, frame);
        Assert.Equal(instruction, memory.Peek(frame + 2, 4));
        Assert.Equal(0x7008u, memory.Peek(frame + 6, 2));
        Assert.Equal(0x0146u, memory.Peek(frame + 12, 2));
        Assert.Equal(instruction, memory.Peek(frame + 20, 4));
        Assert.Equal(vectorFault ? 2 : 1, memory.Rejected.Count);
        var fetch = memory.Rejected[0];
        Assert.Equal((instruction, 2, M68kBusAccessKind.CpuInstructionFetch), (fetch.Address, fetch.Width, fetch.Kind));
        Assert.DoesNotContain(memory.Accesses, access => unchecked(access.Address - instruction) < 8 || access.Address == data);
        Assert.Equal(vectorFault, cpu.State.Halted);
        if (vectorFault)
        {
            var vector = memory.Rejected[1];
            Assert.Equal((8u, 4, M68kBusAccessKind.CpuDataRead), (vector.Address, vector.Width, vector.Kind));
            Assert.DoesNotContain(memory.Accesses, access => access.Address == Handler);
            return;
        }

        Assert.Equal(Handler, cpu.State.ProgramCounter);
        Execute(cpu); // RTE
        Assert.Equal(instruction, cpu.State.ProgramCounter);
        Execute(cpu);
        Assert.Equal(nextPc, cpu.State.ProgramCounter);
        Assert.Equal(expected, cpu.State.D[0]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void V2HandoffRaisesFetchFaultBeforeTheTargetLongMove(bool sourceReadsMemory, bool targetReadsMemory)
    {
        const uint source = 0x2000;
        const uint target = 0x5000;
        const uint stack = 0x4700;
        const uint sourceData = 0x4200, targetData = 0x4300;
        const uint targetValue = 0x12345678;
        const uint sourceValue = 1;
        var memory = new FaultBus();
        memory.Initialize(source, sourceReadsMemory ? 0x2010u : 0x7001u, 2); // MOVE.L (A0),D0 or MOVEQ #1,D0
        memory.Initialize(source + 2, 0x60002ffc, 4); // BRA.W $5000
        memory.Initialize(target, targetReadsMemory ? 0x2211u : 0x2202u, 2); // MOVE.L (A1),D1 or MOVE.L D2,D1
        memory.Initialize(target + 2, 0x60fc, 2); // BRA.S $5000
        memory.Initialize(sourceData, sourceValue, 4);
        memory.Initialize(targetData, targetValue, 4);
        memory.Initialize(8, Handler, 4);
        memory.Initialize(Handler, 0x4e73, 2); // RTE
        var bus = new ImmutableCodeBus(memory, source + 6);
        using var cpu = M68kJitCore.CreateM68040ForTesting(bus, enableV2: true);
        cpu.Reset(target, stack);
        SetRegisters();
        for (int n = 0; n < 150; n++)
            Assert.Equal(2, cpu.ExecuteInstructions(2, cpu.State.Cycles + 1000, new Boundary()));
        for (int n = 0; n < 150; n++)
        {
            cpu.ResetForBenchmark(source, stack); // Retain the compiled traces.
            SetRegisters();
            Assert.Equal(4, cpu.ExecuteInstructions(4, cpu.State.Cycles + 1000, new Boundary()));
            Assert.Equal(targetValue, cpu.State.D[1]);
        }
        Assert.True(cpu.Counters.V2TraceHandoffExecutions > 0);

        cpu.ResetForBenchmark(source, stack);
        SetRegisters();
        memory.Accesses.Clear();
        memory.Arm(target, M68kBusAccessKind.CpuInstructionFetch);
        Assert.Equal(2, cpu.ExecuteInstructions(2, cpu.State.Cycles + 1000, new Boundary()));
        Assert.Equal(target, cpu.State.ProgramCounter);
        Assert.Empty(memory.Rejected);

        cpu.ResetForBenchmark(source, stack);
        SetRegisters();
        memory.Accesses.Clear();
        var sequence = cpu.State.ExceptionSequence;
        var boundary = new Boundary(() => cpu.State.ExceptionSequence == sequence, singleBatch: true);
        Assert.Equal(3, cpu.ExecuteInstructions(4, cpu.State.Cycles + 1000, boundary));
        Assert.Equal(3, boundary.Instructions);
        Assert.Equal(sourceReadsMemory ? 3 : targetReadsMemory ? 1 : 0, boundary.BusBatchInstructions);
        Assert.Equal(sourceReadsMemory ? 0 : targetReadsMemory ? 2 : 3, boundary.PureBatchInstructions);
        Assert.Equal(0, cpu.Counters.FallbackInstructions);
        Assert.Equal(2, cpu.Counters.DirectIlInstructions);
        Assert.Equal(sourceValue, cpu.State.D[0]);
        Assert.Equal(0u, cpu.State.D[1]);
        Assert.Equal(Handler, cpu.State.ProgramCounter);
        uint frame = cpu.State.A[7];
        Assert.Equal(stack - 60, frame);
        Assert.Equal(target, memory.Peek(frame + 2, 4));
        Assert.Equal(0x7008u, memory.Peek(frame + 6, 2));
        Assert.Equal(0x0146u, memory.Peek(frame + 12, 2));
        Assert.Equal(target, memory.Peek(frame + 20, 4));
        var rejected = Assert.Single(memory.Rejected);
        Assert.Equal((target, 2, M68kBusAccessKind.CpuInstructionFetch), (rejected.Address, rejected.Width, rejected.Kind));
        Assert.DoesNotContain(memory.Accesses, access => access.Address == targetData);
        Assert.Equal(sourceReadsMemory ? 1 : 0, memory.Accesses.Count(access => access.Address == sourceData));

        Execute(cpu); // RTE
        Assert.Equal(target, cpu.State.ProgramCounter);
        Execute(cpu);
        Assert.Equal(target + 2, cpu.State.ProgramCounter);
        Assert.Equal(targetValue, cpu.State.D[1]);

        void SetRegisters()
        {
            cpu.State.CacheControlRegister = 0x8000;
            cpu.State.A[0] = sourceData;
            cpu.State.A[1] = targetData;
            cpu.State.D[2] = targetValue;
        }
    }

    [Theory]
    [InlineData("interpreter", false, 4)]
    [InlineData("interpreter", true, 4)]
    [InlineData("classic", false, 4)]
    [InlineData("classic", true, 4)]
    [InlineData("v2", false, 4)]
    [InlineData("v2", true, 4)]
    [InlineData("interpreter", true, 8)]
    [InlineData("interpreter", true, 12)]
    [InlineData("classic", true, 8)]
    [InlineData("classic", true, 12)]
    [InlineData("v2", true, 8)]
    [InlineData("v2", true, 12)]
    public void FmoveLongBusFaultPreservesReadRetryOrWriteback(string engine, bool write, int size)
    {
        const uint data = 0x4200;
        const uint instructionPc = 0x2002;
        const uint nextPc = 0x2006;
        const uint oldFpiar = 0x1920;
        uint[] words = size switch
        {
            8 => [0x3ff80000u, 0x0002468au],
            12 => [0x3fff0000u, 0xc0000000u, 0x12345000u],
            _ => [0x12345678u],
        };
        var fp = size == 4 ? ExtF80Math.FromInt32(0x12345678) : ExtF80.FromBits(0x3fff, 0xc000000012345000);
        uint lastWord = data + (uint)size - 4;
        uint instruction = size switch
        {
            8 => 0xf2207400u,  // FMOVE.D FP0,-(A0)
            12 => 0xf2206800u, // FMOVE.X FP0,-(A0)
            _ => write ? 0xf2206000u : 0xf2184000u, // FMOVE.L
        };
        var memory = new FaultBus();
        memory.Initialize(0x2000, 0x72ff, 2); // MOVEQ #-1,D1
        memory.Initialize(instructionPc, instruction, 4);
        memory.Initialize(nextPc, 0x60f8, 2); // BRA.S $2000
        memory.Initialize(8, Handler, 4);
        memory.Initialize(Handler, 0x4e73, 2);
        var bus = new ImmutableCodeBus(memory, 0x2008);
        using var cpu = engine == "interpreter"
            ? M68kCoreFactory.Default.Create(M68kCpuModel.M68040, bus)
            : M68kJitCore.CreateM68040ForTesting(bus, enableV2: engine == "v2");
        uint initialAddress = write ? data + (uint)size : data;
        cpu.Reset(engine == "interpreter" ? instructionPc : 0x2000, 0x4700);
        if (cpu is M68kJitCore warm)
        {
            warm.State.CacheControlRegister = 0x8000;
            warm.State.M68040Fpu.FP[0] = fp;
            for (int n = 0; n < 150; n++)
            {
                warm.State.A[0] = initialAddress;
                warm.ExecuteInstructions(3, warm.State.Cycles + 1000, new Boundary());
            }
            warm.ResetForBenchmark(0x2000, 0x4700);
        }

        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.A[0] = initialAddress;
        cpu.State.M68040Fpu.Fpiar = oldFpiar;
        cpu.State.M68040Fpu.FP[0] = write ? fp : ExtF80.PositiveZero;
        for (int n = 0; n < words.Length; n++)
            memory.Initialize(data + (uint)n * 4, write ? 0u : words[n], 4);
        memory.Accesses.Clear();
        memory.Arm(lastWord, write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead);
        var sequence = cpu.State.ExceptionSequence;
        var boundary = new Boundary(() => cpu.State.ExceptionSequence == sequence);
        if (cpu is M68kJitCore jit)
        {
            var v2Hits = jit.Counters.V2TraceHits;
            var fallbacks = jit.Counters.FallbackInstructions;
            var executed = jit.ExecuteInstructions(2, cpu.State.Cycles + 1000, boundary);
            Assert.Equal(fallbacks, jit.Counters.FallbackInstructions);
            Assert.Equal(engine == "v2", jit.Counters.V2TraceHits > v2Hits);
            Assert.Equal(2, executed);
            Assert.Equal(2, boundary.Instructions);
            Assert.Equal(uint.MaxValue, cpu.State.D[1]);
        }
        else
        {
            cpu.ExecuteInstruction();
        }

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(Handler, cpu.State.ProgramCounter);
        var rejected = Assert.Single(memory.Rejected);
        Assert.Equal((lastWord, 4), (rejected.Address, rejected.Width));
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, memory.Peek(frame + 6, 2));
        Assert.Equal(write ? nextPc : instructionPc, memory.Peek(frame + 2, 4));
        Assert.Equal(write ? 0x0005u : 0x0105u, memory.Peek(frame + 12, 2));
        Assert.Equal(write ? 0x85u : 0u, memory.Peek(frame + 18, 2));
        Assert.Equal(lastWord, memory.Peek(frame + 20, 4));
        Assert.Equal(data, cpu.State.A[0]);
        Assert.Equal(write ? instructionPc : oldFpiar, cpu.State.M68040Fpu.Fpiar);
        Assert.Equal(write ? fp : ExtF80.PositiveZero, cpu.State.M68040Fpu.FP[0]);
        if (write)
        {
            Assert.Equal(lastWord, memory.Peek(frame + 40, 4));
            Assert.Equal(words[^1], memory.Peek(frame + 44, 4));
            Assert.Equal(0u, memory.Peek(lastWord, 4));
            memory.Initialize(lastWord, words[^1], 4); // Guest completes WB1.
        }

        Execute(cpu);
        Assert.Equal(write ? nextPc : instructionPc, cpu.State.ProgramCounter);
        if (!write)
            Execute(cpu);
        Assert.Equal(nextPc, cpu.State.ProgramCounter);
        Assert.Equal(write ? data : data + 4, cpu.State.A[0]);
        Assert.Equal(fp, cpu.State.M68040Fpu.FP[0]);
        for (int n = 0; n < words.Length; n++)
        {
            uint wordAddress = data + (uint)n * 4;
            Assert.Equal(words[n], memory.Peek(wordAddress, 4));
            if (wordAddress != lastWord)
                Assert.Single(memory.Accesses.Where(access => access.Write && access.Address == wordAddress));
        }
    }

    [Theory]
    [InlineData("interpreter", 1, false)]
    [InlineData("interpreter", 1, true)]
    [InlineData("interpreter", 0, true)]
    [InlineData("classic", 1, false)]
    [InlineData("classic", 0, false)]
    [InlineData("v2", 1, false)]
    [InlineData("v2", 0, false)]
    [InlineData("interpreter", 5, false)]
    [InlineData("interpreter", 5, true)]
    [InlineData("classic", 5, false)]
    [InlineData("v2", 5, false)]
    [InlineData("interpreter", 5, false, true)]
    [InlineData("classic", 5, false, true)]
    [InlineData("v2", 5, false, true)]
    public void FmoveWritebackRecoversTheStoreAndFloatingPointException(string engine, int format, bool traced, bool early = false)
    {
        const uint destination = 0x4200;
        const uint initialStack = 0x4700;
        const uint instructionPc = 0x2002;
        const uint nextPc = 0x2006;
        const uint fpHandler = 0x9040;
        bool integer = format == 0;
        bool isDouble = format == 5;
        uint lastWord = destination + (isDouble ? 4u : 0u);
        uint faultAddress = early ? destination : lastWord;
        var vector = integer ? 52 : 53;
        ushort command = (ushort)(0x6000 | (format << 10));
        uint stored = early ? 0x7ff00000u : integer ? 0x7fffffffu : isDouble ? 0u : 0x7f800000u;
        var memory = new FaultBus();
        memory.Initialize(0x2000, 0x72ff, 2); // MOVEQ #-1,D1
        memory.Initialize(instructionPc, 0xf2200000u | command, 4); // FMOVE FP0,-(A0)
        memory.Initialize(nextPc, 0x60f8, 2);
        memory.Initialize(8, Handler, 4);
        memory.Initialize((uint)vector * 4, fpHandler, 4);
        memory.Initialize(Handler, 0x226f0028, 4); // MOVEA.L 40(A7),A1
        memory.Initialize(Handler + 4, 0x22af002c, 4); // MOVE.L 44(A7),(A1)
        memory.Initialize(Handler + 8, 0x426f0012, 4); // CLR.W 18(A7)
        memory.Initialize(Handler + 12, 0x4e73, 2); // RTE
        memory.Initialize(fpHandler, 0x4e73, 2);
        var bus = new ImmutableCodeBus(memory, 0x2008);
        using var cpu = engine == "interpreter"
            ? M68kCoreFactory.Default.Create(M68kCpuModel.M68040, bus)
            : M68kJitCore.CreateM68040ForTesting(bus, enableV2: engine == "v2");
        cpu.Reset(engine == "interpreter" ? instructionPc : 0x2000, initialStack);
        if (cpu is M68kJitCore warm)
        {
            warm.State.CacheControlRegister = 0x8000;
            warm.State.M68040Fpu.FP[0] = ExtF80Math.FromInt32(1);
            for (int n = 0; n < 150; n++)
            {
                warm.State.A[0] = lastWord + 4;
                warm.ExecuteInstructions(3, warm.State.Cycles + 1000, new Boundary());
            }
            warm.ResetForBenchmark(0x2000, initialStack);
        }

        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.A[0] = lastWord + 4;
        if (traced)
            cpu.State.StatusRegister |= 0x8000;
        var fpu = cpu.State.M68040Fpu;
        fpu.FP[0] = integer ? ExtF80.FromBits(0x401e, 0x8000000000000000) : ExtF80.FromBits(0x7ffe, ulong.MaxValue);
        memory.Initialize(lastWord, uint.MaxValue, 4);
        memory.Initialize(faultAddress, uint.MaxValue, 4);
        memory.Accesses.Clear();
        memory.Arm(faultAddress, M68kBusAccessKind.CpuDataWrite);
        var initialFpiar = fpu.Fpiar;
        var sequence = cpu.State.ExceptionSequence;
        if (cpu is M68kJitCore jit)
        {
            var v2Hits = jit.Counters.V2TraceHits;
            var fallbacks = jit.Counters.FallbackInstructions;
            var boundary = new Boundary(() => cpu.State.ExceptionSequence == sequence);
            Assert.Equal(2, jit.ExecuteInstructions(2, jit.State.Cycles + 1000, boundary));
            Assert.Equal(2, boundary.Instructions);
            Assert.Equal(fallbacks, jit.Counters.FallbackInstructions);
            Assert.Equal(engine == "v2", jit.Counters.V2TraceHits > v2Hits);
        }
        else
        {
            cpu.ExecuteInstruction();
        }

        Assert.Equal(Handler, cpu.State.ProgramCounter);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Single(memory.Rejected);
        uint accessFrame = cpu.State.A[7];
        Assert.Equal(initialStack - 60, accessFrame);
        Assert.Equal(0x7008u, memory.Peek(accessFrame + 6, 2));
        Assert.Equal(early ? instructionPc : nextPc, memory.Peek(accessFrame + 2, 4));
        Assert.Equal(early ? 0u : destination, memory.Peek(accessFrame + 8, 4));
        Assert.Equal(early ? 5u : 0x8005u, memory.Peek(accessFrame + 12, 2)); // CP takes priority over CT.
        Assert.Equal(0x85u, memory.Peek(accessFrame + 18, 2));
        Assert.Equal(faultAddress, memory.Peek(accessFrame + 20, 4));
        Assert.Equal(faultAddress, memory.Peek(accessFrame + 40, 4));
        Assert.Equal(stored, memory.Peek(accessFrame + 44, 4));
        Assert.Equal(traced ? 0x8000u : 0u, memory.Peek(accessFrame, 2) & 0x8000);
        Assert.Equal(uint.MaxValue, memory.Peek(lastWord, 4));
        if (isDouble)
            Assert.Equal(early ? uint.MaxValue : 0x7ff00000u, memory.Peek(destination, 4));
        Assert.Equal(early ? lastWord + 4 : destination, cpu.State.A[0]);
        Assert.Equal(early ? initialFpiar : instructionPc, fpu.Fpiar);
        if (early)
            Assert.Null(cpu.State.M68040PendingFpuExceptions.Find(3, nextPc));
        else
        {
            Assert.Equal(command, fpu.StateFrameCommand);
            Assert.Equal(destination, fpu.StateFrameEffectiveAddress);
            Assert.Equal(vector, cpu.State.M68040PendingFpuExceptions.Find(3, nextPc)?.Vector);
        }

        for (int n = 0; n < 3; n++)
            Execute(cpu); // Guest repairs WB1 and clears its valid bit.
        Assert.Equal(stored, memory.Peek(faultAddress, 4));
        Assert.Equal(0u, memory.Peek(accessFrame + 18, 2));
        fpu.Fpsr = 0; // Handler activity cannot change a pending vector.
        Execute(cpu); // RTE
        if (early)
        {
            Assert.Equal(instructionPc, cpu.State.ProgramCounter);
            Execute(cpu); // Retried FMOVE completes and then reports overflow.
        }
        Assert.Equal(vector, cpu.State.LastExceptionVector);
        Assert.Equal(fpHandler, cpu.State.ProgramCounter);
        uint fpFrame = cpu.State.A[7];
        Assert.Equal(initialStack - 12, fpFrame);
        Assert.Equal((uint)(0x3000 | vector * 4), memory.Peek(fpFrame + 6, 2));
        Assert.Equal(nextPc, memory.Peek(fpFrame + 2, 4));
        Assert.Equal(destination, memory.Peek(fpFrame + 8, 4));
        Assert.Null(cpu.State.M68040PendingFpuExceptions.Find(3, nextPc));

        Execute(cpu); // Return from the floating-point handler.
        Assert.Equal(nextPc, cpu.State.ProgramCounter);
        Assert.Equal(initialStack, cpu.State.A[7]);
        Assert.Equal(destination, cpu.State.A[0]);
        Assert.Equal(early ? 2 : 1, memory.Accesses.Count(access => access.Write && access.Address == destination));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void WarmFpuFrameTraceUsesTheInterpreterWhenT0IsSet(bool v2, bool restore)
    {
        const uint root = 0x2000;
        const uint instruction = 0x2002;
        const uint nextPc = 0x2004;
        const uint stack = 0x4700;
        const uint destination = 0x4200;
        const uint traceHandler = 0x5000;
        var memory = new FaultBus();
        memory.Initialize(root, 0x72ff, 2); // MOVEQ #-1,D1
        memory.Initialize(instruction, restore ? 0xf358u : 0xf320u, 2); // FRESTORE (A0)+ or FSAVE -(A0)
        if (restore)
            memory.Initialize(destination, 0x41600000, 4);
        memory.Initialize(nextPc, 0x60fa, 2); // BRA.S $2000
        memory.Initialize(9 * 4, traceHandler, 4);
        memory.Initialize(traceHandler, 0x4e73, 2);
        using var cpu = M68kJitCore.CreateM68040ForTesting(new ImmutableCodeBus(memory, 0x2006), enableV2: v2);
        cpu.Reset(root, stack);
        for (int n = 0; n < 150; n++)
        {
            PrepareBusyFrame();
            Assert.Equal(3, cpu.ExecuteInstructions(3, cpu.State.Cycles + 1000, new Boundary()));
        }
        Assert.True(cpu.Counters.TraceHits > 0);
        Assert.Equal(v2, cpu.Counters.V2TraceHits > 0);

        cpu.ResetForBenchmark(root, stack);
        PrepareBusyFrame();
        cpu.State.StatusRegister |= 0x4000;
        memory.Accesses.Clear();
        var boundary = new Boundary();
        Assert.Equal(2, cpu.ExecuteInstructions(2, cpu.State.Cycles + 1000, boundary));
        Assert.Equal(2, boundary.Instructions);
        Assert.Equal(9, cpu.State.LastExceptionVector);
        Assert.Equal(traceHandler, cpu.State.ProgramCounter);
        Assert.Equal(2, cpu.Counters.FallbackInstructions);
        Assert.Equal(0, cpu.Counters.TraceHits);
        Assert.Equal(uint.MaxValue, cpu.State.D[1]);
        Assert.Equal(restore ? destination + 100 : destination, cpu.State.A[0]);
        uint frame = cpu.State.A[7];
        Assert.Equal(nextPc, memory.Peek(frame + 2, 4));
        Assert.Equal(0x2024u, memory.Peek(frame + 6, 2));
        Assert.Equal(instruction, memory.Peek(frame + 8, 4));
        Assert.Equal(25, memory.Accesses.Count(access => access.Write != restore && unchecked(access.Address - destination) < 100));
        Execute(cpu);
        Assert.Equal(nextPc, cpu.State.ProgramCounter);

        void PrepareBusyFrame()
        {
            cpu.State.CacheControlRegister = 0x8000;
            cpu.State.A[0] = restore ? destination : destination + 100;
            cpu.State.M68040Fpu.RestoreStateFrame(M68040FpuFrameKind.Busy);
        }
    }

    [Theory]
    [InlineData("interpreter", "header")]
    [InlineData("classic", "header")]
    [InlineData("v2", "header")]
    [InlineData("interpreter", "payload")]
    [InlineData("classic", "payload")]
    [InlineData("v2", "payload")]
    [InlineData("interpreter", "save")]
    [InlineData("classic", "save")]
    [InlineData("v2", "save")]
    [InlineData("interpreter", "save-header")]
    [InlineData("classic", "save-header")]
    [InlineData("v2", "save-header")]
    [InlineData("interpreter", "save-fpiar")]
    [InlineData("classic", "save-fpiar")]
    [InlineData("v2", "save-fpiar")]
    public void FpuFrameFaultPreservesStateAndLongwordWidth(string engine, string stage)
    {
        const uint data = 0x4200;
        const uint instructionPc = 0x2002;
        const uint nextPc = 0x2004;
        const uint oldFpiar = 0x12345678;
        const uint restoredFpiar = 0xabcdef00;
        bool save = stage.StartsWith("save", StringComparison.Ordinal);
        bool header = stage is "header" or "save-header";
        var oldKind = save ? M68040FpuFrameKind.Busy : M68040FpuFrameKind.Idle;
        uint initialAddress = save ? data + 0x64 : data;
        uint faultOffset = header ? 0u : stage == "save-fpiar" ? 0x28u : 0x60u;
        uint faultAddress = data + faultOffset;
        var memory = new FaultBus();
        memory.Initialize(0x2000, 0x72ff, 2); // MOVEQ #-1,D1
        memory.Initialize(instructionPc, save ? 0xf320u : 0xf358u, 2); // FSAVE -(A0) / FRESTORE (A0)+
        memory.Initialize(nextPc, 0x60fa, 2);
        memory.Initialize(8, Handler, 4);
        memory.Initialize(Handler, 0x4e73, 2);
        var bus = new ImmutableCodeBus(memory, 0x2006);
        using var cpu = engine == "interpreter"
            ? M68kCoreFactory.Default.Create(M68kCpuModel.M68040, bus)
            : M68kJitCore.CreateM68040ForTesting(bus, enableV2: engine == "v2");
        cpu.Reset(engine == "interpreter" ? instructionPc : 0x2000, 0x4700);
        if (cpu is M68kJitCore warm)
        {
            warm.State.CacheControlRegister = 0x8000;
            for (int n = 0; n < 150; n++)
            {
                warm.State.A[0] = initialAddress;
                warm.ExecuteInstructions(3, warm.State.Cycles + 1000, new Boundary());
            }
            warm.ResetForBenchmark(0x2000, 0x4700);
        }
        cpu.State.A[0] = initialAddress;
        cpu.State.CacheControlRegister = 0x8000;
        var fpu = cpu.State.M68040Fpu;
        fpu.RestoreStateFrame(oldKind);
        fpu.Fpiar = oldFpiar;
        fpu.LastStateFrameAddress = 0x1900;
        memory.Initialize(data, header || save ? 0u : 0x41600000u, 4);
        memory.Initialize(data + 0x28, restoredFpiar, 4);
        if (save)
        {
            fpu.StateFrameSource = ExtF80.FromBits(0x3ffc, 0x8123456789abcdefUL);
            memory.Initialize(faultAddress, uint.MaxValue, 4);
        }
        memory.Accesses.Clear();
        memory.Arm(header ? data + 2 : faultAddress, save ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead);
        var sequence = cpu.State.ExceptionSequence;
        if (cpu is M68kJitCore jit)
        {
            var v2Hits = jit.Counters.V2TraceHits;
            var fallbacks = jit.Counters.FallbackInstructions;
            var boundary = new Boundary(() => cpu.State.ExceptionSequence == sequence);
            Assert.Equal(2, jit.ExecuteInstructions(2, jit.State.Cycles + 1000, boundary));
            Assert.Equal(2, boundary.Instructions);
            Assert.Equal(fallbacks, jit.Counters.FallbackInstructions);
            Assert.Equal(engine == "v2", jit.Counters.V2TraceHits > v2Hits);
        }
        else
        {
            cpu.ExecuteInstruction();
        }

        Assert.Equal(2, cpu.State.LastExceptionVector);
        Assert.Equal(Handler, cpu.State.ProgramCounter);
        var rejected = Assert.Single(memory.Rejected);
        Assert.Equal((faultAddress, 4), (rejected.Address, rejected.Width));
        Assert.Equal(initialAddress, cpu.State.A[0]);
        Assert.Equal(oldKind, fpu.StateFrameKind);
        Assert.Equal(oldFpiar, fpu.Fpiar);
        Assert.Equal(0x1900u, fpu.LastStateFrameAddress);
        uint frame = cpu.State.A[7];
        Assert.Equal(0x7008u, memory.Peek(frame + 6, 2));
        Assert.Equal(instructionPc, memory.Peek(frame + 2, 4));
        Assert.Equal(faultAddress, memory.Peek(frame + 20, 4));
        if (save)
        {
            Assert.Equal(0x0005u, memory.Peek(frame + 12, 2));
            Assert.Equal(0u, memory.Peek(frame + 14, 4));
            Assert.Equal(0x85u, memory.Peek(frame + 18, 2));
            Assert.Equal(faultAddress, memory.Peek(frame + 40, 4));
            uint expected = header ? 0x41600000u : faultOffset == 0x28 ? oldFpiar : 0x89abcdefu;
            Assert.Equal(expected, memory.Peek(frame + 44, 4));
            Assert.Equal(uint.MaxValue, memory.Peek(faultAddress, 4));
            Assert.Equal(Enumerable.Range(0, (int)faultOffset / 4).Select(i => (data + (uint)i * 4, 4)),
                memory.Accesses.Where(a => a.Write && unchecked(a.Address - data) < 0x64)
                    .Select(a => (a.Address, a.Width)));
            Assert.Equal(header ? uint.MaxValue : 0x41600000u, memory.Peek(data, 4));
            return; // The partial save frame is not suitable for FRESTORE.
        }

        Assert.Equal(0x0105u, memory.Peek(frame + 12, 2));
        Execute(cpu); // RTE
        Assert.Equal(instructionPc, cpu.State.ProgramCounter);
        Execute(cpu);
        Assert.Equal(nextPc, cpu.State.ProgramCounter);
        Assert.Equal(data + (header ? 4u : 0x64u), cpu.State.A[0]);
        Assert.Equal(header ? M68040FpuFrameKind.Null : M68040FpuFrameKind.Busy, fpu.StateFrameKind);
        Assert.Equal(header ? 0u : restoredFpiar, fpu.Fpiar);
        Assert.Equal(data, fpu.LastStateFrameAddress);
    }

    [Theory]
    [InlineData(false, 0)] [InlineData(false, 1)] [InlineData(false, 2)] [InlineData(false, 3)]
    [InlineData(true, 0)] [InlineData(true, 1)] [InlineData(true, 2)] [InlineData(true, 3)]
    public void WarmMove16FaultKeepsBurstOrderAndWritebackData(bool write, int faultBeat)
    {
        var memory = new FaultBus();
        memory.Initialize(0x2000, 0x72ff, 2); // MOVEQ #-1,D1
        memory.Initialize(0x2002, 0xf6209000, 4); // MOVE16 (A0)+,(A1)+
        memory.Initialize(0x2006, 0x60f8, 2);
        memory.Initialize(8, Handler, 4);
        memory.Initialize(Handler, 0x4e73, 2);
        using var cpu = M68kJitCore.CreateM68040ForTesting(new ImmutableCodeBus(memory, 0x2008), enableV2: true);
        cpu.Reset(0x2000, 0x4700);
        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.A[0] = 0x4209;
        cpu.State.A[1] = 0x620d;
        for (var n = 0; n < 150; n++)
            cpu.ExecuteInstructions(3, cpu.State.Cycles + 1000, new Boundary());

        cpu.ResetForBenchmark(0x2000, 0x4700);
        cpu.State.CacheControlRegister = 0x8000;
        cpu.State.A[0] = 0x4209;
        cpu.State.A[1] = 0x620d;
        cpu.State.D[1] = 0;
        uint[] line = [0x89abcdef, 0x10203040, 0xfedcba98, 0x76543210];
        for (uint slot = 0; slot < line.Length; slot++)
        {
            memory.Initialize(0x4200 + slot * 4, line[slot], 4);
            memory.Initialize(0x6200 + slot * 4, 0, 4);
        }

        uint[] reads = [0x4208, 0x420c, 0x4200, 0x4204];
        uint[] writes = [0x620c, 0x6200, 0x6204, 0x6208];
        uint faultAddress = write ? writes[faultBeat] : reads[faultBeat];
        var v2Hits = cpu.Counters.V2TraceHits;
        var sequence = cpu.State.ExceptionSequence;
        var boundary = new Boundary(() => cpu.State.ExceptionSequence == sequence);
        memory.Accesses.Clear();
        memory.Arm(faultAddress, write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead);

        var executed = cpu.ExecuteInstructions(2, cpu.State.Cycles + 1000, boundary);

        Assert.True(cpu.Counters.V2TraceHits > v2Hits);
        Assert.Equal(Handler, cpu.State.ProgramCounter);
        Assert.Equal(2, cpu.State.LastExceptionVector);
        var rejected = Assert.Single(memory.Rejected);
        var frame = cpu.State.A[7];
        Assert.True(rejected.Address == faultAddress && rejected.Width == 4 &&
                    memory.Peek(frame + 6, 2) == 0x7008 && executed == 2 &&
                    boundary.Instructions == 2 && cpu.State.D[1] == uint.MaxValue,
            $"rejected={rejected.Address:X8}/{rejected.Width} frame={memory.Peek(frame + 6, 2):X4} executed={executed} callbacks={boundary.Instructions} D1={cpu.State.D[1]:X8}");
        Assert.Equal(reads.Take(write ? 4 : faultBeat),
            memory.Accesses.Where(access => !access.Write && access.Address is >= 0x4200 and < 0x4210)
                .Select(access => access.Address));
        Assert.Equal(writes.Take(write ? faultBeat : 0),
            memory.Accesses.Where(access => access.Write && access.Address is >= 0x6200 and < 0x6210)
                .Select(access => access.Address));
        Assert.Equal(write ? 0x6200u : 0x4200u, memory.Peek(frame + 20, 4));
        Assert.Equal(write ? 0x006du : 0x016du, memory.Peek(frame + 12, 2));
        Assert.Equal(write ? 0x4219u : 0x4209u, cpu.State.A[0]);
        Assert.Equal(write ? 0x621du : 0x620du, cpu.State.A[1]);
        Assert.Equal(write ? 0x2006u : 0x2002u, memory.Peek(frame + 2, 4));
        var completedWrites = writes.Take(write ? faultBeat : 0);
        for (uint slot = 0; slot < line.Length; slot++)
        {
            uint address = 0x6200 + slot * 4;
            Assert.Equal(completedWrites.Contains(address) ? line[slot] : 0u, memory.Peek(address, 4));
        }
        if (write)
        {
            Assert.Equal(0x6200u, memory.Peek(frame + 40, 4));
            for (uint slot = 0; slot < line.Length; slot++)
            {
                uint saved = memory.Peek(frame + 44 + slot * 4, 4);
                Assert.Equal(line[slot], saved);
                memory.Initialize(0x6200 + slot * 4, saved, 4); // Guest handler completes the write.
            }
        }

        Execute(cpu); // RTE
        Assert.Equal(write ? 0x2006u : 0x2002u, cpu.State.ProgramCounter);
        Assert.Equal(0x4700u, cpu.State.A[7]);
        if (!write)
            Execute(cpu); // Retry the source read.
        Assert.Equal(0x2006u, cpu.State.ProgramCounter);
        Assert.Equal(0x4219u, cpu.State.A[0]);
        Assert.Equal(0x621du, cpu.State.A[1]);
        for (uint slot = 0; slot < line.Length; slot++)
            Assert.Equal(line[slot], memory.Peek(0x6200 + slot * 4, 4));
    }

    [Theory, Trait("Suite", "Synthetic")]
    [InlineData("accurate")]
    [InlineData("v1")]
    [InlineData("v2")]
    public void WarmDispatchHaltsBothRteFallbackAndOperandFaultEntry(string engine)
    {
        var report = new CoverageBatch("68040", "access-double-fault-dispatch-" + engine);
        foreach (var form in new[] { "RTE", "MOVE.B.read", "MOVE.W.read", "MOVE.L.read", "MOVE.B.write", "MOVE.W.write", "MOVE.L.write" })
        foreach (var bank in new[] { "ISP", "MSP" })
        foreach (var ccr in new[] { 0, 31 })
        foreach (var alignment in new uint[] { 0, 1 })
        foreach (var stage in new[] { "stack", "vector" })
        for (var faultByte = 0; faultByte < (stage == "vector" ? 4 : form == "RTE" || engine == "accurate" ? 60 : 8); faultByte++)
        {
            var opcode = form switch { "RTE" => 0x4e73, "MOVE.B.read" => 0x1010, "MOVE.W.read" => 0x3010,
                "MOVE.L.read" => 0x2010, "MOVE.B.write" => 0x1080, "MOVE.W.write" => 0x3080, _ => 0x2080 };
            var write = form.EndsWith("write");
            var id = $"68040/access-double-fault/dispatch={engine}/form={form}/bank={bank}/align={alignment}/stage={stage}/byte={faultByte}/op={opcode:X4}/ccr={ccr:X2}";
            try
            {
                var bus = new FaultBus(); var executionBus = new ImmutableCodeBus(bus);
                bus.Initialize(0x2000, (uint)(form == "RTE" ? 0x3010 : opcode), 2); bus.Initialize(0x2002, 0x60fc, 2); // MOVE; BRA
                bus.Initialize(0x1000, 0x4e73, 2); bus.Initialize(0x1002, 0x4e71, 2);
                bus.Initialize(Handler, 0x4e73, 2); bus.Initialize(Handler + 2, 0x4e71, 2);
                bus.Initialize(0x5000, 0x747b, 2); bus.Initialize(0x5002, 0x4e71, 2);
                bus.Initialize(8, Handler, 4); bus.Initialize(0x4200, 0x1234, 2);
                IM68kCore core = engine == "accurate" ? M68kCoreFactory.Default.Create(M68kCpuModel.M68040, executionBus)
                    : M68kJitCore.CreateM68040ForTesting(executionBus, engine == "v2");
                using var disposable = core as IDisposable;
                core.Reset(0x2000, 0x4700); core.State.A[0] = 0x4200; core.State.CacheControlRegister = 0x8000;
                for (var n = 0; n < 300; n++) Execute(core);
                if (core is M68kJitCore warm && warm.Counters.TraceHits + warm.Counters.V2TraceHits == 0)
                    throw new InvalidOperationException("No actual compiled warm dispatch");
                // Keep compiled code, clear dispatch continuation from the warm loop.
                if (core is M68kJitCore prepared) prepared.ResetForBenchmark(form == "RTE" ? 0x1000u : 0x2000u, 0x4700);
                else core.Reset(form == "RTE" ? 0x1000u : 0x2000u, 0x4700);
                core.State.A[0] = 0x4200 + alignment; core.State.CacheControlRegister = 0x8000;
                var frame = (bank == "MSP" ? 0x7400u : 0x4700u) + alignment;
                core.State.SetInterruptStackPointer(0x4700 + alignment); core.State.SetMasterStackPointer(0x7400 + alignment);
                core.State.StatusRegister = (ushort)((bank == "MSP" ? 0x3000 : 0x2000) | ccr);
                core.State.ProgramCounter = form == "RTE" ? 0x1000u : 0x2000u;
                bus.Initialize(frame, 0x2000, 2); bus.Initialize(frame + 2, 0x6000, 4);
                bus.Initialize(frame + 6, 0x7008, 2); bus.Initialize(frame + 8, 0x12345678, 4);
                bus.Initialize(frame + 12, 0x1105, 2);
                var sequence = core.State.ExceptionSequence;
                var fallbacks = core is M68kJitCore j ? j.Counters.FallbackInstructions : 0;
                var sideExits = core is M68kJitCore j2 ? j2.Counters.SideExits : 0;
                bus.Arm(form == "RTE" ? frame : 0x4200 + alignment,
                    write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead);
                // Retain the original fault addresses for this matrix. The
                // compiled MOVE cases inject faults into the top eight bytes
                // of the format-7 frame.
                var stackStart = frame - (form == "RTE" || engine == "accurate" ? 60u : 8u);
                bus.Arm(stage == "vector" ? 8 + (uint)faultByte : stackStart + (uint)faultByte,
                    stage == "vector" ? M68kBusAccessKind.CpuDataRead : M68kBusAccessKind.CpuDataWrite);
                Execute(core);
                if (!core.State.Halted || core.State.Stopped || bus.Rejected.Count != 2 ||
                    bus.Accesses.Count != bus.Rejected[^1].AccessCount || core.State.ExceptionSequence != sequence + 1)
                    throw new InvalidOperationException($"Fatal entry: halted={core.State.Halted}, stopped={core.State.Stopped}, rejections={bus.Rejected.Count}, accesses={bus.Accesses.Count}, fatalAt={(bus.Rejected.Count > 0 ? bus.Rejected[^1].AccessCount : -1)}, sequence={core.State.ExceptionSequence - sequence}");
                var operandWidth = form == "RTE" || form.Contains(".W.") ? 2 :
                    form.Contains(".B.") || alignment == 1 ? 1 : 4;
                if (bus.Rejected[0].Width != operandWidth || bus.Rejected[0].Kind !=
                    (write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead))
                    throw new InvalidOperationException("Original operand access width/direction differs");
                if (core is M68kJitCore jit)
                {
                    if (form == "RTE" && jit.Counters.FallbackInstructions <= fallbacks)
                        throw new InvalidOperationException("RTE did not reach interpreter fallback");
                    if (form != "RTE" && (jit.Counters.FallbackInstructions != fallbacks || jit.Counters.SideExits <= sideExits))
                        throw new InvalidOperationException("Operand fault did not reach the compiled fault side exit");
                }
                var s = core.State; var d = (uint[])s.D.Clone(); var a = (uint[])s.A.Clone();
                var pc = s.ProgramCounter; var sr = s.StatusRegister; var accesses = bus.Accesses.Count;
                var memory = new Dictionary<uint, byte>(bus.Memory);
                core.RequestInterrupt(7, 31 * 4); core.BeginSubroutine(0x5000, 0x6000, 0x7000);
                core.SwitchTaskContext(new M68kCpuState());
                var batch = ((IM68kBatchCore)core).ExecuteInstructions(10, s.Cycles + 100, new Boundary());
                if (batch != 0 || !s.Halted || s.Stopped || !s.D.SequenceEqual(d) || !s.A.SequenceEqual(a) ||
                    s.ProgramCounter != pc || s.StatusRegister != sr || s.ExceptionSequence != sequence + 1 ||
                    bus.Accesses.Count != accesses || !memory.OrderBy(x => x.Key).SequenceEqual(bus.Memory.OrderBy(x => x.Key)))
                    throw new InvalidOperationException("Host entry resumed or changed fatal CPU state");
                bus.Disarm(); core.Reset(0x6000, 0x8000);
                core.BeginSubroutine(0x5000, 0x8000, 0x7000); Execute(core);
                if (s.Halted || s.Stopped || s.D[2] != 123 || s.ProgramCounter != 0x5002)
                    throw new InvalidOperationException("External reset did not restart execution");
                report.Record(id, "passing", null);
            }
            catch (Exception ex) { report.Record(id, "mismatching", ex.Message); }
        }
        report.Complete(output);
    }

    [Fact, Trait("Suite", "Synthetic")]
    public void EveryStackAndVectorByteCanHaltAccessFaultEntryUntilReset()
    {
        var bus = new FaultBus();
        var m = new SyntheticMachine(ModelSpec.All.Single(x => x.Id == "68040"), bus);
        var report = new CoverageBatch("68040", "rte-access-entry-double-fault");
        foreach (var bank in new[] { "ISP", "MSP" })
        foreach (var trace in Traces)
        for (var ccr = 0; ccr < 32; ccr++)
        foreach (var alignment in new uint[] { 0, 1 })
        foreach (var vbr in new uint[] { 0, 0x10000 })
        foreach (var firstOffset in new uint[] { 0, 8 })
        for (var secondByte = 0; secondByte < 64; secondByte++)
        {
            var id = $"68040/RTE/access-entry-double-fault/bank={bank}/T={trace:X4}/align={alignment}/VBR={vbr:X8}/first={firstOffset}/second={secondByte}/op=4E73/ccr={ccr:X2}";
            try
            {
                var frame = Prepare(m, bus, bank, trace, ccr, alignment, vbr);
                var before = ArchitecturalExpectation.Capture(m);
                var sequence = m.Core.State.ExceptionSequence;
                bus.Arm(frame + firstOffset, M68kBusAccessKind.CpuDataRead);
                bus.Arm(secondByte < 60 ? frame - 60 + (uint)secondByte : vbr + 8 + (uint)secondByte - 60,
                    secondByte < 60 ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead);
                m.Core.ExecuteInstruction();
                var s = m.Core.State;
                string? mismatch = null;
                if (!s.Halted || s.Stopped) mismatch = "Second access fault must halt, not STOP";
                else if (bus.Rejected.Count != 2 || bus.Accesses.Count != bus.Rejected[^1].AccessCount)
                    mismatch = "Expected two rejections and no bus transfer after the fatal rejection";
                else if (s.StatusRegister != (before.Sr & ~0xc000) || s.LastExceptionStatusRegister != before.Sr ||
                    s.LastExceptionStackedProgramCounter != SyntheticMachine.Code || s.LastExceptionVector != 2 ||
                    s.ExceptionSequence != sequence + 1 || s.M68040Mmu.BypassTranslation)
                    mismatch = "Fault entry SR/provenance/sequence or translation bypass differs";
                else if (!s.D.SequenceEqual(before.D) || !s.A.Take(7).SequenceEqual(before.A.Take(7)) ||
                    s.UserStackPointer != before.InactiveStackPointer ||
                    (bank == "ISP" ? s.MasterStackPointer != 0x7400 + alignment : s.InterruptStackPointer != 0x4700 + alignment))
                    mismatch = "Fault entry changed unrelated registers or inactive stacks";
                else if (s.A[7] < frame - 60 || s.A[7] > frame)
                    mismatch = "Partial frame escaped its bounded stack region";
                else if (bus.Accesses.Where(a => a.Write).Any(a => a.Kind != M68kBusAccessKind.CpuDataWrite ||
                    a.Address < frame - 60 || (ulong)a.Address + (uint)a.Width > frame))
                    mismatch = "Fault entry wrote outside the new frame";
                else if (before.Memory.Keys.Concat(bus.Memory.Keys).Distinct().Any(at =>
                    (at < frame - 60 || at >= frame) && before.Memory.GetValueOrDefault(at) != bus.Peek(at)))
                    mismatch = "Fault entry changed original frame or surrounding memory";
                if (mismatch == null)
                {
                    // Opaque partial state is frozen after HALT, not used to infer
                    // hardware stacking order. Ordinary host entry cannot restart it.
                    var frozen = ArchitecturalExpectation.Capture(m); frozen.Halted = true;
                    frozen.ExceptionVector = 2;
                    frozen.ControlChecks["exception sequence"] = (x => x.ExceptionSequence, sequence + 1);
                    frozen.ControlChecks["last opcode"] = (x => x.LastOpcode, s.LastOpcode);
                    var accesses = bus.Accesses.Count;
                    m.Core.ExecuteInstruction();
                    m.Core.RequestInterrupt(7, 31 * 4);
                    m.Core.BeginSubroutine(0x5000, 0x6000, 0x7000);
                    m.Core.SwitchTaskContext(new M68kCpuState());
                    var batch = ((IM68kBatchCore)m.Core).ExecuteInstructions(10, s.Cycles + 100, new Boundary());
                    mismatch = frozen.Verify(m);
                    if (mismatch == null && (batch != 0 || bus.Accesses.Count != accesses || bus.Rejected.Count != 2))
                        mismatch = "Halted CPU performed a transfer or executed a batch";
                }
                if (mismatch == null)
                {
                    bus.Disarm(); m.InitializePhysical(0x5000, 0x747b, 2); // MOVEQ #123,D2
                    m.InitializePhysical(0x5002, 0x4e71, 2);
                    m.Core.Reset(0x6000, 0x8000);
                    m.Core.BeginSubroutine(0x5000, 0x8000, 0x7000);
                    var reset = ArchitecturalExpectation.Capture(m); reset.Pc = 0x5002; reset.D[2] = 123;
                    m.Core.ExecuteInstruction(); mismatch = reset.Verify(m);
                }
                report.Record(id, mismatch == null ? "passing" : "mismatching", mismatch);
            }
            catch (Exception ex) { report.Record(id, "mismatching", ex.Message); }
        }
        report.Complete(output);
    }

    [Fact, Trait("Suite", "Synthetic")]
    public void HandlerValidationRefaultStartsANewException()
    {
        var bus = new FaultBus();
        var m = new SyntheticMachine(ModelSpec.All.Single(x => x.Id == "68040"), bus);
        var report = new CoverageBatch("68040", "rte-access-handler-refault");
        foreach (var bank in new[] { "ISP", "MSP" })
        foreach (var trace in Traces)
        for (var ccr = 0; ccr < 32; ccr++)
        foreach (var alignment in new uint[] { 0, 1 })
        foreach (var vbr in new uint[] { 0, 0x10000 })
        foreach (var offset in new uint[] { 0, 2, 6, 12, 8 })
        {
            var id = $"68040/RTE/access-handler-refault/bank={bank}/T={trace:X4}/align={alignment}/VBR={vbr:X8}/read={offset}/op=4E73/ccr={ccr:X2}";
            try
            {
                var frame = Prepare(m, bus, bank, trace, ccr, alignment, vbr);
                var before = ArchitecturalExpectation.Capture(m);
                var sequence = m.Core.State.ExceptionSequence;
                bus.Arm(frame, M68kBusAccessKind.CpuDataRead);
                m.Core.ExecuteInstruction();
                if (m.Core.State.Halted || m.Core.State.ProgramCounter != Handler || m.Core.State.A[7] != frame - 60)
                    throw new InvalidOperationException("First access-fault entry prerequisite failed");
                // Set CM to require the EA continuation read as well as header/SSW.
                // This is handler preparation, not an expectation derived from CPU output.
                m.InitializePhysical(frame - 60 + 12, 0x1145, 2);
                var e = ArchitecturalExpectation.Capture(m);
                bus.Arm(frame - 60 + offset, M68kBusAccessKind.CpuDataRead);
                var nested = frame - 120;
                e.A[7] = nested; if (bank == "MSP") e.MasterStackPointer = nested;
                e.Pc = Handler; e.ExceptionVector = 2;
                e.ControlChecks["new exception"] = (s => s.ExceptionSequence, sequence + 2);
                e.ControlChecks["handler PC saved"] = (s => s.LastExceptionStackedProgramCounter, Handler);
                e.ControlChecks["new fault rejected once"] = (_ => (uint)bus.Rejected.Count, 2);
                e.Write(nested, e.Sr, 2, m.Model); e.Write(nested + 2, Handler, 4, m.Model);
                e.Write(nested + 6, 0x7008, 2, m.Model);
                for (uint n = 8; n < 60; n++) e.MemoryMasks[nested + n] = 0;
                e.Write(nested + 12, offset is 2 or 8 ? 0x0105u : 0x0145u, 2, m.Model);
                e.MemoryMasks[nested + 12] = 0xff; e.MemoryMasks[nested + 13] = 0x7f;
                foreach (var at in new uint[] { 14, 16, 18 })
                { e.Write(nested + at, 0, 2, m.Model); e.MemoryMasks[nested + at + 1] = 0x80; }
                e.Write(nested + 20, frame - 60 + offset, 4, m.Model);
                for (uint n = 20; n < 24; n++) e.MemoryMasks[nested + n] = 0xff;
                m.Core.ExecuteInstruction();
                var mismatch = e.Verify(m);
                uint faultAddress = frame - 60 + offset;
                int firstWidth = offset is 2 or 8 ? (faultAddress & 3) switch { 0 => 4, 2 => 2, _ => 1 } : 2;
                if (mismatch == null && (m.Core.State.LastExceptionStatusRegister != (before.Sr & ~0xc000) ||
                    bus.Rejected[^1].Width != firstWidth))
                    mismatch = "Nested validation fault saved the wrong SR or used the wrong width";
                report.Record(id, mismatch == null ? "passing" : "mismatching", mismatch);
            }
            catch (Exception ex) { report.Record(id, "mismatching", ex.Message); }
        }
        report.Complete(output);
    }

    private static uint Prepare(SyntheticMachine m, FaultBus bus, string bank, ushort trace, int ccr, uint alignment, uint vbr)
    {
        bus.Disarm(); m.Reset(ccr);
        var frame = (bank == "MSP" ? 0x7400u : 0x4700u) + alignment;
        for (var n = -136; n < 80; n++) m.InitializePhysical(unchecked(frame + (uint)n), (uint)(n ^ 0x5a), 1);
        m.InitializePhysical(frame, 0x801fu ^ (uint)ccr, 2);
        m.InitializePhysical(frame + 2, 0x6000, 4); m.InitializePhysical(frame + 6, 0x7008, 2);
        m.InitializePhysical(frame + 8, 0x12345678, 4); m.InitializePhysical(frame + 12, 0x1105, 2);
        m.InitializePhysical(Handler, 0x4e73, 2); m.InitializePhysical(Handler + 2, 0x7001, 2);
        m.InitializePhysical(vbr + 8, Handler, 4);
        _ = SyntheticExecution.Prepare(m, [0x4e73]);
        m.Core.State.SetInterruptStackPointer(0x4700 + alignment);
        m.Core.State.SetMasterStackPointer(0x7400 + alignment);
        m.Core.State.StatusRegister = (ushort)((bank == "MSP" ? 0x3000 : 0x2000) | trace | ccr);
        m.Core.State.VectorBaseRegister = vbr;
        return frame;
    }

    internal class FaultBus : SparseRecordingBus, IM68kPhysicalAddressMap
    {
        private readonly List<(uint At, M68kBusAccessKind Kind, int Remaining)> holes = [];
        public List<(uint Address, int Width, M68kBusAccessKind Kind, int AccessCount)> Rejected { get; } = [];
        public void Disarm() { holes.Clear(); Rejected.Clear(); }
        public void Arm(uint at, M68kBusAccessKind kind, int occurrence = 1) => holes.Add((at, kind, occurrence));
        public bool IsCpuPhysicalAddressMapped(uint address, int byteCount, M68kBusAccessKind kind)
        {
            var i = holes.FindIndex(h => h.Kind == kind && unchecked(h.At - address) < byteCount);
            if (i < 0) return true;
            var hole = holes[i];
            if (hole.Remaining > 1)
            {
                holes[i] = (hole.At, hole.Kind, hole.Remaining - 1);
                return true;
            }
            holes.RemoveAt(i); Rejected.Add((address, byteCount, kind, Accesses.Count)); return false;
        }
    }

    private static void Execute(IM68kCore core)
    {
        if (core is M68kJitCore jit)
        {
            if (jit.ExecuteInstructions(1, core.State.Cycles + 1000, new Boundary()) != 1)
                throw new InvalidOperationException("Expected one instruction boundary");
        }
        else core.ExecuteInstruction();
    }

    private sealed class ImmutableCodeBus(FaultBus memory, uint loopEnd = 0x2004) : IM68kBus, IM68kJitBus, IM68kPhysicalAddressMap
    {
        public bool IsCpuPhysicalAddressMapped(uint address, int count, M68kBusAccessKind kind) => memory.IsCpuPhysicalAddressMapped(address, count, kind);
        public event Action<uint, int>? JitCodeRangeWritten { add { } remove { } }
        public bool IsJitCodeAddress(uint address, int count, M68kBusAccessKind kind) =>
            address >= 0x1000 && address + count <= 0x1004 || address >= 0x2000 && address + count <= loopEnd ||
            address >= 0x5000 && address + count <= 0x5004 || address >= Handler && address + count <= Handler + 4;
        public bool IsJitReadOnlyCodeAddress(uint address, int count, M68kBusAccessKind kind) => IsJitCodeAddress(address, count, kind);
        public ushort ReadJitCodeWord(uint address) => (ushort)memory.Peek(address, 2);
        public uint GetJitCodePageGeneration(uint address) => 0;
        public bool JitCodeRangeGenerationMatches(uint address, int count, uint first, uint last) => first == 0 && last == 0;
        public bool TryCaptureJitCodeSnapshot(uint address, int count, out M68kJitCodeSnapshot snapshot) { snapshot = default; return false; }
        public void ResetExternalDevices(long cycle) => memory.ResetExternalDevices(cycle);
        public byte ReadByte(uint address, ref long cycle, M68kBusAccessKind kind) => memory.ReadByte(address, ref cycle, kind);
        public ushort ReadWord(uint address, ref long cycle, M68kBusAccessKind kind) => memory.ReadWord(address, ref cycle, kind);
        public uint ReadLong(uint address, ref long cycle, M68kBusAccessKind kind) => memory.ReadLong(address, ref cycle, kind);
        public void WriteByte(uint address, byte value, ref long cycle, M68kBusAccessKind kind) => memory.WriteByte(address, value, ref cycle, kind);
        public void WriteWord(uint address, ushort value, ref long cycle, M68kBusAccessKind kind) => memory.WriteWord(address, value, ref cycle, kind);
        public void WriteLong(uint address, uint value, ref long cycle, M68kBusAccessKind kind) => memory.WriteLong(address, value, ref cycle, kind);
    }

    private sealed class RefusingInstructionBoundary : IM68kInstructionBoundary
    {
        public bool BeforeInstruction() => false;
        public void AfterInstruction(long previousCycle, long currentCycle) => throw new InvalidOperationException();
    }

    private sealed class Boundary(Func<bool>? shouldContinue = null, bool singleBatch = false) : IM68kBusAccessTraceBatchBoundary, IM68kPureCpuTraceBatchBoundary
    {
        public int Instructions { get; private set; }
        public int BusBatchInstructions { get; private set; }
        public int PureBatchInstructions { get; private set; }
        public bool BeforeInstruction() => shouldContinue?.Invoke() ?? true;
        public void AfterInstruction(long previousCycle, long currentCycle) => Instructions++;
        public bool TryBeginBusAccessTraceBatch(M68kCpuState state, long target, out long batchTarget) { batchTarget = target; return !singleBatch || (shouldContinue?.Invoke() ?? true); }
        public void AfterBusAccessTraceBatch(long previous, long current, int count)
        {
            BusBatchInstructions += count;
            Instructions += count;
        }
        public bool TryBeginPureCpuTraceBatch(M68kCpuState state, long target, out long batchTarget) { batchTarget = target; return !singleBatch || (shouldContinue?.Invoke() ?? true); }
        public void AfterPureCpuTraceBatch(long previous, long current, int count)
        {
            PureBatchInstructions += count;
            Instructions += count;
        }
    }
}
