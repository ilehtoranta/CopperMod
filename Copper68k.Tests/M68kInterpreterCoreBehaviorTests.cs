using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Copper68k;
namespace Copper68k.Tests;
public sealed class M68kInterpreterCoreBehaviorTests
{
	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan)]
	public void PostincrementWordEorPrefetchesTheOldSuccessorUnderContention(bool enableOpcodePlan, int dispatch)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedWordReadAddress = 0x1008,
			DelayedWordReadCycles = 2,
			DelayedInstructionFetchAddress = 0x1008,
			DelayedInstructionFetchCycles = 4
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0xB158, 0x4E71, 0x4E71));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[0] = 0x1008;
		cpu.State.D[0] = 0x3E00;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Collection(bus.CpuBusPhases,
			phase => Assert.Equal(M68kBusAccessKind.CpuDataRead, phase.AccessKind),
			phase => Assert.Equal(M68kBusAccessKind.CpuInstructionFetch, phase.AccessKind),
			phase => Assert.True(phase.IsWrite));
		Assert.All(bus.CpuBusPhases, phase => Assert.Equal(0x1008u, phase.Address));
		Assert.Equal(bus.CpuBusPhases[1].CompletedCycle, bus.CpuBusPhases[2].RequestedCycle);
		Assert.Equal(18, elapsed);
		Assert.Equal(0x7071, ReadWord(bus.Memory, 0x1008));
		Assert.Equal(0x100Au, cpu.State.A[0]);
		cpu.ExecuteInstruction();
		cpu.ExecuteInstruction();
		Assert.Equal(0x3E00u, cpu.State.D[0]);
	}

	[Fact]
	public void MoveqAddqAndDbraUseDocumentedControlFlow()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x70, 0x00); // MOVEQ #0,D0
		Write(bus.Memory, 0x1002, 0x72, 0x02); // MOVEQ #2,D1
		Write(bus.Memory, 0x1004, 0x52, 0x80); // ADDQ.L #1,D0
		Write(bus.Memory, 0x1006, 0x51, 0xC9, 0xFF, 0xFC); // DBRA D1,-4
		Write(bus.Memory, 0x100A, 0x4E, 0x75); // RTS
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x2000);
		bus.WriteLong(0x1FFC, 0xFFFF_FFFC);
		cpu.State.A[7] = 0x1FFC;
		for (var i = 0; i < 16 && cpu.State.ProgramCounter != 0xFFFF_FFFC; i++)
		{
			cpu.ExecuteInstruction();
		}
		Assert.Equal(0x0000_0003u, cpu.State.D[0]);
		Assert.True(cpu.State.Cycles > 0);
	}
	[Fact]
	public void PrefetchRequestsInstructionWordsSerially()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, 0x4E, 0x71); // NOP
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x2000);
		var cycles = cpu.ExecuteInstruction();
		Assert.Equal(4, cycles);
		Assert.Equal(
			new[] { (Address: 0x1000u, Cycle: 0L), (Address: 0x1002u, Cycle: 2L) },
			bus.InstructionFetchCycles.Take(2).ToArray());
	}
	[Fact]
	public void CpuBusPhaseTraceRecordsSerialPrefetchWords()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, 0x4E, 0x71); // NOP
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x2000);
		cpu.ExecuteInstruction();
		var fetches = bus.CpuBusPhases
			.Where(phase => phase.AccessKind == M68kBusAccessKind.CpuInstructionFetch)
			.Take(2)
			.ToArray();
		Assert.Equal(2, fetches.Length);
		Assert.Equal(0x1000u, fetches[0].InstructionProgramCounter);
		Assert.Equal(0x1000u, fetches[0].Address);
		Assert.Equal(M68kOperandSize.Word, fetches[0].Size);
		Assert.Equal(0, fetches[0].RequestedCycle);
		Assert.Equal(2, fetches[0].CompletedCycle);
		Assert.False(fetches[0].IsWrite);
		Assert.Equal(0x1000u, fetches[1].InstructionProgramCounter);
		Assert.Equal(0x1002u, fetches[1].Address);
		Assert.Equal(2, fetches[1].RequestedCycle);
		Assert.Equal(4, fetches[1].CompletedCycle);
	}
	[Fact]
	public void ImmediateExtensionConsumesQueuedPrefetchBeforeNextLookahead()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, 0x08, 0x00, 0x00, 0x0E); // BTST #14,D0
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x2000);
		cpu.State.D[0] = 0x4000;
		cpu.ExecuteInstruction();
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
		Assert.Equal(
			new[] { (Address: 0x1000u, Cycle: 0L), (Address: 0x1002u, Cycle: 2L), (Address: 0x1004u, Cycle: 4L) },
			bus.InstructionFetchCycles.Take(3).ToArray());
	}
	[Fact]
	public void TakenBranchFlushesQueuedPrefetch()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, 0x60, 0x04); // BRA.S target
		Write(bus.Memory, 0x1002, 0x70, 0x01); // stale queued word if branch fails to flush
		Write(bus.Memory, 0x1006, 0x70, 0x02); // target: MOVEQ #2,D0
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x2000);
		cpu.ExecuteInstruction();
		cpu.ExecuteInstruction();
		Assert.Equal(2u, cpu.State.D[0]);
		Assert.Equal(0x1008u, cpu.State.ProgramCounter);
		Assert.Contains(bus.InstructionFetchCycles, fetch => fetch.Address == 0x1006u);
	}
	[Fact]
	public void TakenDbraTargetExtensionWaitBlocksRetirement()
	{
		var bus = new CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1002,
			DelayedInstructionFetchOccurrence = 2,
			DelayedInstructionFetchCycles = 4
		};
		Write(bus.Memory, 0x1000, 0x51, 0xC8, 0xFF, 0xFE); // DBRA D0,$1000
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x2000);
		cpu.State.D[0] = 1;

		var elapsed = cpu.ExecuteInstruction();
		var fetches = bus.InstructionFetchCycles.ToArray();

		Assert.Equal(0x1000u, cpu.State.ProgramCounter);
		Assert.Equal(0u, cpu.State.D[0]);
		Assert.Equal(new uint[] { 0x1000, 0x1002, 0x1000, 0x1002 }, fetches.Select(fetch => fetch.Address));
		Assert.Equal(12, elapsed);
	}
	[Fact]
	public void TakenDbraCommittedTargetExtensionBlocksRetirementAndInterruptEntry()
	{
		var bus = new CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1002,
			DelayedInstructionFetchOccurrence = 2,
			DelayedInstructionFetchCycles = 16
		};
		Write(bus.Memory, 0x0064, 0x00, 0x00, 0x20, 0x00);
		Write(bus.Memory, 0x1000, 0x51, 0xC8, 0xFF, 0xFE);
		Write(bus.Memory, 0x2000, 0x4E, 0x71, 0x4E, 0x71);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.StatusRegister = M68kCpuState.Supervisor;
		cpu.State.D[0] = 1;

		var elapsed = cpu.ExecuteInstruction();
		var transition = ((IM68000PipelineStateTransfer)cpu).ExportM68000PipelineState();
		var extensionReadyCycle = transition.ReadyCycle1;

		Assert.Equal(extensionReadyCycle, elapsed);
		Assert.Equal(24, elapsed);
		Assert.Equal(2, transition.PrefetchCount);
		// The delayed transfer is irrevocable, but its completion is the fence.
		// Interrupt dispatch owns the six internal setup cycles exactly once.
		Assert.Equal(extensionReadyCycle, transition.ExceptionEntryNotBeforeCycle);
		var committedFetches = bus.InstructionFetchCycles.ToArray();

		var interruptPhaseStart = bus.CpuBusPhases.Count;
		cpu.RequestInterrupt(1, 0x0064);
		var lowPcWrite = bus.CpuBusPhases
			.Skip(interruptPhaseStart)
			.First(phase => phase.AccessKind == M68kBusAccessKind.CpuDataWrite);

		Assert.Equal(extensionReadyCycle + 6, lowPcWrite.RequestedCycle);
		Assert.Equal(committedFetches, bus.InstructionFetchCycles.Take(committedFetches.Length));
	}

	[Fact]
	public void TakenDbraIplAtEightCyclesBeforePollIsRecognizedAtThatPoll()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, 0x51, 0xC8, 0xFF, 0xFE); // DBRA D0,$1000
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.D[0] = 2;
		var recognition = Assert.IsAssignableFrom<IM68000InterruptRecognition>(cpu);

		cpu.ExecuteInstruction();
		var firstPoll = recognition.LastInterruptSampleCycle;
		var pinAssertCycle = firstPoll - 8;

		Assert.True(recognition.HasRecognizedInterrupt(
			pinLevel: 1,
			pinChangeCycle: pinAssertCycle,
			interruptMask: 0));
	}

	[Fact]
	public void IplAssertedAtFourCycleSetupBoundaryWaitsForNextPoll()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, 0x60, 0xFE); // BRA.S $1000
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		var recognition = Assert.IsAssignableFrom<IM68000InterruptRecognition>(cpu);

		cpu.ExecuteInstruction();
		var pollCycle = recognition.LastInterruptSampleCycle;

		Assert.True(recognition.HasRecognizedInterrupt(
			pinLevel: 1,
			pinChangeCycle: pollCycle - 5,
			interruptMask: 0));

		cpu.Reset(0x1000, 0x3000);
		cpu.ExecuteInstruction();
		pollCycle = recognition.LastInterruptSampleCycle;
		Assert.False(recognition.HasRecognizedInterrupt(
			pinLevel: 1,
			pinChangeCycle: pollCycle - 4,
			interruptMask: 0));
	}

	[Theory]
	[InlineData(1, 2L, 12)]
	[InlineData(2, 6L, 10)]
	public void TakenDbraKeepsImportedPhysicalBusTailAcrossQueueReplacement(
		int entryQueueCount,
		long secondWordReadyCycle,
		int expectedElapsed)
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, 0x51, 0xC8, 0xFF, 0xFE); // DBRA D0,$1000
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x2000);
		cpu.State.D[0] = 1;

		var pipeline = (IM68000PipelineStateTransfer)cpu;
		pipeline.ImportM68000PipelineState(new M68000PipelineState(
			PrefetchAddress: 0x1000,
			Word0: 0x51C8,
			Word1: 0xFFFE,
			ReadyCycle0: 0,
			ReadyCycle1: secondWordReadyCycle,
			DeferredBatchEligible0: false,
			DeferredBatchEligible1: false,
			PrefetchCount: entryQueueCount,
			ConsumeWithoutPrefetch: false,
			SkipRetirePrefetchTopUp: false,
			NextBusTransferCycle: 6,
			LastBusReadyCycle: 6,
			RetireBusCycle: 0,
			PendingInternalCycles: 0));

		var elapsed = cpu.ExecuteInstruction();
		var after = pipeline.ExportM68000PipelineState();

		Assert.Equal(expectedElapsed, elapsed);
		Assert.Equal(0x1000u, cpu.State.ProgramCounter);
		Assert.Equal(0u, cpu.State.D[0]);
		Assert.True(after.NextBusTransferCycle >= 6, $"tail moved backwards: {after.NextBusTransferCycle}");
		Assert.True(after.LastBusReadyCycle >= 6, $"ready moved backwards: {after.LastBusReadyCycle}");
		Assert.True(after.PrefetchCount >= 1, "taken DBRA must leave its target opcode available");
		Assert.Equal(0x1000u, after.PrefetchAddress);
	}

	[Fact]
	public void TakenDbraCancelsOnlyCancellablePendingPrefetch()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, 0x51, 0xC8, 0xFF, 0xFE); // DBRA D0,$1000
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x2000);
		cpu.State.D[0] = 1;

		var pipeline = (IM68000PipelineStateTransfer)cpu;
		pipeline.ImportM68000PipelineState(new M68000PipelineState(
			PrefetchAddress: 0x1000,
			Word0: 0x51C8,
			Word1: 0xFFFE,
			ReadyCycle0: 0,
			ReadyCycle1: 2,
			DeferredBatchEligible0: false,
			DeferredBatchEligible1: false,
			PrefetchCount: 2,
			ConsumeWithoutPrefetch: false,
			SkipRetirePrefetchTopUp: false,
			NextBusTransferCycle: 6,
			LastBusReadyCycle: 6,
			RetireBusCycle: 0,
			PendingInternalCycles: 0,
			HasPendingPrefetch: true,
			PendingPrefetchAddress: 0x1004,
			PendingPrefetchEarliestCycle: 10));

		cpu.ExecuteInstruction();
		var after = pipeline.ExportM68000PipelineState();

		Assert.False(after.HasPendingPrefetch);
		Assert.Equal(0x1000u, after.PrefetchAddress);
		Assert.True(after.NextBusTransferCycle >= 6, $"tail moved backwards: {after.NextBusTransferCycle}");
	}
	[Fact]
	public void ExpiredDbraReadsAbandonedTargetBeforeFallthroughRefill()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, 0x51, 0xC8, 0x00, 0x0E); // DBRA D0,$1010
		Write(bus.Memory, 0x1004, 0x4E, 0x71, 0x4E, 0x71); // fallthrough
		Write(bus.Memory, 0x1010, 0x7E, 0xAD);             // abandoned target
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x2000);
		cpu.State.D[0] = 0;

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(14, elapsed);
		Assert.Equal(0x1004u, cpu.State.ProgramCounter);
		Assert.Equal(0xFFFFu, cpu.State.D[0]);
		Assert.Equal(
			new uint[] { 0x1000, 0x1002, 0x1010, 0x1004, 0x1006 },
			bus.InstructionFetchCycles.Select(fetch => fetch.Address));
	}

	[Fact]
	public void ExpiredDisplacedDbraWithFreshTwoWordEntryQueueReadsTargetOnce()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, 0x51, 0xC8, 0x00, 0x0E); // DBRA D0,$1010
		Write(bus.Memory, 0x1004, 0x4E, 0x71, 0x4E, 0x71); // fallthrough
		Write(bus.Memory, 0x1010, 0x7E, 0xAD);             // abandoned target
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x2000);
		cpu.State.Cycles = 20;
		cpu.State.D[0] = 0;
		((IM68000PipelineStateTransfer)cpu).ImportM68000PipelineState(
			new M68000PipelineState(
				PrefetchAddress: 0x1000,
				Word0: 0x51C8,
				Word1: 0x000E,
				ReadyCycle0: 16,
				ReadyCycle1: 20,
				DeferredBatchEligible0: false,
				DeferredBatchEligible1: false,
				PrefetchCount: 2,
				ConsumeWithoutPrefetch: false,
				SkipRetirePrefetchTopUp: false,
				NextBusTransferCycle: 20,
				LastBusReadyCycle: 20,
				RetireBusCycle: 20,
				PendingInternalCycles: 0));
		var phaseStart = bus.InstructionFetchCycles.Count;

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(14, elapsed);
		Assert.Equal(0x1004u, cpu.State.ProgramCounter);
		Assert.Equal(0xFFFFu, cpu.State.D[0]);
		Assert.Equal(
			new uint[] { 0x1010, 0x1004, 0x1006 },
			bus.InstructionFetchCycles
				.Skip(phaseStart)
				.Select(fetch => fetch.Address));
	}

	[Fact]
	public void ExpiredSelfLoopDbraWithFreshTwoWordEntryQueueReadsAbandonedTargetOnce()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, 0x51, 0xC8, 0xFF, 0xFE); // DBRA D0,$1000
		Write(bus.Memory, 0x1004, 0x4E, 0x71, 0x4E, 0x71); // fallthrough
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x2000);
		cpu.State.Cycles = 20;
		cpu.State.D[0] = 0;
		((IM68000PipelineStateTransfer)cpu).ImportM68000PipelineState(
			new M68000PipelineState(
				PrefetchAddress: 0x1000,
				Word0: 0x51C8,
				Word1: 0xFFFE,
				ReadyCycle0: 16,
				ReadyCycle1: 20,
				DeferredBatchEligible0: false,
				DeferredBatchEligible1: false,
				PrefetchCount: 2,
				ConsumeWithoutPrefetch: false,
				SkipRetirePrefetchTopUp: false,
				NextBusTransferCycle: 20,
				LastBusReadyCycle: 20,
				RetireBusCycle: 20,
				PendingInternalCycles: 0));
		var phaseStart = bus.InstructionFetchCycles.Count;

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(14, elapsed);
		Assert.Equal(0x1004u, cpu.State.ProgramCounter);
		Assert.Equal(0xFFFFu, cpu.State.D[0]);
		Assert.Equal(
			new uint[] { 0x1000, 0x1004, 0x1006 },
			bus.InstructionFetchCycles
				.Skip(phaseStart)
				.Select(fetch => fetch.Address));
	}
	[Fact]
	public void ExpiredDbraWaitsForCommittedFallthroughExtensionRead()
	{
		var bus = new CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1006,
			DelayedInstructionFetchCycles = 8
		};
		Write(bus.Memory, 0x1000, 0x51, 0xC8, 0x00, 0x0E); // DBRA D0,$1010
		Write(bus.Memory, 0x1004, 0x4E, 0x71, 0x4E, 0x71); // fallthrough
		Write(bus.Memory, 0x1010, 0x7E, 0xAD);             // abandoned target
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x2000);
		cpu.State.D[0] = 0;

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(18, elapsed);
		Assert.Equal(0x1004u, cpu.State.ProgramCounter);
		Assert.Equal(0x1006u, bus.InstructionFetchCycles[^1].Address);
	}
	[Theory]
	[InlineData((int)M68kOpcodePlanDispatch.Scalar)]
	[InlineData((int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData((int)M68kOpcodePlanDispatch.PackedPlan)]
	public void MoveWordPredecrementAddressErrorFramesPrefetchedFallthroughWord(int dispatchValue)
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, Words(0x312E, 0x0000, 0x7EC5)); // MOVE.W 0(A6),-(A0)
		bus.WriteLong(0x000C, 0x0000_4000);
		Write(bus.Memory, 0x2000, 0xA1, 0xCA);
		var dispatch = (M68kOpcodePlanDispatch)dispatchValue;
		var cpu = new M68kInterpreter(
			bus,
			new M68kCpuState(),
			instructionFrequency: null,
			enableInstructionFetchWindow: true,
			enableCpuBusPhaseTrace: true,
			enableOpcodePlan: dispatch != M68kOpcodePlanDispatch.Scalar,
			opcodePlanDispatch: dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.A[0] = 0x3003;
		cpu.State.A[6] = 0x2000;

		cpu.ExecuteInstruction();

		Assert.Equal(3, cpu.State.LastExceptionVector);
		Assert.Equal(0x3001u, cpu.State.A[0]);
		Assert.Equal(0x7EC5, ReadWord(bus.Memory, 0x7FF8));
	}

	[Theory]
	[InlineData(0, 0xB039, -2, true)]
	[InlineData(1, 0xB039, -2, true)]
	[InlineData(2, 0xB039, -2, true)]
	[InlineData(0, 0xB079, -2, true)]
	[InlineData(1, 0xB079, -2, true)]
	[InlineData(2, 0xB079, -2, true)]
	[InlineData(0, 0xB039, 2, false)]
	[InlineData(1, 0xB039, 2, false)]
	[InlineData(2, 0xB039, 2, false)]
	[InlineData(0, 0xB079, 2, false)]
	[InlineData(1, 0xB079, 2, false)]
	[InlineData(2, 0xB079, 2, false)]
	public void AbsoluteLongCompareSamplesIplBeforeOperandAndRefillsTheBranch(
		int dispatch, ushort opcode, int pinChangeFromSample, bool recognized)
	{
		var bus = new M68000CycleCountingBus
		{
			DataByteReadDelayCycles = 8,
			DelayedWordReadAddress = 0x2000,
			DelayedWordReadCycles = 8
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0, 0x2000, 0x6400, 8));
		Write(bus.Memory, 0x2000, Words(0x8000));
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		Assert.Equal(new uint[] { 0x1008, 0x100A, 0x2000, 0x100C }, phases.Select(phase => phase.Address));
		Assert.Equal(M68kBusAccessKind.CpuDataRead, phases[2].AccessKind);
		var recognition = (IM68000InterruptRecognition)cpu;
		var sample = phases[1].CompletedCycle;
		Assert.Equal(sample, recognition.LastInterruptSampleCycle);
		Assert.Equal(recognized, recognition.HasRecognizedInterrupt(3, sample + pinChangeFromSample, 0));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Carry));
		Assert.Equal(0x100Au, cpu.State.ProgramCounter);
	}

	[Theory]
	[InlineData(-1, false, -2, true)]
	[InlineData(0, false, -2, true)]
	[InlineData(1, false, 2, false)]
	[InlineData(2, false, 2, false)]
	[InlineData(-1, true, -2, true)]
	[InlineData(0, true, -2, true)]
	[InlineData(1, true, -2, true)]
	[InlineData(2, true, -2, true)]
	[InlineData(-1, true, 2, false)]
	[InlineData(0, true, 2, false)]
	[InlineData(1, true, 2, false)]
	[InlineData(2, true, 2, false)]
	public void ImmediateMemoryBtstSamplesIplBeforeTheWaitedOperand(
		int dispatch, bool absoluteLong, int pinChangeFromSample, bool recognized)
	{
		var bus = new M68000CycleCountingBus { DataByteReadDelayCycles = 8 };
		var program = absoluteLong
			? Words(0x6002, 0x4E71, 0x0839, 5, 0, 0x2000, 0x6602, 0x4E71)
			: Words(0x6002, 0x4E71, 0x0810, 5, 0x6602, 0x4E71);
		Write(bus.Memory, 0x1000, program);
		bus.Memory[0x2000] = 0x20;
		using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
			dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[0] = 0x2000;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		uint[] expected = absoluteLong ? [0x1008, 0x100A, 0x100C, 0x2000, 0x100E] : [0x1008, 0x2000, 0x100A];
		Assert.Equal(expected, bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(M68kBusAccessKind.CpuDataRead, bus.CpuBusPhases[^2].AccessKind);
		var recognition = (IM68000InterruptRecognition)cpu;
		var sample = bus.CpuBusPhases[^3].CompletedCycle;
		Assert.Equal(sample, recognition.LastInterruptSampleCycle);
		Assert.Equal(recognized, recognition.HasRecognizedInterrupt(3, sample + pinChangeFromSample, 0));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public void WordDisplacementTestRefillsBeforeTheBranchAfterAWaitedOperand(int dispatch)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedWordReadAddress = 0x2008,
			DelayedWordReadCycles = 10
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x4A6C, 8, 0x6740, 0x4E71));
		Write(bus.Memory, 0x2008, Words(0x3000));
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.A[4] = 0x2000;
		cpu.State.StatusRegister = 0x2000;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		Assert.Equal(new uint[] { 0x1008, 0x2008, 0x100A }, phases.Select(phase => phase.Address));
		Assert.Equal(M68kBusAccessKind.CpuDataRead, phases[1].AccessKind);
		Assert.Equal(M68kBusAccessKind.CpuInstructionFetch, phases[2].AccessKind);
		var recognition = (IM68000InterruptRecognition)cpu;
		Assert.Equal(phases[0].CompletedCycle, recognition.LastInterruptSampleCycle);
		Assert.True(recognition.HasRecognizedInterrupt(3, phases[0].CompletedCycle - 2, 0));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
		Assert.Equal(0x1008u, cpu.State.ProgramCounter);
	}

	[Theory]
	[InlineData(0, false)]
	[InlineData(0, true)]
	[InlineData(1, false)]
	[InlineData(1, true)]
	[InlineData(2, false)]
	[InlineData(2, true)]
	public void WordIndirectTestRefillsBeforeTheBranchAfterAWaitedOperand(int dispatch, bool postIncrement)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedWordReadAddress = 0x2000,
			DelayedWordReadCycles = 10
		};
		ushort testOpcode = postIncrement ? (ushort)0x4A59 : (ushort)0x4A51;
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, testOpcode, 0x6B02, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2000, Words(3));
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.A[1] = 0x2000;
		cpu.ExecuteInstruction();
		var opcodeReady = bus.CpuBusPhases[^1].CompletedCycle;
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		Assert.Equal(new uint[] { 0x2000, 0x1008 }, bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(M68kBusAccessKind.CpuDataRead, bus.CpuBusPhases[0].AccessKind);
		Assert.Equal(M68kBusAccessKind.CpuInstructionFetch, bus.CpuBusPhases[1].AccessKind);
		Assert.Equal(opcodeReady, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(postIncrement ? 0x2002u : 0x2000u, cpu.State.A[1]);
		Assert.Equal(0x1006u, cpu.State.ProgramCounter);
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		Assert.Equal(0x1008u, cpu.State.ProgramCounter);
		Assert.Equal(0x100Au, Assert.Single(bus.CpuBusPhases).Address);
	}

	[Theory]
	[InlineData(0, 0)]
	[InlineData(0, 10)]
	[InlineData(1, 0)]
	[InlineData(1, 10)]
	[InlineData(2, 0)]
	[InlineData(2, 10)]
	public void ByteDisplacementTestRefillsBeforeTheFollowingWordBranch(int dispatch, int readWait)
	{
		var bus = new M68000CycleCountingBus { DataByteReadDelayCycles = readWait };
		Write(bus.Memory, 0x1000, Words(
			0x6002, 0x4E71, 0x4A2D, 0x0009, 0x6700, 0x0008, 0x4E71, 0x4E71));
		bus.Memory[0x2009] = 0xF0;
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.A[5] = 0x2000;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		Assert.Equal(new uint[] { 0x1008, 0x2009, 0x100A }, bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(M68kBusAccessKind.CpuDataRead, bus.CpuBusPhases[1].AccessKind);
		Assert.Equal(M68kBusAccessKind.CpuInstructionFetch, bus.CpuBusPhases[2].AccessKind);
		Assert.Equal(bus.CpuBusPhases[0].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(0x1008u, cpu.State.ProgramCounter);
		Assert.Equal(0, cpu.State.StatusRegister & M68kCpuState.Zero);

		bus.CpuBusPhases.Clear();
		cpu.ExecuteInstruction();
		Assert.Equal(0x100Cu, cpu.State.ProgramCounter);
		Assert.Equal(new uint[] { 0x100C, 0x100E }, bus.CpuBusPhases.Select(phase => phase.Address));
	}

	[Theory]
	[InlineData(0, false)]
	[InlineData(0, true)]
	[InlineData(1, false)]
	[InlineData(1, true)]
	[InlineData(2, false)]
	[InlineData(2, true)]
	public void WordMemoryCompareCommitsFallthroughPrefetchBeforeTakenBranch(int dispatch, bool displacement)
	{
		uint operand = displacement ? 0x2008u : 0x2000u;
		uint branch = displacement ? 0x1008u : 0x1006u;
		var bus = new M68000CycleCountingBus
		{
			DelayedWordReadAddress = operand,
			DelayedWordReadCycles = 10
		};
		var program = displacement
			? Words(0x6002, 0x4E71, 0xB46B, 8, 0x6C04, 0x4E71, 0x4E71, 0x4E71, 0x4E71)
			: Words(0x6002, 0x4E71, 0xB453, 0x6C04, 0x4E71, 0x4E71, 0x4E71, 0x4E71);
		Write(bus.Memory, 0x1000, program);
		Write(bus.Memory, (int)operand, Words(0x1000));
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.A[3] = 0x2000;
		cpu.State.D[2] = 0x1001;
		cpu.ExecuteInstruction();
		var opcodeReady = bus.CpuBusPhases[^1].CompletedCycle;
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		uint[] expected = displacement ? [branch, operand, branch + 2] : [operand, branch + 2];
		Assert.Equal(expected, bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(M68kBusAccessKind.CpuDataRead, bus.CpuBusPhases[^2].AccessKind);
		Assert.Equal(M68kBusAccessKind.CpuInstructionFetch, bus.CpuBusPhases[^1].AccessKind);
		var sample = displacement ? bus.CpuBusPhases[0].CompletedCycle : opcodeReady;
		Assert.Equal(sample, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		Assert.Equal(branch + 6, cpu.State.ProgramCounter);
		Assert.Equal(new[] { branch + 6, branch + 8 }, bus.CpuBusPhases.Select(phase => phase.Address));
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public void AbsoluteLongByteAddCommitsTheWaitedRefillBeforeWritingMemory(int dispatch)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x100C,
			DelayedInstructionFetchCycles = 10
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0xD139, 0, 0x2000, 0x4E71, 0x4E71));
		bus.Memory[0x2000] = 2;
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.D[0] = 3;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		Assert.Equal(new uint[] { 0x1008, 0x100A, 0x2000, 0x100C, 0x2000 }, phases.Select(phase => phase.Address));
		Assert.Equal(M68kBusAccessKind.CpuDataRead, phases[2].AccessKind);
		Assert.Equal(M68kBusAccessKind.CpuInstructionFetch, phases[3].AccessKind);
		Assert.Equal(M68kBusAccessKind.CpuDataWrite, phases[4].AccessKind);
		Assert.Equal(phases[1].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(5, bus.Memory[0x2000]);
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public void IndexedMovemSpendsItsAddressClocksBeforeTheSuccessorRefill(int dispatch)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1008,
			DelayedInstructionFetchCycles = 10
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x4CB1, 0x0003, 0x4000, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2004, Words(0x8001, 0x0002, 0x1111));
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.A[1] = 0x2000;
		cpu.State.D[4] = 4;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		Assert.Equal(new uint[] { 0x1008, 0x100A, 0x2004, 0x2006, 0x2008, 0x100C }, phases.Select(phase => phase.Address));
		Assert.Equal(phases[0].CompletedCycle + 2, phases[1].RequestedCycle);
		Assert.Equal(0xFFFF8001u, cpu.State.D[0]);
		Assert.Equal(2u, cpu.State.D[1]);
		Assert.Equal(0x2000u, cpu.State.A[1]);
	}

	[Theory]
	[InlineData(0, false)]
	[InlineData(0, true)]
	[InlineData(1, false)]
	[InlineData(1, true)]
	[InlineData(2, false)]
	[InlineData(2, true)]
	public void PostincrementMovemDefersInterruptThatArrivesDuringTheLoads(int dispatch, bool longOperands)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1008,
			DelayedInstructionFetchCycles = 10
		};
		var opcode = longOperands ? (ushort)0x4CDF : (ushort)0x4C9F;
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x0001, 0x4E75, 0x4E71));
		Write(bus.Memory, 0x8000, longOperands ? Words(0xCAFE, 0x1234, 0, 0x1100) : Words(0xCAFE, 0, 0x1100));
		Write(bus.Memory, 0x1100, Words(0x4E71, 0x4E71));
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		var interrupt = (IM68000InterruptRecognition)cpu;
		Assert.Equal(0x1008u, phases[0].Address);
		Assert.Equal(0x100Au, phases[^1].Address);
		Assert.Equal(0x1008u, cpu.State.ProgramCounter);
		Assert.InRange(interrupt.LastInterruptSampleCycle, 0, phases[0].RequestedCycle);
		var pinRise = phases[1].CompletedCycle;
		Assert.False(interrupt.HasRecognizedInterrupt(6, pinRise, 0));

		cpu.ExecuteInstruction();

		Assert.Equal(0x1100u, cpu.State.ProgramCounter);
		Assert.True(interrupt.HasRecognizedInterrupt(6, pinRise, 0));
	}

	[Fact]
	public void CpuDataReadWaitsBehindPendingPrefetch()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, 0x30, 0x10); // MOVE.W (A0),D0
		Write(bus.Memory, 0x2000, 0x12, 0x34);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.A[0] = 0x2000;
		cpu.ExecuteInstruction();
		Assert.Equal(0x1234u, cpu.State.D[0] & 0xFFFF);
		Assert.Contains((Address: 0x2000u, Cycle: 4L), bus.DataReadCycles);
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public void LongAddressRegisterMoveSamplesIplBeforeTheDisplacedWrite(int dispatch)
	{
		var bus = new M68000CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x2D4A, 4, 0x4E71, 0x4E71));
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.A[2] = 0x12345678;
		cpu.State.A[6] = 0x2000;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		Assert.Equal(new uint[] { 0x1008, 0x2004, 0x100A }, phases.Select(phase => phase.Address));
		Assert.Equal(M68kBusAccessKind.CpuDataWrite, phases[1].AccessKind);
		Assert.Equal(phases[0].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(0x1234, ReadWord(bus.Memory, 0x2004));
		Assert.Equal(0x5678, ReadWord(bus.Memory, 0x2006));
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public void LongMovemToDisplacementRefillsAfterRegisterWrites(int dispatch)
	{
		var bus = new M68000CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x48EB, 0x0003, 4, 0x4E71, 0x4E71));
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.D[0] = 0x12345678;
		cpu.State.D[1] = 0xABCDEF01;
		cpu.State.A[3] = 0x2000;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		Assert.Equal(new uint[] { 0x1008, 0x100A, 0x2004, 0x2008, 0x100C },
			phases.Select(phase => phase.Address));
		Assert.Equal(M68kBusAccessKind.CpuDataWrite, phases[2].AccessKind);
		Assert.Equal(M68kBusAccessKind.CpuDataWrite, phases[3].AccessKind);
		Assert.Equal(phases[3].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public void LongMovemToPredecrementRefillsAfterRegisterWrites(int dispatch)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1006,
			DelayedInstructionFetchCycles = 12
		};
		Write(bus.Memory, 0x1000, Words(0x4E71, 0x48E3, 0xC000, 0x4E71, 0x4E71));
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.D[0] = 0x12345678;
		cpu.State.D[1] = 0xABCDEF01;
		cpu.State.A[3] = 0x2010;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		Assert.Equal(new uint[] { 0x1004, 0x1006, 0x200E, 0x200C, 0x200A, 0x2008, 0x1008 },
			phases.Select(phase => phase.Address));
		Assert.Equal(phases[5].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(0x2008u, cpu.State.A[3]);
		Assert.Equal(0xABCD, ReadWord(bus.Memory, 0x200C));
		Assert.Equal(0xEF01, ReadWord(bus.Memory, 0x200E));
		Assert.Equal(0x1234, ReadWord(bus.Memory, 0x2008));
		Assert.Equal(0x5678, ReadWord(bus.Memory, 0x200A));
	}

	[Theory]
	[InlineData(0, 0)]
	[InlineData(0, 10)]
	[InlineData(1, 0)]
	[InlineData(1, 10)]
	[InlineData(2, 0)]
	[InlineData(2, 10)]
	public void WordDisplacementAddSourceRefillsBeforeTheFollowingMemoryRead(int dispatch, int wait)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedWordReadAddress = 0x2040,
			DelayedWordReadCycles = wait,
			DelayedInstructionFetchAddress = 0x100A,
			DelayedInstructionFetchCycles = 8
		};
		Write(bus.Memory, 0x1000, Words(
			0x6002, 0x4E71,
			0xD068, 0x0020, // ADD.W $20(A0),D0
			0x3229, 0x0004, // MOVE.W $4(A1),D1
			0x4E71, 0x4E71));
		Write(bus.Memory, 0x2040, Words(6));
		Write(bus.Memory, 0x2104, Words(0x1234, 0, 0x5678));
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.A[0] = 0x2020;
		cpu.State.A[1] = 0x2100;
		cpu.State.D[0] = 3;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		Assert.Equal(new uint[] { 0x1008, 0x2040, 0x100A }, phases.Select(phase => phase.Address));
		Assert.Equal(M68kBusAccessKind.CpuDataRead, phases[1].AccessKind);
		Assert.Equal(M68kBusAccessKind.CpuInstructionFetch, phases[2].AccessKind);
		Assert.Equal(phases[0].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(9u, cpu.State.D[0]);
		Write(bus.Memory, 0x100A, Words(8));

		cpu.ExecuteInstruction();

		Assert.Equal(0x1234u, cpu.State.D[1]);
	}

	public static TheoryData<int, ushort, ushort> WordMemoryAluSourceCases()
	{
		var cases = new TheoryData<int, ushort, ushort>();
		(ushort Opcode, ushort Result)[] operations =
			[(0xD040, 9), (0x9040, 0xFFFD), (0xC040, 2), (0x8040, 7), (0xB040, 3)];
		int[] addressForms = [0x10, 0x18, 0x20, 0x28, 0x30, 0x38, 0x39, 0x3A, 0x3B];
		for (var dispatch = 0; dispatch < 3; dispatch++)
			foreach (var (opcode, result) in operations)
				foreach (var addressForm in addressForms)
					cases.Add(dispatch, (ushort)(opcode | addressForm), result);
		return cases;
	}

	[Theory]
	[MemberData(nameof(WordMemoryAluSourceCases))]
	public void WordMemoryAluSourceRefillsTheQueueAfterTheWaitedRead(int dispatch, ushort opcode, ushort result)
	{
		const uint operand = 0x1060;
		var addressForm = opcode & 0x3F;
		(ushort[] Extension, uint AddressRegister) address = addressForm switch
		{
			0x10 or 0x18 => ([], operand),
			0x20 => ([], operand + 2),
			0x28 => ([4], operand - 4),
			0x30 => ([0x1003], operand - 4), // 3(A0,D1.W) with D1 = 1.
			0x38 => ([0x1060], 0),
			0x39 => ([0, 0x1060], 0),
			0x3A => ([0x005A], 0), // PC = $1006 at the extension.
			_ => ([0x1059], 0)
		};
		var extensionCount = address.Extension.Length;
		var refillAddress = 0x1008u + (uint)(extensionCount * 2);
		var bus = new M68000CycleCountingBus
		{
			DelayedWordReadAddress = operand,
			DelayedWordReadCycles = 10,
			DelayedInstructionFetchAddress = refillAddress,
			DelayedInstructionFetchCycles = 8
		};
		Write(bus.Memory, 0x1000, Words([0x6002, 0x4E71, opcode, .. address.Extension, 0x4E71, 0x4E71]));
		Write(bus.Memory, (int)operand, Words(6));
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.A[0] = address.AddressRegister;
		cpu.State.D[0] = 3;
		cpu.State.D[1] = 1;
		cpu.ExecuteInstruction();
		var queuedFetch = bus.CpuBusPhases[^1];
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		Assert.Equal(extensionCount + 2, phases.Count);
		Assert.All(phases.Take(extensionCount), phase => Assert.Equal(M68kBusAccessKind.CpuInstructionFetch, phase.AccessKind));
		Assert.Equal((M68kBusAccessKind.CpuDataRead, operand), (phases[^2].AccessKind, phases[^2].Address));
		Assert.Equal((M68kBusAccessKind.CpuInstructionFetch, refillAddress), (phases[^1].AccessKind, phases[^1].Address));
		Assert.True(phases[^2].CompletedCycle <= phases[^1].RequestedCycle);
		var addressClocks = addressForm is 0x20 or 0x30 or 0x3B ? 2 : 0;
		Assert.Equal(queuedFetch.RequestedCycle + 4 + addressClocks, phases[0].RequestedCycle);
		var pollCycle = extensionCount != 0 ? phases[^3].CompletedCycle : queuedFetch.CompletedCycle + addressClocks;
		Assert.Equal(pollCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal((uint)result, cpu.State.D[0]);
		Assert.Equal(addressForm == 0x18 ? operand + 2 : addressForm == 0x20 ? operand : address.AddressRegister, cpu.State.A[0]);
	}

	[Theory]
	[InlineData(0, 0)]
	[InlineData(0, 10)]
	[InlineData(1, 0)]
	[InlineData(1, 10)]
	[InlineData(2, 0)]
	[InlineData(2, 10)]
	public void WordAddToIndirectMemoryRefillsBeforeWriteback(int dispatch, int dataReadWait)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedWordReadAddress = 0x1008,
			DelayedWordReadCycles = dataReadWait
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0xD150, 0x323C, 0x0004, 0x4E71));
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.A[0] = 0x1008;
		cpu.State.D[0] = 1;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		Assert.Equal(new uint[] { 0x1008, 0x1008, 0x1008 }, phases.Select(phase => phase.Address));
		Assert.Equal(new[] { M68kBusAccessKind.CpuDataRead, M68kBusAccessKind.CpuInstructionFetch,
			M68kBusAccessKind.CpuDataWrite }, phases.Select(phase => phase.AccessKind));
		Assert.Equal(5, ReadWord(bus.Memory, 0x1008));

		cpu.ExecuteInstruction();
		Assert.Equal(4u, cpu.State.D[1]);
	}

	public static TheoryData<int, ushort, ushort> WordMemoryAluCases()
	{
		var cases = new TheoryData<int, ushort, ushort>();
		(ushort Opcode, ushort Result)[] operations =
			[(0xD140, 9), (0x9140, 3), (0xC140, 2), (0x8140, 7), (0xB140, 5)];
		int[] addressForms = [0x10, 0x18, 0x20, 0x28, 0x30, 0x38, 0x39];
		for (var dispatch = 0; dispatch < 3; dispatch++)
			foreach (var (opcode, result) in operations)
				foreach (var addressForm in addressForms)
					cases.Add(dispatch, (ushort)(opcode | addressForm), result);
		return cases;
	}

	public static TheoryData<int, ushort, int> ByteMemoryBitModifyCases()
	{
		var cases = new TheoryData<int, ushort, int>();
		int[] addressForms = [0x10, 0x18, 0x20, 0x28, 0x30, 0x38, 0x39];
		foreach (var dispatch in new[] { -1, 0, 1, 2 })
			foreach (var bitSource in new[] { 0x0300, 0x0800 })
				foreach (var operation in new[] { 0x40, 0x80, 0xC0 })
					foreach (var form in addressForms)
						cases.Add(dispatch, (ushort)(bitSource | operation | (form < 0x38 ? form | 4 : form)), form);
		return cases;
	}

	[Theory]
	[MemberData(nameof(ByteMemoryBitModifyCases))]
	public void ByteBitModifyRefillsBetweenTheWaitedReadAndWrite(int dispatch, ushort opcode, int form)
	{
		const uint operand = 0x2000;
		(ushort[] Extension, uint AddressRegister) address = form switch
		{
			0x10 or 0x18 => ([], operand),
			0x20 => ([], operand + 1),
			0x28 => ([4], operand - 4),
			0x30 => ([0x2003], operand - 4), // 3(A4,D2.W) with D2 = 1.
			0x38 => ([0x2000], 0),
			_ => ([0, 0x2000], 0)
		};
		ushort[] immediate = (opcode & 0x0800) != 0 ? [1] : [];
		var extensionCount = immediate.Length + address.Extension.Length;
		var refillAddress = 0x1008u + (uint)(extensionCount * 2);
		var bus = new M68000CycleCountingBus
		{
			DataByteReadDelayCycles = 10,
			DelayedInstructionFetchAddress = refillAddress,
			DelayedInstructionFetchCycles = 8
		};
		Write(bus.Memory, 0x1000, Words([0x6002, 0x4E71, opcode, .. immediate, .. address.Extension, 0x4E71, 0x4E71]));
		var clearsBit = (opcode & 0xC0) == 0x80;
		bus.Memory[(int)operand] = clearsBit ? (byte)2 : (byte)0;
		using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
			dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[4] = address.AddressRegister;
		cpu.State.D[1] = cpu.State.D[2] = 1;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		Assert.Equal(extensionCount + 3, phases.Count);
		Assert.All(phases.Take(extensionCount), phase => Assert.Equal(M68kBusAccessKind.CpuInstructionFetch, phase.AccessKind));
		Assert.Equal((M68kBusAccessKind.CpuDataRead, operand), (phases[^3].AccessKind, phases[^3].Address));
		Assert.Equal((M68kBusAccessKind.CpuInstructionFetch, refillAddress), (phases[^2].AccessKind, phases[^2].Address));
		Assert.Equal((M68kBusAccessKind.CpuDataWrite, operand), (phases[^1].AccessKind, phases[^1].Address));
		Assert.True(phases[^3].CompletedCycle <= phases[^2].RequestedCycle);
		Assert.True(phases[^2].CompletedCycle <= phases[^1].RequestedCycle);
		Assert.True(((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle < phases[^3].CompletedCycle);
		Assert.Equal(clearsBit ? (byte)0 : (byte)2, bus.Memory[(int)operand]);
		Assert.Equal(!clearsBit, cpu.State.GetFlag(M68kCpuState.Zero));
		Assert.Equal(form == 0x18 ? operand + 1 : form == 0x20 ? operand : address.AddressRegister, cpu.State.A[4]);
	}

	[Theory]
	[InlineData(-1)]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public void ByteBitModifyUsesTheRefilledWordWhenItChangesInstructionMemory(int dispatch)
	{
		var bus = new M68000CycleCountingBus { DelayedInstructionFetchAddress = 0x1008, DelayedInstructionFetchCycles = 8 };
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x0354, 0x303C, 0x1234, 0x4E71));
		using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
			dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[4] = 0x1009;
		cpu.ExecuteInstruction();

		cpu.ExecuteInstruction(); // BCHG D1,(A4)
		Assert.Equal(0x1235, ReadWord(bus.Memory, 0x1008));

		cpu.ExecuteInstruction(); // MOVE.W #$1234,D0, with its operand already queued.
		Assert.Equal(0x1234u, cpu.State.D[0]);
	}

	[Theory]
	[InlineData(-1)]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public void ByteBitModifyIncrementsAfterReadAndPreservesMemoryWhenRefillFails(int dispatch)
	{
		var bus = new M68000CycleCountingBus { ThrowingInstructionFetchAddress = 0x1008 };
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x035C, 0x4E71, 0x4E71));
		using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
			dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[4] = 0x2000;
		cpu.State.StatusRegister &= unchecked((ushort)~M68kCpuState.Zero);
		cpu.ExecuteInstruction();

		Assert.Throws<InvalidOperationException>(() => cpu.ExecuteInstruction()); // BCHG D1,(A4)+
		Assert.Equal(0x2001u, cpu.State.A[4]);
		Assert.Equal(0, bus.Memory[0x2000]);
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
	}

	[Fact]
	public void ByteBitModifyClearWaitsTwoExtraClocksBeforeWriteback()
	{
		var change = Execute(0x0354); // BCHG D1,(A4)
		var clear = Execute(0x0394); // BCLR D1,(A4)
		Assert.Equal(change.Refill, clear.Refill);
		Assert.Equal(change.Write + 2, clear.Write);

		static (long Refill, long Write) Execute(ushort opcode)
		{
			var bus = new M68000CycleCountingBus
			{
				DataByteReadDelayCycles = 10,
				DelayedInstructionFetchAddress = 0x1008,
				DelayedInstructionFetchCycles = 8
			};
			Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x4E71, 0x4E71));
			using var cpu = new M68kInterpreter(bus);
			cpu.Reset(0x1000, 0x8000);
			cpu.State.A[4] = 0x2000;
			cpu.ExecuteInstruction();
			bus.CpuBusPhases.Clear();

			cpu.ExecuteInstruction();

			var refill = Assert.Single(bus.CpuBusPhases, phase => phase.Address == 0x1008);
			var write = Assert.Single(bus.CpuBusPhases, phase => phase.AccessKind == M68kBusAccessKind.CpuDataWrite);
			return (refill.RequestedCycle, write.RequestedCycle);
		}
	}

	[Theory]
	[MemberData(nameof(WordMemoryAluCases))]
	public void WordMemoryAluRefillsBetweenTheWaitedReadAndWrite(int dispatch, ushort opcode, ushort result)
	{
		const uint operand = 0x2000;
		var addressForm = opcode & 0x3F;
		(ushort[] Extension, uint AddressRegister) address = addressForm switch
		{
			0x10 or 0x18 => ([], operand),
			0x20 => ([], operand + 2),
			0x28 => ([4], operand - 4),
			0x30 => ([0x1003], operand - 4), // 3(A0,D1.W) with D1 = 1.
			0x38 => ([0x2000], 0),
			_ => ([0, 0x2000], 0)
		};
		var extensionCount = address.Extension.Length;
		var refillAddress = 0x1008u + (uint)(extensionCount * 2);
		var bus = new M68000CycleCountingBus
		{
			DelayedWordReadAddress = operand,
			DelayedWordReadCycles = 10,
			DelayedInstructionFetchAddress = refillAddress,
			DelayedInstructionFetchCycles = 8
		};
		Write(bus.Memory, 0x1000, Words([0x6002, 0x4E71, opcode, .. address.Extension, 0x4E71, 0x4E71]));
		Write(bus.Memory, (int)operand, Words(6));
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.A[0] = address.AddressRegister;
		cpu.State.D[0] = 3;
		cpu.State.D[1] = 1;
		cpu.ExecuteInstruction();
		var queuedFetch = bus.CpuBusPhases[^1];
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		Assert.Equal(extensionCount + 3, phases.Count);
		Assert.All(phases.Take(extensionCount), phase => Assert.Equal(M68kBusAccessKind.CpuInstructionFetch, phase.AccessKind));
		Assert.Equal((M68kBusAccessKind.CpuDataRead, operand), (phases[^3].AccessKind, phases[^3].Address));
		Assert.Equal((M68kBusAccessKind.CpuInstructionFetch, refillAddress), (phases[^2].AccessKind, phases[^2].Address));
		Assert.Equal((M68kBusAccessKind.CpuDataWrite, operand), (phases[^1].AccessKind, phases[^1].Address));
		Assert.True(phases[^2].CompletedCycle <= phases[^1].RequestedCycle);
		var firstTransferDelay = addressForm is 0x20 or 0x30 ? 6 : 4;
		Assert.Equal(queuedFetch.RequestedCycle + firstTransferDelay, phases[0].RequestedCycle);
		Assert.True(((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle < phases[^3].CompletedCycle);
		Assert.Equal(result, ReadWord(bus.Memory, (int)operand));
		Assert.Equal(addressForm == 0x18 ? operand + 2 : addressForm == 0x20 ? operand : address.AddressRegister, cpu.State.A[0]);
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public void LongTestPredecrementSpendsAddressTimeBeforeRead(int dispatch)
	{
		var bus = new M68000CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x4AA1, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x21FC, Words(0x8000, 0x0000));
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.A[1] = 0x2200;
		cpu.ExecuteInstruction();
		var previousFetch = bus.CpuBusPhases.Last(phase => phase.Address == 0x1006);
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		Assert.Equal(new uint[] { 0x21FC, 0x21FE, 0x1008 }, phases.Select(phase => phase.Address));
		Assert.Equal(previousFetch.RequestedCycle + 6, phases[0].RequestedCycle);
		Assert.Equal(phases[0].RequestedCycle + 4, phases[1].RequestedCycle);
		Assert.Equal(phases[1].RequestedCycle + 4, phases[2].RequestedCycle);
		Assert.Equal(0x21FCu, cpu.State.A[1]);
		Assert.True(cpu.State.GetFlag(M68kCpuState.Negative));
	}

	[Theory]
	[InlineData(0x4021)] // NEGX.B -(A1)
	[InlineData(0x4061)] // NEGX.W -(A1)
	[InlineData(0x4221)] // CLR.B -(A1)
	[InlineData(0x4261)] // CLR.W -(A1)
	[InlineData(0x4421)] // NEG.B -(A1)
	[InlineData(0x4461)] // NEG.W -(A1)
	[InlineData(0x4621)] // NOT.B -(A1)
	[InlineData(0x4661)] // NOT.W -(A1)
	[InlineData(0x4A21)] // TST.B -(A1)
	[InlineData(0x4A61)] // TST.W -(A1)
	public void ShortPredecrementUnarySpendsAddressTimeBeforeRead(ushort opcode)
	{
		var size = (opcode & 0x40) == 0 ? M68kOperandSize.Byte : M68kOperandSize.Word;
		var target = 0x2200u - (uint)size;
		var writesOperand = (opcode & 0xFF00) != 0x4A00;
		foreach (var dispatch in new[] { M68kOpcodePlanDispatch.Scalar, M68kOpcodePlanDispatch.KindTable, M68kOpcodePlanDispatch.PackedPlan })
		{
			var bus = new M68000CycleCountingBus();
			Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x4E71, 0x4E71));
			Write(bus.Memory, 0x21FE, Words(0x1234));
			using var cpu = CreateCycleParityCpu(bus, dispatch != M68kOpcodePlanDispatch.Scalar, dispatch);
			cpu.State.A[1] = 0x2200;
			cpu.ExecuteInstruction();
			var previousFetch = bus.CpuBusPhases.Last(phase => phase.Address == 0x1006);
			bus.CpuBusPhases.Clear();

			var cycles = cpu.ExecuteInstruction();

			var phases = bus.CpuBusPhases;
			Assert.Equal(writesOperand ? new[] { target, 0x1008u, target } : new[] { target, 0x1008u },
				phases.Select(phase => phase.Address));
			Assert.Equal(M68kBusAccessKind.CpuDataRead, phases[0].AccessKind);
			Assert.Equal(size, phases[0].Size);
			Assert.Equal(previousFetch.RequestedCycle + 6, phases[0].RequestedCycle);
			Assert.Equal(phases[0].RequestedCycle + 4, phases[1].RequestedCycle);
			if (writesOperand)
			{
				Assert.True(phases[2].IsWrite);
				Assert.Equal(phases[1].RequestedCycle + 4, phases[2].RequestedCycle);
			}
			Assert.Equal(target, cpu.State.A[1]);
			Assert.Equal(writesOperand ? 14 : 10, cycles);
		}
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public void DisplacedMuluReadsOperandBeforeSuccessorRefill(int dispatch)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1006,
			DelayedInstructionFetchCycles = 12
		};
		Write(bus.Memory, 0x1000, Words(0x4E71, 0xC6E8, 0x0004, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2004, Words(0x0003));
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.A[0] = 0x2000;
		cpu.State.D[3] = 2;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		Assert.Equal(new uint[] { 0x1004, 0x1006, 0x2004, 0x1008 },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(6u, cpu.State.D[3]);
	}

	[Theory]
	[InlineData(0, 0x47F2, 0, false)]
	[InlineData(1, 0x47F2, 12, false)]
	[InlineData(2, 0x47F2, 0, false)]
	[InlineData(0, 0x47FB, 12, false)]
	[InlineData(1, 0x47FB, 0, false)]
	[InlineData(2, 0x47FB, 12, false)]
	[InlineData(1, 0x47F2, 12, true)]
	[InlineData(2, 0x47FB, 0, true)]
	public void BriefIndexedLeaSpendsTwoClocksBeforeEachRefill(
		int dispatch, ushort opcode, int firstRefillWait, bool earlyFetchPublication)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1008,
			DelayedInstructionFetchCycles = firstRefillWait,
			ZeroWaitInstructionFetch = earlyFetchPublication,
			FastInstructionFetchBusTail = earlyFetchPublication
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x7004, 0x4E71, 0x4E71));
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.A[2] = 0x2400;
		cpu.State.D[7] = 0xABCDFEE0;
		cpu.ExecuteInstruction();
		var extensionFetch = bus.CpuBusPhases.Last(phase => phase.Address == 0x1006);
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		Assert.Equal(new uint[] { 0x1008, 0x100A }, phases.Select(phase => phase.Address));
		Assert.Equal(extensionFetch.RequestedCycle + 6, phases[0].RequestedCycle);
		Assert.Equal(phases[0].RequestedCycle + 6 + firstRefillWait, phases[1].RequestedCycle);
		// The phase trace records the address phase, four clocks before bus retirement.
		var extensionRetired = extensionFetch.RequestedCycle + 4;
		Assert.Equal(12 + firstRefillWait, cpu.State.Cycles - extensionRetired);
		Assert.Equal(opcode == 0x47F2 ? 0x22E4u : 0x0EEAu, cpu.State.A[3]);
	}

	[Theory]
	[InlineData(0, 0x1383)]
	[InlineData(1, 0x1383)]
	[InlineData(2, 0x1383)]
	[InlineData(0, 0x3383)]
	[InlineData(1, 0x3383)]
	[InlineData(2, 0x3383)]
	public void RegisterToIndexedMoveSpendsTwoClocksBeforeSuccessorFetch(int dispatch, ushort opcode)
	{
		var bus = new M68000CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x0000, 0x4E71, 0x4E71));
		using var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.A[1] = 0x2400;
		cpu.State.D[0] = 2;
		cpu.State.D[3] = 0xABCD1234;
		cpu.ExecuteInstruction();
		var extensionFetch = bus.CpuBusPhases.Last(phase => phase.Address == 0x1006);
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		Assert.Equal(0x1008u, phases[0].Address);
		Assert.Equal(M68kBusAccessKind.CpuInstructionFetch, phases[0].AccessKind);
		Assert.Equal(extensionFetch.RequestedCycle + 6, phases[0].RequestedCycle);
		Assert.Equal(0x2402u, phases[1].Address);
		Assert.Equal(M68kBusAccessKind.CpuDataWrite, phases[1].AccessKind);
		Assert.Equal(phases[0].RequestedCycle + 4, phases[1].RequestedCycle);
		Assert.Equal(opcode == 0x1383 ? 0x3400 : 0x1234, ReadWord(bus.Memory, 0x2402));
	}

	[Theory]
	[InlineData(0, 0x1039)]
	[InlineData(1, 0x1039)]
	[InlineData(2, 0x1039)]
	[InlineData(0, 0x4A39)]
	[InlineData(1, 0x4A39)]
	[InlineData(2, 0x4A39)]
	public void AbsoluteByteReadSamplesIplThenReadsBeforeFinalPrefetch(int dispatch, ushort opcode)
	{
		var bus = new M68000CycleCountingBus { DataByteReadDelayCycles = 10 };
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0, 0x2000, 0x4E71, 0x4E71));
		bus.Memory[0x2000] = 0x80;
		var cpu = new M68kInterpreter(bus, (M68kOpcodePlanDispatch)dispatch);
		cpu.Reset(0x1000, 0x3000);
		cpu.ExecuteInstruction();
		var before = bus.CpuBusPhases.Count;

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases.Skip(before).ToArray();
		Assert.Equal(new uint[] { 0x1008, 0x100A, 0x2000, 0x100C }, phases.Select(phase => phase.Address));
		Assert.Equal(M68kBusAccessKind.CpuDataRead, phases[2].AccessKind);
		Assert.Equal(phases[1].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.True(cpu.State.GetFlag(M68kCpuState.Negative));
		Assert.Equal(opcode == 0x1039 ? 0x80u : 0u, cpu.State.D[0]);
	}

	[Theory]
	[InlineData(0x2847, 0x1234ABCDu)] // MOVEA.L D7,A4
	[InlineData(0x3847, 0xFFFFABCDu)] // MOVEA.W D7,A4
	[InlineData(0x284B, 0x1234ABCDu)] // MOVEA.L A3,A4
	[InlineData(0x384B, 0xFFFFABCDu)] // MOVEA.W A3,A4
	public void RegisterMoveaSamplesIplBeforeRefillingTheQueue(ushort opcode, uint expected)
	{
		foreach (var dispatch in new[] { -1, 0, 1, 2 })
		{
			var bus = new M68000CycleCountingBus();
			Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x4E71, 0x4E71, 0x4E71));
			using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
				dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
			cpu.State.D[7] = cpu.State.A[3] = 0x1234ABCD;
			cpu.ExecuteInstruction();
			var queuedOpcode = bus.CpuBusPhases.Last(phase => phase.Address == 0x1006);
			bus.CpuBusPhases.Clear();

			cpu.ExecuteInstruction();

			var recognition = (IM68000InterruptRecognition)cpu;
			var refill = Assert.Single(bus.CpuBusPhases);
			Assert.Equal(0x1008u, refill.Address);
			Assert.Equal(queuedOpcode.CompletedCycle, recognition.LastInterruptSampleCycle);
			Assert.Equal(expected, cpu.State.A[4]);
			var pinChange = queuedOpcode.CompletedCycle - 2;
			Assert.False(recognition.HasRecognizedInterrupt(1, pinChange, 0));
			cpu.ExecuteInstruction();
			Assert.True(recognition.HasRecognizedInterrupt(1, pinChange, 0));
		}
	}

	public static TheoryData<int, ushort, uint> RegisterUnaryIplCases()
	{
		var cases = new TheoryData<int, ushort, uint>();
		foreach (var dispatch in new[] { -1, 0, 1, 2 })
		{
			cases.Add(dispatch, 0x4847, 0xABCD1234u); // SWAP D7
			cases.Add(dispatch, 0x4887, 0x1234FFCDu); // EXT.W D7
			cases.Add(dispatch, 0x48C7, 0xFFFFABCDu); // EXT.L D7
		}
		return cases;
	}

	[Theory]
	[MemberData(nameof(RegisterUnaryIplCases))]
	public void SwapAndExtSampleIplBeforeRefillingTheQueue(int dispatch, ushort opcode, uint result)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1008,
			DelayedInstructionFetchCycles = 10
		};
		Write(bus.Memory, 0x1000, Words(
			0x6002, 0x4E71,
			opcode,
			0x3E28, 0x002A, // MOVE.W $2A(A0),D7
			0x4E71, 0x4E71));
		Write(bus.Memory, 0x202A, Words(0x5678));
		using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
			dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[0] = 0x2000;
		cpu.State.D[7] = 0x1234ABCD;
		cpu.ExecuteInstruction();
		var queuedOpcode = bus.CpuBusPhases.Last(phase => phase.Address == 0x1006);
		var pinChange = queuedOpcode.CompletedCycle - 2;
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var recognition = (IM68000InterruptRecognition)cpu;
		Assert.Equal(0x1008u, Assert.Single(bus.CpuBusPhases).Address);
		Assert.Equal(result, cpu.State.D[7]);
		Assert.Equal(queuedOpcode.CompletedCycle, recognition.LastInterruptSampleCycle);
		Assert.False(recognition.HasRecognizedInterrupt(1, pinChange, 0));

		cpu.ExecuteInstruction();
		Assert.Equal((result & 0xFFFF0000u) | 0x5678u, cpu.State.D[7]);
		Assert.True(recognition.HasRecognizedInterrupt(1, pinChange, 0));
	}

	public static TheoryData<int, ushort, uint> RegisterAluIplCases()
	{
		var cases = new TheoryData<int, ushort, uint>();
		foreach (var dispatch in new[] { -1, 0, 1, 2 })
		{
			foreach (var size in new[] { 0, 0x40 })
			{
				cases.Add(dispatch, (ushort)(0x8404 | size), 7u); // OR D4,D2
				cases.Add(dispatch, (ushort)(0x9404 | size), 4u); // SUB D4,D2
				cases.Add(dispatch, (ushort)(0xB404 | size), 7u); // CMP D4,D2
				cases.Add(dispatch, (ushort)(0xB902 | size), 4u); // EOR D4,D2
				cases.Add(dispatch, (ushort)(0xC404 | size), 3u); // AND D4,D2
				cases.Add(dispatch, (ushort)(0xD404 | size), 10u); // ADD D4,D2
			}
		}
		return cases;
	}

	[Theory]
	[MemberData(nameof(RegisterAluIplCases))]
	public void M68000ShortRegisterAluSamplesIplBeforeAContendedRefill(int dispatch, ushort opcode, uint result)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1008,
			DelayedInstructionFetchCycles = 20
		};
		Write(bus.Memory, 0x1000, Words(
			0x6002, 0x4E71,
			opcode, 0x9245, // Short register ALU; SUB.W D5,D1
			0x9645, 0x6100, 0x4E71));
		using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
			dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
		cpu.State.D[1] = 9;
		cpu.State.D[2] = 0x12340007;
		cpu.State.D[4] = 3;
		cpu.State.D[5] = 1;
		cpu.ExecuteInstruction();
		var queuedOpcode = bus.CpuBusPhases.Last(phase => phase.Address == 0x1006);
		var pinChange = queuedOpcode.CompletedCycle - 2;
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var recognition = (IM68000InterruptRecognition)cpu;
		Assert.Equal(0x1008u, Assert.Single(bus.CpuBusPhases).Address);
		Assert.Equal(0x12340000u | result, cpu.State.D[2]);
		Assert.Equal(queuedOpcode.CompletedCycle, recognition.LastInterruptSampleCycle);
		Assert.False(recognition.HasRecognizedInterrupt(1, pinChange, 0));

		cpu.ExecuteInstruction();
		Assert.Equal(8u, cpu.State.D[1]);
		Assert.True(recognition.HasRecognizedInterrupt(1, pinChange, 0));
	}

	[Theory]
	[InlineData(-1, -2, true)]
	[InlineData(0, -2, true)]
	[InlineData(1, -2, true)]
	[InlineData(2, -2, true)]
	[InlineData(-1, 2, false)]
	[InlineData(0, 2, false)]
	[InlineData(1, 2, false)]
	[InlineData(2, 2, false)]
	public void AbsoluteLongMoveReadsBothWordsBeforeRefillingAndSamplesIplBetweenThem(
		int dispatch, int pinChangeFromSample, bool recognized)
	{
		var bus = new M68000CycleCountingBus { DelayedWordReadAddress = 0x2002, DelayedWordReadCycles = 10 };
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x2039, 0, 0x2000, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2000, Words(0x8123, 0x4567));
		using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
			dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		Assert.Equal(new uint[] { 0x1008, 0x100A, 0x2000, 0x2002, 0x100C },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(M68kBusAccessKind.CpuDataRead, bus.CpuBusPhases[2].AccessKind);
		Assert.Equal(M68kBusAccessKind.CpuDataRead, bus.CpuBusPhases[3].AccessKind);
		var recognition = (IM68000InterruptRecognition)cpu;
		var sample = bus.CpuBusPhases[2].CompletedCycle;
		Assert.Equal(sample, recognition.LastInterruptSampleCycle);
		Assert.Equal(recognized, recognition.HasRecognizedInterrupt(3, sample + pinChangeFromSample, 0));
		Assert.Equal(0x8123_4567u, cpu.State.D[0]);
	}

	[Theory]
	[InlineData(-1)]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public void AbsoluteLongMoveToAddressRegisterReadsBothWordsBeforeRefilling(int dispatch)
	{
		var bus = new M68000CycleCountingBus { DelayedWordReadAddress = 0x2002, DelayedWordReadCycles = 10 };
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x2079, 0, 0x2000, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2000, Words(0x8123, 0x4567));
		using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
			dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		Assert.Equal(new uint[] { 0x1008, 0x100A, 0x2000, 0x2002, 0x100C },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(bus.CpuBusPhases[2].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(0x8123_4567u, cpu.State.A[0]);
	}

	[Theory]
	[InlineData(0x10, 0x2000, 0, 0, 0, 0x2000)] // (A0)
	[InlineData(0x18, 0x2000, 0, 0, 0, 0x2004)] // (A0)+
	[InlineData(0x20, 0x2004, 0, 0, 0, 0x2000)] // -(A0)
	[InlineData(0x28, 0x1FFC, 4, 0, 1, 0x1FFC)] // d16(A0)
	[InlineData(0x30, 0x1002, 0x1004, 0, 1, 0x1002)] // d8(A0,D1.W)
	[InlineData(0x38, 0, 0x2000, 0, 1, 0)] // (xxx).W
	[InlineData(0x39, 0, 0, 0x2000, 2, 0)] // (xxx).L
	[InlineData(0x3A, 0, 0x0FFA, 0, 1, 0)] // d16(PC)
	[InlineData(0x3B, 0, 0x1000, 0, 1, 0)] // d8(PC,D1.W)
	public void LongMoveToRegisterSamplesIplBetweenOperandWords(
		int source, uint initialA0, ushort extension, ushort secondExtension, int extensionWords, uint finalA0)
	{
		var eaInternalCycles = source is 0x20 or 0x30 or 0x3B ? 2 : 0;
		foreach (var dispatch in new[] { -1, (int)M68kOpcodePlanDispatch.KindTable, (int)M68kOpcodePlanDispatch.PackedPlan })
		foreach (var destinationIsAddress in new[] { false, true })
		{
			var bus = new M68000CycleCountingBus { DelayedWordReadAddress = 0x2002, DelayedWordReadCycles = 10 };
			var opcode = (ushort)((destinationIsAddress ? 0x2240 : 0x2000) | source);
			var instruction = new List<ushort> { 0x6002, 0x4E71, opcode };
			if (extensionWords > 0) instruction.Add(extension);
			if (extensionWords > 1) instruction.Add(secondExtension);
			instruction.AddRange([0x4E71, 0x4E71]);
			Write(bus.Memory, 0x1000, Words(instruction.ToArray()));
			Write(bus.Memory, 0x2000, Words(0x8123, 0x4567));
			using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
				dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
			cpu.State.A[0] = initialA0;
			cpu.State.D[1] = 0x0FFA;
			cpu.ExecuteInstruction();
			var entryReady = bus.CpuBusPhases[^1].CompletedCycle;
			bus.CpuBusPhases.Clear();

			var elapsed = cpu.ExecuteInstruction();

			Assert.Equal(Enumerable.Range(0, extensionWords).Select(word => (0x1008u + (uint)word * 2, M68kBusAccessKind.CpuInstructionFetch)),
				bus.CpuBusPhases.Take(extensionWords).Select(p => (p.Address, p.AccessKind)));
			Assert.Equal(new[]
			{
				(0x2000u, M68kBusAccessKind.CpuDataRead),
				(0x2002u, M68kBusAccessKind.CpuDataRead),
				(0x1008u + (uint)extensionWords * 2, M68kBusAccessKind.CpuInstructionFetch)
			}, bus.CpuBusPhases.Skip(extensionWords).Select(p => (p.Address, p.AccessKind)));
			Assert.Equal(entryReady + eaInternalCycles, bus.CpuBusPhases[0].RequestedCycle);
			Assert.Equal(bus.CpuBusPhases[extensionWords].CompletedCycle,
				((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
			Assert.Equal(12 + 4 * extensionWords + eaInternalCycles + bus.DelayedWordReadCycles, elapsed);
			Assert.Equal(finalA0, cpu.State.A[0]);
			Assert.Equal(0x8123_4567u, destinationIsAddress ? cpu.State.A[1] : cpu.State.D[0]);
		}
	}

	[Theory]
	[InlineData(0x2010, 0, 0x1008, false)] // MOVE.L (A0),D0
	[InlineData(0x2028, 0, 0x100A, false)] // MOVE.L d16(A0),D0
	[InlineData(0x2258, 0, 0x1008, true)] // MOVEA.L (A0)+,A1
	[InlineData(0x2278, 0x2000, 0x100A, true)] // MOVEA.L (xxx).W,A1
	public void LongMoveCommitsRegisterBeforeItsSuccessorFetch(ushort opcode, ushort extension, uint successor, bool addressDestination)
	{
		foreach (var dispatch in new[] { -1, (int)M68kOpcodePlanDispatch.KindTable, (int)M68kOpcodePlanDispatch.PackedPlan })
		{
			var bus = new M68000CycleCountingBus { ThrowingInstructionFetchAddress = successor };
			var program = successor == 0x100A
				? Words(0x6002, 0x4E71, opcode, extension, 0x4E71, 0x4E71)
				: Words(0x6002, 0x4E71, opcode, 0x4E71, 0x4E71);
			Write(bus.Memory, 0x1000, program);
			Write(bus.Memory, 0x2000, Words(0x8123, 0x4567));
			using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
				dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
			cpu.State.A[0] = 0x2000;
			cpu.State.StatusRegister |= M68kCpuState.Extend | M68kCpuState.Zero |
				M68kCpuState.Overflow | M68kCpuState.Carry;
			var originalFlags = cpu.State.StatusRegister & 0x1F;
			cpu.ExecuteInstruction();

			Assert.Throws<InvalidOperationException>(() => cpu.ExecuteInstruction());

			Assert.Equal(0x8123_4567u, addressDestination ? cpu.State.A[1] : cpu.State.D[0]);
			Assert.Equal(addressDestination ? originalFlags : M68kCpuState.Extend | M68kCpuState.Negative,
				cpu.State.StatusRegister & 0x1F);
			Assert.Equal(opcode == 0x2258 ? 0x2004u : 0x2000u, cpu.State.A[0]);
		}
	}

	[Theory]
	[InlineData(0x2290, 0x2000, 0x3000, 0, 0, 0, 1, new int[] { 0x2000, 0x3000, 0x3002, 0x1008 })]
	[InlineData(0x22A0, 0x2004, 0x3000, 0, 0, 0, 1, new int[] { 0x2000, 0x3000, 0x3002, 0x1008 })]
	[InlineData(0x2350, 0x2000, 0x2FFC, 4, 0, 1, 2, new int[] { 0x2000, 0x1008, 0x3000, 0x3002, 0x100A })]
	[InlineData(0x2390, 0x2000, 0x2FFC, 0x1004, 0, 1, 2, new int[] { 0x2000, 0x1008, 0x3000, 0x3002, 0x100A })]
	[InlineData(0x21D0, 0x2000, 0, 0x3000, 0, 1, 2, new int[] { 0x2000, 0x1008, 0x3000, 0x3002, 0x100A })]
	[InlineData(0x21C0, 0, 0, 0x3000, 0, 1, 1, new int[] { 0x1008, 0x3000, 0x3002, 0x100A })]
	[InlineData(0x2300, 0, 0x3004, 0, 0, 0, -1, new int[] { 0x1008, 0x3002, 0x3000 })]
	[InlineData(0x2310, 0x2000, 0x3004, 0, 0, 0, 0, new int[] { 0x2000, 0x2002, 0x1008, 0x3002, 0x3000 })]
	[InlineData(0x2320, 0x2004, 0x3004, 0, 0, 0, 0, new int[] { 0x2000, 0x2002, 0x1008, 0x3002, 0x3000 })]
	[InlineData(0x23D0, 0x2000, 0, 0, 0x3000, 2, 3, new int[] { 0x2000, 0x1008, 0x3000, 0x3002, 0x100A, 0x100C })]
	[InlineData(0x23C0, 0, 0, 0, 0x3000, 2, 3, new int[] { 0x1008, 0x100A, 0x3000, 0x3002, 0x100C })]
	[InlineData(0x22B9, 0, 0x3000, 0, 0x2000, 2, 4, new int[] { 0x1008, 0x100A, 0x2000, 0x3000, 0x3002, 0x100C })]
	[InlineData(0x22BC, 0, 0x3000, 0x8123, 0x4567, 2, 1, new int[] { 0x1008, 0x100A, 0x3000, 0x100C })]
	[InlineData(0x233C, 0, 0x3004, 0x8123, 0x4567, 2, 0, new int[] { 0x1008, 0x100A, 0x100C, 0x3002, 0x3000 })]
	public void LongMoveToMemorySamplesIplAtTheExpectedBusPhase(ushort opcode, uint a0, uint a1,
		ushort firstExtension, ushort secondExtension, int extensions, int samplePhase, int[] addresses)
	{
		var sourceMode = opcode >> 3 & 7;
		var destinationMode = opcode >> 6 & 7;
		foreach (var dispatch in new[] { -1, (int)M68kOpcodePlanDispatch.KindTable, (int)M68kOpcodePlanDispatch.PackedPlan })
		{
			var bus = new M68000CycleCountingBus
			{
				LongwordReadCycles = 6,
				LongwordWriteCycles = 6,
				DelayedWordWriteAddress = 0x3002,
				DelayedWordWriteCycles = opcode == 0x22BC ? 0 : 6
			};
			var program = new List<ushort> { 0x6002, 0x4E71, opcode };
			if (extensions > 0) program.Add(firstExtension);
			if (extensions > 1) program.Add(secondExtension);
			program.AddRange([0x4E71, 0x4E71]);
			Write(bus.Memory, 0x1000, Words(program.ToArray()));
			Write(bus.Memory, 0x2000, Words(0x8123, 0x4567));
			using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
				dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
			cpu.State.A[0] = a0;
			cpu.State.A[1] = a1;
			cpu.State.D[0] = 0x8123_4567;
			cpu.ExecuteInstruction();
			var entryReady = bus.CpuBusPhases[^1].CompletedCycle;
			bus.CpuBusPhases.Clear();

			var elapsed = cpu.ExecuteInstruction();

			var phases = bus.CpuBusPhases;
			Assert.Equal(addresses.Select(address => (uint)address), phases.Select(phase => phase.Address));
			var sampleCycle = samplePhase < 0 ? entryReady : phases[samplePhase].CompletedCycle;
			if (samplePhase >= 0 && phases[samplePhase] is { IsWrite: true, Address: 0x3000 } &&
				phases[samplePhase + 1] is { IsWrite: true, Address: 0x3002 } waitedLowWord)
			{
				// A poll armed by the first write observes the last denied slot of the second.
				sampleCycle = waitedLowWord.CompletedCycle - 4;
			}
			Assert.Equal(sampleCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
			if (sourceMode == 4)
				Assert.Equal(entryReady + 2, phases[0].RequestedCycle);
			if (destinationMode == 6)
				Assert.Equal(phases[0].CompletedCycle + 2, phases[1].RequestedCycle);
			var memorySource = sourceMode >= 2 && (opcode & 0x3F) != 0x3C;
			var eaInternalCycles = sourceMode == 4 || destinationMode == 6 ? 2 : 0;
			Assert.Equal(12 + (memorySource ? 8 : 0) + 4 * extensions +
				eaInternalCycles + bus.DelayedWordWriteCycles, elapsed);
			Assert.Equal(0x8123_4567u, ReadLong(bus.Memory, 0x3000));
		}
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan)]
	public void MemoryMoveToAbsoluteLongFetchesTheUpdatedSuccessorOpcode(bool enableOpcodePlan, int dispatch)
	{
		var bus = new M68000CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x23D0, 0, 0x100A, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2000, Words(0x7007, 0x4E71)); // MOVEQ #7,D0; NOP
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[0] = 0x2000;

		ExecuteSequentially(cpu, 3);

		Assert.Equal(0x100Au, cpu.State.LastInstructionProgramCounter);
		Assert.Equal(0x7007, cpu.State.LastOpcode);
		Assert.Equal(7u, cpu.State.D[0]);
	}

	[Theory]
	[InlineData(0x22D0)] // MOVE.L (A0),(A1)+
	[InlineData(0x22D8)] // MOVE.L (A0)+,(A1)+
	public void LongMoveToPostincrementSamplesIplAfterTheLowWordRead(ushort opcode)
	{
		foreach (var dispatch in new[] { -1, (int)M68kOpcodePlanDispatch.KindTable, (int)M68kOpcodePlanDispatch.PackedPlan })
		{
			var bus = new M68000CycleCountingBus
			{
				LongwordReadCycles = 0,
				LongwordWriteCycles = 0,
				ZeroWaitDataWordAccess = true
			};
			Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x4E71, 0x4E71));
			Write(bus.Memory, 0x2000, Words(0x8123, 0x4567));
			using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
				dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
			cpu.State.A[0] = 0x2000;
			cpu.State.A[1] = 0x3000;
			cpu.ExecuteInstruction();
			bus.CpuBusPhases.Clear();

			Assert.Equal(20, cpu.ExecuteInstruction());

			Assert.Equal(new uint[] { 0x2000, 0x2002, 0x3000, 0x1008 }, bus.CpuBusPhases.Select(phase => phase.Address));
			Assert.Equal(bus.CpuBusPhases[1].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
			Assert.Equal(0x3004u, cpu.State.A[1]);
			Assert.Equal(0x8123_4567u, ReadLong(bus.Memory, 0x3000));
		}
	}

	[Theory]
	[InlineData(0x203C, false)] // MOVE.L #imm,D0
	[InlineData(0x227C, true)] // MOVEA.L #imm,A1
	public void ImmediateLongMoveSamplesQueuedOpcodeBeforeFinalRefill(ushort opcode, bool addressDestination)
	{
		foreach (var dispatch in new[] { -1, (int)M68kOpcodePlanDispatch.KindTable, (int)M68kOpcodePlanDispatch.PackedPlan })
		{
			var bus = new M68000CycleCountingBus { DelayedInstructionFetchAddress = 0x100C, DelayedInstructionFetchCycles = 10 };
			Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x8123, 0x4567, 0x4E71, 0x4E71));
			using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
				dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
			cpu.ExecuteInstruction();
			bus.CpuBusPhases.Clear();

			Assert.Equal(22, cpu.ExecuteInstruction());

			Assert.Equal(new uint[] { 0x1008, 0x100A, 0x100C }, bus.CpuBusPhases.Select(phase => phase.Address));
			Assert.Equal(bus.CpuBusPhases[1].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
			Assert.Equal(0x8123_4567u, addressDestination ? cpu.State.A[1] : cpu.State.D[0]);
		}
	}

	[Theory]
	[InlineData(-1)]
	[InlineData((int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData((int)M68kOpcodePlanDispatch.PackedPlan)]
	public void AbsoluteLongTstWordCompletesSuccessorFetchBeforeTakenBranchAfterStall(int dispatch)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1008,
			DelayedInstructionFetchCycles = 8
		};
		Write(bus.Memory, 0x1000,
			Words(0x6002, 0x4E71, 0x4A79, 0, 0x2000, 0x6704, 0x4E71, 0x4E71, 0x4E71));
		using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
			dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		Assert.Equal(new[] { 0x1008u, 0x100Au, 0x2000u, 0x100Cu },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Zero));

		cpu.ExecuteInstruction();
		Assert.Equal(0x1010u, cpu.State.ProgramCounter);
	}

	[Theory]
	[InlineData(-1)]
	[InlineData((int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData((int)M68kOpcodePlanDispatch.PackedPlan)]
	public void PostincrementCmpiWordCompletesSuccessorFetchBeforeTakenBranchAfterStall(int dispatch)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1008,
			DelayedInstructionFetchCycles = 4,
			DelayedWordReadAddress = 0x2000,
			DelayedWordReadCycles = 4
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x0C5A, 0x4489, 0x66FA, 0x4E71));
		Write(bus.Memory, 0x2000, Words(0xAAAA));
		using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
			dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[2] = 0x2000;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		Assert.Equal(new[] { 0x1008u, 0x2000u, 0x100Au },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(0x2002u, cpu.State.A[2]);
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));

		cpu.ExecuteInstruction();
		Assert.Equal(0x1004u, cpu.State.ProgramCounter);
	}

	[Theory]
	[InlineData(false, 0, false)]
	[InlineData(false, 2, false)]
	[InlineData(false, 4, false)]
	[InlineData(true, 0, false)]
	[InlineData(true, 2, false)]
	[InlineData(true, 4, false)]
	[InlineData(false, 0, true)]
	[InlineData(false, 4, true)]
	[InlineData(true, 0, true)]
	[InlineData(true, 4, true)]
	public void PostincrementAddRefillsBeforeTheFollowingMemoryRead(bool enableOpcodePlan, int readDelay, bool word)
	{
		var bus = new M68000CycleCountingBus
		{
			DataByteReadDelayCycles = word ? 0 : readDelay,
			DelayedWordReadAddress = 0x2000,
			DelayedWordReadCycles = word ? readDelay : 0
		};
		var addOpcode = word ? (ushort)0xD05A : (ushort)0xD01A;
		Write(bus.Memory, 0x1000, Words(0x4EF9, 0, 0x1008, 0x4E71, addOpcode, 0x141A, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2000, word ? Words(0x0016, 0x4F00) : Words(0x164F));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, M68kOpcodePlanDispatch.PackedPlan);
		cpu.State.A[2] = 0x2000;
		cpu.State.D[0] = 0x12E0;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();
		cpu.ExecuteInstruction();

		Assert.Equal(
			new[]
			{
				(0x2000u, M68kBusAccessKind.CpuDataRead),
				(0x100Cu, M68kBusAccessKind.CpuInstructionFetch),
				(word ? 0x2002u : 0x2001u, M68kBusAccessKind.CpuDataRead),
				(0x100Eu, M68kBusAccessKind.CpuInstructionFetch)
			},
			bus.CpuBusPhases.Select(phase => (phase.Address, phase.AccessKind)));
		var moveSample = !word && readDelay != 0
			? bus.CpuBusPhases[2].CompletedCycle - 4
			: bus.CpuBusPhases[1].CompletedCycle;
		Assert.Equal(moveSample, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(0x12F6u, cpu.State.D[0]);
		Assert.Equal(0x4Fu, cpu.State.D[2]);
	}

	[Theory]
	[InlineData(false, false, 0)]
	[InlineData(false, true, 4)]
	[InlineData(true, false, 4)]
	[InlineData(true, true, 0)]
	public void DynamicMemoryBsetSamplesIplAtTheOperandReadAndRefillsBeforeTheWrite(bool displaced, bool planned, int readDelay)
	{
		var bus = new M68000CycleCountingBus { DataByteReadDelayCycles = readDelay };
		if (displaced)
			Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x03EA, 0x002C, 0x4E71, 0x4E71));
		else
			Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x03D2, 0x4E71, 0x4E71));

		using var cpu = CreateCycleParityCpu(bus, planned, M68kOpcodePlanDispatch.PackedPlan);
		cpu.State.A[2] = 0x2000;
		cpu.State.D[1] = 3;
		cpu.ExecuteInstruction();
		var indirectSample = bus.CpuBusPhases[^1].CompletedCycle;
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		var destination = displaced ? 0x202Cu : 0x2000u;
		var phases = bus.CpuBusPhases.Select(phase => (phase.Address, phase.AccessKind)).ToArray();
		var finalPhases = new[]
		{
			(destination, M68kBusAccessKind.CpuDataRead),
			(displaced ? 0x100Au : 0x1008u, M68kBusAccessKind.CpuInstructionFetch),
			(destination, M68kBusAccessKind.CpuDataWrite)
		};
		if (displaced)
			Assert.Equal((0x1008u, M68kBusAccessKind.CpuInstructionFetch), phases[0]);
		Assert.Equal(finalPhases, displaced ? phases[1..] : phases);
		Assert.Equal((displaced ? 16 : 12) + readDelay, elapsed);
		Assert.Equal(8, bus.Memory[destination]);
		Assert.True(cpu.State.GetFlag(M68kCpuState.Zero));
		var sample = readDelay != 0
			? bus.CpuBusPhases[^3].CompletedCycle - 4
			: displaced ? bus.CpuBusPhases[0].CompletedCycle : indirectSample;
		var recognition = (IM68000InterruptRecognition)cpu;
		Assert.Equal(sample, recognition.LastInterruptSampleCycle);
		Assert.True(recognition.HasRecognizedInterrupt(3, sample - 2, 0));
	}

	[Theory]
	[InlineData((int)M68kOpcodePlanDispatch.Scalar, 14, false, true)]
	[InlineData((int)M68kOpcodePlanDispatch.KindTable, 14, false, true)]
	[InlineData((int)M68kOpcodePlanDispatch.PackedPlan, 14, false, true)]
	[InlineData((int)M68kOpcodePlanDispatch.PackedPlan, 0, false, false)]
	[InlineData((int)M68kOpcodePlanDispatch.PackedPlan, 14, true, false)]
	public void IndexedBsetRecognizesIplDuringAnOperandReadWait(
		int dispatchValue, int readDelay, bool pinRisesAtGrant, bool recognized)
	{
		const uint operand = 0x2028;
		const uint returnPc = 0x1008;
		const int vector = 0x006C;
		var bus = new M68000CycleCountingBus { DataByteReadDelayCycles = readDelay };
		// BRA.S to BSET D6,$28(A1,D2.W), followed by MOVE.W D0,D2.
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x0DF1, 0x2028, 0x3400, 0x4E71));
		Write(bus.Memory, vector, Words(0, 0x4000));
		Write(bus.Memory, 0x4000, Words(0x4E71, 0x4E71));
		var dispatch = (M68kOpcodePlanDispatch)dispatchValue;
		using var cpu = CreateCycleParityCpu(bus, dispatch != M68kOpcodePlanDispatch.Scalar, dispatch);
		cpu.State.StatusRegister = M68kCpuState.Supervisor | M68kCpuState.Carry;
		cpu.State.A[1] = 0x2000;
		cpu.State.D[0] = 0x1234;
		cpu.State.D[6] = 5;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var read = Assert.Single(bus.CpuBusPhases, phase => phase.AccessKind == M68kBusAccessKind.CpuDataRead);
		Assert.Equal(operand, read.Address);
		Assert.Equal(0x20, bus.Memory[operand]);
		Assert.Equal(returnPc, cpu.State.ProgramCounter);
		var interrupt = (IM68000InterruptRecognition)cpu;
		var pinRise = pinRisesAtGrant ? read.CompletedCycle - 2 : read.RequestedCycle + 2;
		Assert.Equal(recognized, interrupt.HasRecognizedInterrupt(3, pinRise, 0));
		if (recognized)
		{
			cpu.RequestInterrupt(3, vector);
			Assert.Equal(0x4000u, cpu.State.ProgramCounter);
			var stack = cpu.State.A[7];
			Assert.Equal(0x2005, ReadWord(bus.Memory, (int)stack));
			Assert.Equal(returnPc, ReadLongRaw(bus.Memory, stack + 2));
			Assert.Equal(0u, cpu.State.D[2]);
		}
	}

	[Theory]
	[InlineData(0x0570, 0x00, 0x80, 18)]
	[InlineData(0x05B0, 0x80, 0x00, 20)]
	[InlineData(0x05F0, 0x00, 0x80, 18)]
	public void DynamicIndexedBitChangeRefillsBeforeTheByteWrite(ushort opcode, byte before, byte after, int cycles)
	{
		var bus = new M68000CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0, 0x4E71, 0x4E71));
		bus.Memory[0x2006] = before;
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan: false);
		cpu.State.A[0] = 0x2000;
		cpu.State.D[0] = 6;
		cpu.State.D[2] = 7;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(
			new[]
			{
				(0x1008u, M68kBusAccessKind.CpuInstructionFetch),
				(0x2006u, M68kBusAccessKind.CpuDataRead),
				(0x100Au, M68kBusAccessKind.CpuInstructionFetch),
				(0x2006u, M68kBusAccessKind.CpuDataWrite)
			},
			bus.CpuBusPhases.Select(phase => (phase.Address, phase.AccessKind)));
		Assert.Equal(cycles, elapsed);
		Assert.Equal(after, bus.Memory[0x2006]);
		Assert.Equal(before == 0, cpu.State.GetFlag(M68kCpuState.Zero));
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan)]
	public void WordBraStartsInternalCyclesAfterRtsDisplacementArrives(bool enableOpcodePlan, int dispatch)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x2002,
			DelayedInstructionFetchCycles = 6
		};
		Write(bus.Memory, 0x1000, Words(0x4E75, 0x4E71)); // RTS
		Write(bus.Memory, 0x2000, Words(0x6000, 0x01FE)); // BRA.W $2200
		Write(bus.Memory, 0x2200, Words(0x4E71, 0x4E71));
		Write(bus.Memory, 0x8000, Words(0, 0x2000));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);

		cpu.ExecuteInstruction();
		var displacement = Assert.Single(bus.CpuBusPhases, phase => phase.Address == 0x2002);
		bus.CpuBusPhases.Clear();
		cpu.ExecuteInstruction();

		Assert.Equal(new uint[] { 0x2200, 0x2202 }, bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(displacement.CompletedCycle + 2, bus.CpuBusPhases[0].RequestedCycle);
		Assert.Equal(0x2200u, cpu.State.ProgramCounter);
	}

	[Fact]
	public void JsrAddressIndirectFetchesTheTargetAroundTheStackWrites()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, 0x60, 0x02); // BRA.S $1004
		Write(bus.Memory, 0x1004, 0x4E, 0x90, 0x4E, 0x71); // JSR (A0)
		Write(bus.Memory, 0x2000, 0x4E, 0x71, 0x4E, 0x75);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.A[0] = 0x2000;
		cpu.ExecuteInstruction();
		var before = bus.CpuBusPhases.Count;

		cpu.ExecuteInstruction();

		Assert.Equal(
			new[] { (0x2000u, false), (0x2FFCu, true), (0x2FFEu, true), (0x2002u, false) },
			bus.CpuBusPhases.Skip(before).Select(phase => (phase.Address, phase.IsWrite)));
		Assert.Equal(0x2000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFCu, cpu.State.A[7]);
		Assert.Equal(new byte[] { 0, 0, 0x10, 6 }, bus.Memory.AsSpan(0x2FFC, 4).ToArray());
	}

	[Fact]
	public void JsrAbsoluteLongFetchesTheTargetAroundTheStackWrites()
	{
		var bus = new M68000CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x4EB9, 0x0000, 0x2000, 0x4E71));
		Write(bus.Memory, 0x2000, Words(0x4E71, 0x4E75));
		using var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		Assert.Equal(
			new[] { (0x1008u, false), (0x2000u, false), (0x2FFCu, true), (0x2FFEu, true), (0x2002u, false) },
			bus.CpuBusPhases.Select(phase => (phase.Address, phase.IsWrite)));
		Assert.Equal(0x2000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFCu, cpu.State.A[7]);
		Assert.Equal(0x100Au, ReadBigEndianUInt32(bus.Memory, 0x2FFC, "JSR return address"));
	}

	[Theory]
	[InlineData(0x4EA8, 0x0012, 0x1FEE, 0, 2)] // d16(A0)
	[InlineData(0x4EB0, 0x0010, 0x1FEE, 2, 6)] // d8(A0,D0.W)
	[InlineData(0x4EB8, 0x2000, 0, 0, 2)] // absolute short
	[InlineData(0x4EBA, 0x0FFA, 0, 0, 2)] // d16(PC)
	[InlineData(0x4EBB, 0x0010, 0, 0x0FEA, 6)] // d8(PC,D0.W)
	public void JsrSingleExtensionFetchesTheTargetAroundTheStackWrites(
		ushort opcode, ushort extension, uint addressRegister, uint indexRegister, int internalCycles)
	{
		var bus = new M68000CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, extension, 0x4E71));
		Write(bus.Memory, 0x2000, Words(0x4E71, 0x4E75));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan: false);
		cpu.State.A[0] = addressRegister;
		cpu.State.D[0] = indexRegister;
		cpu.ExecuteInstruction();
		var extensionReadyCycle = bus.CpuBusPhases[^1].CompletedCycle;
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(
			new[] { (0x2000u, false), (0x7FFCu, true), (0x7FFEu, true), (0x2002u, false) },
			bus.CpuBusPhases.Select(phase => (phase.Address, phase.IsWrite)));
		Assert.Equal(
			new long[] { 0, 4, 8, 12 }.Select(offset => extensionReadyCycle + internalCycles + offset),
			bus.CpuBusPhases.Select(phase => phase.RequestedCycle));
		Assert.Equal(16 + internalCycles, elapsed);
		Assert.Equal(0x2000u, cpu.State.ProgramCounter);
		Assert.Equal(0x7FFCu, cpu.State.A[7]);
		Assert.Equal(0x1008u, ReadBigEndianUInt32(bus.Memory, 0x7FFC, "JSR return address"));
	}

	[Fact]
	public void CpuBusPhaseTraceRecordsDataReadBehindPendingPrefetch()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, 0x30, 0x10); // MOVE.W (A0),D0
		Write(bus.Memory, 0x2000, 0x12, 0x34);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.A[0] = 0x2000;
		cpu.ExecuteInstruction();
		var dataRead = Assert.Single(bus.CpuBusPhases, phase => phase.AccessKind == M68kBusAccessKind.CpuDataRead);
		Assert.Equal(0x1000u, dataRead.InstructionProgramCounter);
		Assert.Equal(0x2000u, dataRead.Address);
		Assert.Equal(M68kOperandSize.Word, dataRead.Size);
		Assert.Equal(4, dataRead.RequestedCycle);
		Assert.Equal(6, dataRead.CompletedCycle);
		Assert.False(dataRead.IsWrite);
	}
	[Fact]
	public void CpuBusPhaseTraceRecordsLongWriteSpan()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, 0x20, 0x80); // MOVE.L D0,(A0)
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.D[0] = 0x1234_5678;
		cpu.State.A[0] = 0x2000;
		cpu.ExecuteInstruction();
		var dataWrite = Assert.Single(bus.CpuBusPhases, phase => phase.AccessKind == M68kBusAccessKind.CpuDataWrite);
		Assert.Equal(0x1000u, dataWrite.InstructionProgramCounter);
		Assert.Equal(0x2000u, dataWrite.Address);
		Assert.Equal(M68kOperandSize.Long, dataWrite.Size);
		Assert.Equal(4, dataWrite.RequestedCycle);
		Assert.Equal(8, dataWrite.CompletedCycle);
		Assert.True(dataWrite.IsWrite);
		Assert.Equal(0x1234_5678u, ReadBigEndianUInt32(bus.Memory, 0x2000, "long write"));
	}
	[Fact]
	public void FetchLongConsumesSerializedPrefetchWords()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, 0x20, 0x3C, 0x12, 0x34, 0x56, 0x78); // MOVE.L #$12345678,D0
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.ExecuteInstruction();
		Assert.Equal(0x1234_5678u, cpu.State.D[0]);
		Assert.Equal(
			new[] { (Address: 0x1000u, Cycle: 0L), (Address: 0x1002u, Cycle: 2L), (Address: 0x1004u, Cycle: 4L), (Address: 0x1006u, Cycle: 6L) },
			bus.InstructionFetchCycles.Take(4).ToArray());
	}
	[Fact]
	public void PlannedInterpreterMatchesScalarForFullContactTransformLoop()
	{
		var program = Words(
			0x2018, // MOVE.L (A0)+,D0
			0x221A, // MOVE.L (A2)+,D1
			0xB183, // EOR.L D0,D3
			0xB383, // EOR.L D1,D3
			0xC087, // AND.L D7,D0
			0xC287, // AND.L D7,D1
			0xD080, // ADD.L D0,D0
			0x8081, // OR.L D1,D0
			0x22C0, // MOVE.L D0,(A1)+
			0x51CA, 0xFFEC, // DBRA D2,loop
			0x60E8); // BRA.S loop
		var scalar = CreateParityCpu(program, enableOpcodePlan: false);
		var planned = CreateParityCpu(program, enableOpcodePlan: true);
		SetupTransformParityState(scalar.Cpu.State, scalar.Bus);
		SetupTransformParityState(planned.Cpu.State, planned.Bus);
		planned.Cpu.PlannedInterpreterCountersEnabled = true;
		ExecuteBoth(scalar.Cpu, planned.Cpu, 64);
		AssertParity(scalar, planned);
		var counters = planned.Cpu.CapturePlannedInterpreterCounters();
		Assert.True(counters.FastInstructions > 0);
		Assert.True(counters.MoveInstructions > 0);
		Assert.True(counters.RegisterArithmeticInstructions > 0);
		Assert.True(counters.DbccInstructions > 0);
	}
	[Fact]
	public void PlannedInterpreterUsesExactHotFullContactShapePlans()
	{
		Assert.Equal(
			M68kOpcodePlanKind.MoveLongPostincrementToData,
			M68kOpcodePlanTable.Kinds[0x2018]);
		Assert.Equal(
			M68kOpcodePlanKind.MoveLongPostincrementToData,
			M68kOpcodePlanTable.Kinds[0x221A]);
		Assert.Equal(
			M68kOpcodePlanKind.MoveLongDataToPostincrement,
			M68kOpcodePlanTable.Kinds[0x22C0]);
		Assert.Equal(
			M68kOpcodePlanKind.MoveLongDataToAbsoluteLong,
			M68kOpcodePlanTable.Kinds[0x23C0]);
		Assert.Equal(
			M68kOpcodePlanKind.ShortUnconditionalBranch,
			M68kOpcodePlanTable.Kinds[0x60FE]);
		Assert.Equal(
			M68kOpcodePlanKind.QuickLongDataRegister,
			M68kOpcodePlanTable.Kinds[0x5482]);
		Assert.Equal(
			M68kOpcodePlanKind.DataRegisterLongEorToDestination,
			M68kOpcodePlanTable.Kinds[0xB183]);
		Assert.Equal(
			M68kOpcodePlanKind.DataRegisterLongAndToRegister,
			M68kOpcodePlanTable.Kinds[0xC087]);
		Assert.Equal(
			M68kOpcodePlanKind.DataRegisterLongAddToRegister,
			M68kOpcodePlanTable.Kinds[0xD080]);
		Assert.Equal(
			M68kOpcodePlanKind.DataRegisterLongOrToRegister,
			M68kOpcodePlanTable.Kinds[0x8081]);
	}
	[Fact]
	public void PlannedPackedPlansMatchKindTableForEveryOpcode()
	{
		for (var opcode = 0; opcode <= 0xFFFF; opcode++)
		{
			var word = (ushort)opcode;
			var kind = M68kOpcodePlanTable.Kinds[word];
			Assert.Equal(kind, M68kOpcodePlanTable.PackedPlans[word].Kind);
		}
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedDispatchVariantMatchesScalarForFullContactTransformLoop(int dispatchValue)
	{
		var dispatch = (M68kOpcodePlanDispatch)dispatchValue;
		var program = Words(
			0x2018, // MOVE.L (A0)+,D0
			0x221A, // MOVE.L (A2)+,D1
			0xB183, // EOR.L D0,D3
			0xB383, // EOR.L D1,D3
			0xC087, // AND.L D7,D0
			0xC287, // AND.L D7,D1
			0xD080, // ADD.L D0,D0
			0x8081, // OR.L D1,D0
			0x22C0, // MOVE.L D0,(A1)+
			0x51CA, 0xFFEC, // DBRA D2,loop
			0x60E8); // BRA.S loop
		var scalar = CreateParityCpu(program, enableOpcodePlan: false);
		var planned = CreateParityCpu(program, enableOpcodePlan: true, dispatch);
		SetupTransformParityState(scalar.Cpu.State, scalar.Bus);
		SetupTransformParityState(planned.Cpu.State, planned.Bus);
		planned.Cpu.PlannedInterpreterCountersEnabled = true;
		ExecuteBoth(scalar.Cpu, planned.Cpu, 64);
		AssertParity(scalar, planned);
		Assert.True(planned.Cpu.CapturePlannedInterpreterCounters().FastInstructions > 0);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedMovePostincrementFastShapesMatchScalar(int dispatchValue)
	{
		var dispatch = (M68kOpcodePlanDispatch)dispatchValue;
		var opcodes = new ushort[]
		{
			0x12D8, // MOVE.B (A0)+,(A1)+
			0x32D8, // MOVE.W (A0)+,(A1)+
			0x22D8, // MOVE.L (A0)+,(A1)+
			0x1018, // MOVE.B (A0)+,D0
			0x3018, // MOVE.W (A0)+,D0
			0x2018, // MOVE.L (A0)+,D0
			0x12C0, // MOVE.B D0,(A1)+
			0x32C0, // MOVE.W D0,(A1)+
			0x22C0  // MOVE.L D0,(A1)+
		};
		foreach (var opcode in opcodes)
		{
			var scalar = CreateParityCpu(Words(opcode), enableOpcodePlan: false);
			var planned = CreateParityCpu(Words(opcode), enableOpcodePlan: true, dispatch);
			SetupMoveFastShapeParityState(scalar.Cpu.State, scalar.Bus);
			SetupMoveFastShapeParityState(planned.Cpu.State, planned.Bus);
			ExecuteBoth(scalar.Cpu, planned.Cpu, 1);
			AssertParity(scalar, planned);
		}
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedMovePostincrementFastShapesPreserveSpecialIncrements(int dispatchValue)
	{
		var dispatch = (M68kOpcodePlanDispatch)dispatchValue;
		var a7Source = CreateParityCpu(Words(0x101F), enableOpcodePlan: true, dispatch); // MOVE.B (A7)+,D0
		a7Source.Cpu.State.A[7] = 0x4000;
		a7Source.Bus.Memory[0x4000] = 0x5A;
		a7Source.Cpu.ExecuteInstruction();
		Assert.Equal(0x4002u, a7Source.Cpu.State.A[7]);
		Assert.Equal(0x0000_005Au, a7Source.Cpu.State.D[0]);
		var sameRegister = CreateParityCpu(Words(0x20D8), enableOpcodePlan: true, dispatch); // MOVE.L (A0)+,(A0)+
		sameRegister.Cpu.State.A[0] = 0x2000;
		sameRegister.Bus.WriteLong(0x2000, 0x1122_3344);
		sameRegister.Cpu.ExecuteInstruction();
		Assert.Equal(0x2008u, sameRegister.Cpu.State.A[0]);
		Assert.Equal(0x1122_3344u, ReadLong(sameRegister.Bus.Memory, 0x2004));
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedMovePostincrementFastShapesPreserveAddressErrorOrdering(int dispatchValue)
	{
		var dispatch = (M68kOpcodePlanDispatch)dispatchValue;
		var oddSource = CreateParityCpu(Words(0x3018), enableOpcodePlan: true, dispatch); // MOVE.W (A0)+,D0
		oddSource.Bus.WriteLong(0x000C, 0x0000_4000);
		oddSource.Cpu.State.A[0] = 0x2001;
		oddSource.Cpu.State.D[0] = 0xAAAA_5555;
		oddSource.Cpu.State.StatusRegister = M68kCpuState.Supervisor |
			M68kCpuState.Extend |
			M68kCpuState.Zero |
			M68kCpuState.Overflow |
			M68kCpuState.Carry;
		oddSource.Cpu.ExecuteInstruction();
		Assert.Equal(3, oddSource.Cpu.State.LastExceptionVector);
		Assert.Equal(0x0000_4000u, oddSource.Cpu.State.ProgramCounter);
		Assert.Equal(0x2003u, oddSource.Cpu.State.A[0]);
		Assert.Equal(0xAAAA_5555u, oddSource.Cpu.State.D[0]);
		Assert.Equal(0x1002u, oddSource.Cpu.State.LastExceptionStackedProgramCounter);
		Assert.Equal(
			M68kCpuState.Supervisor | M68kCpuState.Extend | M68kCpuState.Zero | M68kCpuState.Overflow | M68kCpuState.Carry,
			oddSource.Cpu.State.LastExceptionStatusRegister);
		var oddWordDestination = CreateParityCpu(Words(0x32C0), enableOpcodePlan: true, dispatch); // MOVE.W D0,(A1)+
		oddWordDestination.Bus.WriteLong(0x000C, 0x0000_4000);
		oddWordDestination.Cpu.State.A[1] = 0x3001;
		oddWordDestination.Cpu.State.D[0] = 0x0000_8001;
		oddWordDestination.Cpu.State.StatusRegister = M68kCpuState.Supervisor |
			M68kCpuState.Extend |
			M68kCpuState.Zero |
			M68kCpuState.Overflow |
			M68kCpuState.Carry;
		oddWordDestination.Cpu.ExecuteInstruction();
		Assert.Equal(3, oddWordDestination.Cpu.State.LastExceptionVector);
		Assert.Equal(0x3001u, oddWordDestination.Cpu.State.A[1]);
		Assert.Equal(0x1004u, oddWordDestination.Cpu.State.LastExceptionStackedProgramCounter);
		Assert.Equal(
			M68kCpuState.Supervisor | M68kCpuState.Extend | M68kCpuState.Negative,
			oddWordDestination.Cpu.State.LastExceptionStatusRegister);
		var oddLongDestination = CreateParityCpu(Words(0x22D8), enableOpcodePlan: true, dispatch); // MOVE.L (A0)+,(A1)+
		oddLongDestination.Bus.WriteLong(0x000C, 0x0000_4000);
		oddLongDestination.Bus.WriteLong(0x2000, 0x0000_8000);
		oddLongDestination.Cpu.State.A[0] = 0x2000;
		oddLongDestination.Cpu.State.A[1] = 0x3001;
		oddLongDestination.Cpu.State.StatusRegister = M68kCpuState.Supervisor |
			M68kCpuState.Extend |
			M68kCpuState.Zero |
			M68kCpuState.Overflow |
			M68kCpuState.Carry;
		oddLongDestination.Cpu.ExecuteInstruction();
		Assert.Equal(3, oddLongDestination.Cpu.State.LastExceptionVector);
		Assert.Equal(0x2004u, oddLongDestination.Cpu.State.A[0]);
		Assert.Equal(0x3001u, oddLongDestination.Cpu.State.A[1]);
		Assert.Equal(0x1004u, oddLongDestination.Cpu.State.LastExceptionStackedProgramCounter);
		Assert.Equal(
			M68kCpuState.Supervisor | M68kCpuState.Extend | M68kCpuState.Negative,
			oddLongDestination.Cpu.State.LastExceptionStatusRegister);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedMoveDisplacementToDataFastShapeMatchesScalar(int dispatchValue)
	{
		var dispatch = (M68kOpcodePlanDispatch)dispatchValue;
		var programs = new[]
		{
			Words(0x1228, 0x0003), // MOVE.B 3(A0),D1
			Words(0x3228, 0x0002), // MOVE.W 2(A0),D1
			Words(0x2228, 0x0000), // MOVE.L 0(A0),D1
			Words(0x322E, 0x0002)  // MOVE.W 2(A6),D1
		};
		foreach (var program in programs)
		{
			var scalar = CreateParityCpu(program, enableOpcodePlan: false);
			var planned = CreateParityCpu(program, enableOpcodePlan: true, dispatch);
			SetupMoveDisplacementToDataParityState(scalar.Cpu.State, scalar.Bus);
			SetupMoveDisplacementToDataParityState(planned.Cpu.State, planned.Bus);
			ExecuteBoth(scalar.Cpu, planned.Cpu, 1);
			AssertParity(scalar, planned);
		}
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedMoveDisplacementToDataFastShapePreservesSourceAddressErrorOrdering(int dispatchValue)
	{
		var dispatch = (M68kOpcodePlanDispatch)dispatchValue;
		var cpu = CreateParityCpu(Words(0x3028, 0x0001), enableOpcodePlan: true, dispatch); // MOVE.W 1(A0),D0
		cpu.Bus.WriteLong(0x000C, 0x0000_4000);
		cpu.Cpu.State.A[0] = 0x2000;
		cpu.Cpu.State.D[0] = 0xAAAA_5555;
		cpu.Cpu.State.StatusRegister = M68kCpuState.Supervisor |
			M68kCpuState.Extend |
			M68kCpuState.Zero |
			M68kCpuState.Overflow |
			M68kCpuState.Carry;
		cpu.Cpu.ExecuteInstruction();
		Assert.Equal(3, cpu.Cpu.State.LastExceptionVector);
		Assert.Equal(0x0000_4000u, cpu.Cpu.State.ProgramCounter);
		Assert.Equal(0x2000u, cpu.Cpu.State.A[0]);
		Assert.Equal(0xAAAA_5555u, cpu.Cpu.State.D[0]);
		Assert.Equal(0x1002u, cpu.Cpu.State.LastExceptionStackedProgramCounter);
		Assert.Equal(
			M68kCpuState.Supervisor | M68kCpuState.Extend | M68kCpuState.Zero | M68kCpuState.Overflow | M68kCpuState.Carry,
			cpu.Cpu.State.LastExceptionStatusRegister);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedRegisterArithmeticEaToDataFastShapesMatchScalar(int dispatchValue)
	{
		var dispatch = (M68kOpcodePlanDispatch)dispatchValue;
		var lines = new[] { 0x8, 0x9, 0xB, 0xC, 0xD };
		var sourceModes = new[] { 2, 3, 5 };
		for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
		{
			for (var opmode = 0; opmode <= 2; opmode++)
			{
				foreach (var mode in sourceModes)
				{
					var opcode = RegisterArithmeticOpcode(lines[lineIndex], register: 1, opmode, mode, eaRegister: 0);
					var program = mode == 5 ? Words(opcode, 0x0002) : Words(opcode);
					var scalar = CreateParityCpu(program, enableOpcodePlan: false);
					var planned = CreateParityCpu(program, enableOpcodePlan: true, dispatch);
					SetupRegisterArithmeticEaParityState(scalar.Cpu.State, scalar.Bus);
					SetupRegisterArithmeticEaParityState(planned.Cpu.State, planned.Bus);
					ExecuteBoth(scalar.Cpu, planned.Cpu, 1);
					AssertParity(scalar, planned);
				}
			}
		}
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedRegisterArithmeticEaToDataFastShapesPreserveSourceAddressErrorOrdering(int dispatchValue)
	{
		var dispatch = (M68kOpcodePlanDispatch)dispatchValue;
		var initialStatus = (ushort)(M68kCpuState.Supervisor |
			M68kCpuState.Extend |
			M68kCpuState.Zero |
			M68kCpuState.Overflow |
			M68kCpuState.Carry);
		var oddIndirectWord = CreateParityCpu(
			Words(RegisterArithmeticOpcode(0xD, register: 0, opmode: 1, mode: 2, eaRegister: 0)),
			enableOpcodePlan: true,
			dispatch);
		SetupFaultingArithmeticSource(oddIndirectWord, initialStatus, 0x2001);
		oddIndirectWord.Cpu.ExecuteInstruction();
		AssertFaultingArithmeticSource(oddIndirectWord, initialStatus, expectedA0: 0x2001, expectedStackedPc: 0x1002);
		var oddIndirectLong = CreateParityCpu(
			Words(RegisterArithmeticOpcode(0xD, register: 0, opmode: 2, mode: 2, eaRegister: 0)),
			enableOpcodePlan: true,
			dispatch);
		SetupFaultingArithmeticSource(oddIndirectLong, initialStatus, 0x2001);
		oddIndirectLong.Cpu.ExecuteInstruction();
		AssertFaultingArithmeticSource(oddIndirectLong, initialStatus, expectedA0: 0x2001, expectedStackedPc: 0x1002);
		var oddPostincrementWord = CreateParityCpu(
			Words(RegisterArithmeticOpcode(0xD, register: 0, opmode: 1, mode: 3, eaRegister: 0)),
			enableOpcodePlan: true,
			dispatch);
		SetupFaultingArithmeticSource(oddPostincrementWord, initialStatus, 0x2001);
		oddPostincrementWord.Cpu.ExecuteInstruction();
		AssertFaultingArithmeticSource(oddPostincrementWord, initialStatus, expectedA0: 0x2003, expectedStackedPc: 0x1002);
		var oddPostincrementLong = CreateParityCpu(
			Words(RegisterArithmeticOpcode(0xD, register: 0, opmode: 2, mode: 3, eaRegister: 0)),
			enableOpcodePlan: true,
			dispatch);
		SetupFaultingArithmeticSource(oddPostincrementLong, initialStatus, 0x2001);
		oddPostincrementLong.Cpu.ExecuteInstruction();
		AssertFaultingArithmeticSource(oddPostincrementLong, initialStatus, expectedA0: 0x2001, expectedStackedPc: 0x1002);
		var oddDisplacementWord = CreateParityCpu(
			Words(RegisterArithmeticOpcode(0xD, register: 0, opmode: 1, mode: 5, eaRegister: 0), 0x0001),
			enableOpcodePlan: true,
			dispatch);
		SetupFaultingArithmeticSource(oddDisplacementWord, initialStatus, 0x2000);
		oddDisplacementWord.Cpu.ExecuteInstruction();
		AssertFaultingArithmeticSource(oddDisplacementWord, initialStatus, expectedA0: 0x2000, expectedStackedPc: 0x1002);
	}
	[Fact]
	public void LeaDisplacementToAddressUsesFastAddressOnlyPath()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, Words(
			0x43E8, 0x0008, // LEA 8(A0),A1
			0x4FE8, 0xFFFC)); // LEA -4(A0),A7
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x8000);
		cpu.State.A[0] = 0x2000;
		cpu.State.StatusRegister = M68kCpuState.Supervisor |
			M68kCpuState.Extend |
			M68kCpuState.Zero |
			M68kCpuState.Overflow |
			M68kCpuState.Carry;
		bus.Accesses.Clear();
		cpu.ExecuteInstruction();
		cpu.ExecuteInstruction();
		Assert.Equal(0x2008u, cpu.State.A[1]);
		Assert.Equal(0x1FFCu, cpu.State.A[7]);
		Assert.Equal(
			M68kCpuState.Supervisor | M68kCpuState.Extend | M68kCpuState.Zero | M68kCpuState.Overflow | M68kCpuState.Carry,
			cpu.State.StatusRegister);
		Assert.DoesNotContain(bus.Accesses, access => access.Kind == M68kBusAccessKind.CpuDataRead);
	}

	[Theory]
	[InlineData(0x4E71, (int)M68000MicrosequenceClass.SequentialFinalPrefetch)]
	[InlineData(0x7001, (int)M68000MicrosequenceClass.SequentialFinalPrefetch)]
	[InlineData(0x60FE, (int)M68000MicrosequenceClass.TakenShortBranchFullRefill)]
	[InlineData(0x3A13, (int)M68000MicrosequenceClass.MoveSourceReadThenFinalPrefetch)]
	[InlineData(0x34C5, (int)M68000MicrosequenceClass.MoveWriteThenFinalPrefetch)]
	[InlineData(0x3545, (int)M68000MicrosequenceClass.MoveWriteThenFinalPrefetch)]
	[InlineData(0x3290, (int)M68000MicrosequenceClass.MoveSourceReadWriteThenFinalPrefetch)]
	[InlineData(0x1010, (int)M68000MicrosequenceClass.MoveSourceReadThenFinalPrefetch)]
	[InlineData(0x12C0, (int)M68000MicrosequenceClass.MoveWriteThenFinalPrefetch)]
	[InlineData(0x1290, (int)M68000MicrosequenceClass.MoveSourceReadWriteThenFinalPrefetch)]
	[InlineData(0x1228, (int)M68000MicrosequenceClass.MoveSourceReadThenFinalPrefetch)]
	[InlineData(0x1340, (int)M68000MicrosequenceClass.MoveWriteThenFinalPrefetch)]
	[InlineData(0x3218, (int)M68000MicrosequenceClass.MoveSourceReadThenFinalPrefetch)]
	[InlineData(0x1218, (int)M68000MicrosequenceClass.MoveSourceReadThenFinalPrefetch)]
	[InlineData(0x3298, (int)M68000MicrosequenceClass.MoveSourceReadWriteThenFinalPrefetch)]
	[InlineData(0x12D8, (int)M68000MicrosequenceClass.MoveSourceReadWriteThenFinalPrefetch)]
	[InlineData(0x3300, (int)M68000MicrosequenceClass.MovePrefetchThenPredecrementWrite)]
	[InlineData(0x1300, (int)M68000MicrosequenceClass.MovePrefetchThenPredecrementWrite)]
	[InlineData(0x3310, (int)M68000MicrosequenceClass.MovePrefetchThenPredecrementWrite)]
	[InlineData(0x1318, (int)M68000MicrosequenceClass.MovePrefetchThenPredecrementWrite)]
	[InlineData(0x3328, (int)M68000MicrosequenceClass.MovePrefetchThenPredecrementWrite)]
	[InlineData(0x1328, (int)M68000MicrosequenceClass.MovePrefetchThenPredecrementWrite)]
	[InlineData(0x0253, (int)M68000MicrosequenceClass.ImmediateMemoryReadPrefetchWrite)]
	public void PackedPlansClassifyProvenMicrosequences(int opcode, int expectedClass)
	{
		Assert.Equal(
			(M68000MicrosequenceClass)expectedClass,
			M68kOpcodePlanTable.PackedPlans[opcode].Microsequence);
	}

	[Theory]
	[InlineData(0x0C40, 0x0001)]
	[InlineData(0x0640, 0x0001)]
	[InlineData(0x0440, 0x0001)]
	[InlineData(0x0240, 0x00FF)]
	[InlineData(0x0040, 0x0100)]
	[InlineData(0x0A40, 0x0001)]
	[InlineData(0x0800, 0x0000)]
	public void OneExtensionRegisterOperationsUseTypedExactDescriptor(int opcode, int extension)
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, Words((ushort)opcode, (ushort)extension));

		Assert.True(M68kDecoder.TryDecode(bus, 0x1000, out var instruction, out var reason));
		Assert.Equal(M68kJitBailoutReason.None, reason);
		var descriptor = M68kJitCore.GetClassicM68000Microsequence(in instruction);

		Assert.Equal(M68000CompiledMicrosequenceKind.SequentialOneExtension, descriptor.Kind);
		Assert.Equal(1, descriptor.ExtensionWordsToConsume);
		Assert.True(descriptor.CanCompileExactly);
		Assert.NotEqual(M68kInstructionFamily.Unknown, descriptor.Family);
	}

	[Theory]
	[InlineData(0x303C, 0x0001, (int)M68000CompiledMicrosequenceKind.MoveWordImmediateToData)]
	[InlineData(0x103C, 0x0001, (int)M68000CompiledMicrosequenceKind.MoveByteImmediateToData)]
	public void ImmediateToDataMoveUsesDedicatedTwoPrefetchDescriptor(int opcode, int extension, int expectedKind)
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, Words((ushort)opcode, (ushort)extension));

		Assert.True(M68kDecoder.TryDecode(bus, 0x1000, out var instruction, out _));
		var descriptor = M68kJitCore.GetClassicM68000Microsequence(in instruction);

		Assert.Equal((M68000CompiledMicrosequenceKind)expectedKind, descriptor.Kind);
		Assert.Equal(1, descriptor.ExtensionWordsToConsume);
		Assert.Equal(2, descriptor.MoveFinalPrefetchCount);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedSequentialRetireMatchesScalarPrefetchBusOrder(int dispatchValue)
	{
		var program = Words(
			0x7001, // MOVEQ #1,D0
			0x7202, // MOVEQ #2,D1
			0x5480, // ADDQ.L #2,D0
			0xD081, // ADD.L D1,D0
			0x4E71); // NOP
		var scalarBus = new CycleCountingBus();
		var plannedBus = new CycleCountingBus();
		Write(scalarBus.Memory, 0x1000, program);
		Write(plannedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false);
		var planned = CreateCycleParityCpu(
			plannedBus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);

		for (var instruction = 0; instruction < 5; instruction++)
		{
			scalar.ExecuteInstruction();
			planned.ExecuteInstruction();
			AssertCycleParity(scalar, scalarBus, planned, plannedBus);
		}
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedSequentialRetireFallsBackToGeneralForOneWordQueue(int dispatchValue)
	{
		var scalarBus = new CycleCountingBus();
		var plannedBus = new CycleCountingBus();
		Write(scalarBus.Memory, 0x1000, Words(0x7001, 0x7202, 0x4E71));
		Write(plannedBus.Memory, 0x1000, Words(0x7001, 0x7202, 0x4E71));
		var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false);
		var planned = CreateCycleParityCpu(
			plannedBus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);
		var scalarPipeline = (IM68000PipelineStateTransfer)scalar;
		var plannedPipeline = (IM68000PipelineStateTransfer)planned;
		var entry = scalarPipeline.ExportM68000PipelineState() with
		{
			PrefetchCount = 1,
			DeferredBatchEligible1 = false
		};
		scalarPipeline.ImportM68000PipelineState(in entry);
		plannedPipeline.ImportM68000PipelineState(in entry);

		scalar.ExecuteInstruction();
		planned.ExecuteInstruction();

		AssertCycleParity(scalar, scalarBus, planned, plannedBus);
		Assert.Equal(
			((IM68000PrefetchDiagnostics)scalar).CapturePrefetchDiagnosticState(),
			((IM68000PrefetchDiagnostics)planned).CapturePrefetchDiagnosticState());
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedSequentialRetireConsumesPendingPrefetchLikeScalar(int dispatchValue)
	{
		var scalarBus = new CycleCountingBus();
		var plannedBus = new CycleCountingBus();
		Write(scalarBus.Memory, 0x1000, Words(0x7001, 0x7202, 0x4E71));
		Write(plannedBus.Memory, 0x1000, Words(0x7001, 0x7202, 0x4E71));
		var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false);
		var planned = CreateCycleParityCpu(
			plannedBus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);
		var scalarPipeline = (IM68000PipelineStateTransfer)scalar;
		var plannedPipeline = (IM68000PipelineStateTransfer)planned;
		var entry = scalarPipeline.ExportM68000PipelineState() with
		{
			HasPendingPrefetch = true,
			PendingPrefetchAddress = 0x1004,
			PendingPrefetchEarliestCycle = 10,
			PendingPrefetchAddressPhaseIssued = false
		};
		scalarPipeline.ImportM68000PipelineState(in entry);
		plannedPipeline.ImportM68000PipelineState(in entry);

		scalar.ExecuteInstruction();
		planned.ExecuteInstruction();

		AssertCycleParity(scalar, scalarBus, planned, plannedBus);
		Assert.Equal(
			((IM68000PrefetchDiagnostics)scalar).CapturePrefetchDiagnosticState(),
			((IM68000PrefetchDiagnostics)planned).CapturePrefetchDiagnosticState());
		Assert.Equal(
			((IM68000InterruptRecognition)scalar).LastInterruptSampleCycle,
			((IM68000InterruptRecognition)planned).LastInterruptSampleCycle);
	}
	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan)]
	public void ImmediateBtstDataRegisterPrefetchIsIndependentOfTestedValue(
		bool enableOpcodePlan,
		int dispatchValue)
	{
		var clearBus = new CycleCountingBus();
		var setBus = new CycleCountingBus();
		var program = Words(0x0800, 0x0002, 0x6702, 0x4E71); // BTST #2,D0; BEQ.S
		Write(clearBus.Memory, 0x1000, program);
		Write(setBus.Memory, 0x1000, program);
		var clear = CreateCycleParityCpu(
			clearBus,
			enableOpcodePlan,
			(M68kOpcodePlanDispatch)dispatchValue);
		var set = CreateCycleParityCpu(
			setBus,
			enableOpcodePlan,
			(M68kOpcodePlanDispatch)dispatchValue);
		clear.State.D[0] = 0;
		set.State.D[0] = 4;

		clear.ExecuteInstruction();
		set.ExecuteInstruction();

		Assert.Equal(
			clearBus.CpuBusPhases.Select(phase => new
			{
				phase.InstructionProgramCounter,
				phase.Address,
				phase.RequestedCycle,
				phase.CompletedCycle,
				phase.AccessKind,
				phase.IsWrite
			}),
			setBus.CpuBusPhases.Select(phase => new
			{
				phase.InstructionProgramCounter,
				phase.Address,
				phase.RequestedCycle,
				phase.CompletedCycle,
				phase.AccessKind,
				phase.IsWrite
			}));
		var fallthroughFetch = Assert.Single(clearBus.CpuBusPhases, phase =>
			phase.AccessKind == M68kBusAccessKind.CpuInstructionFetch &&
			phase.Address == 0x1004);
		Assert.Equal(4, fallthroughFetch.RequestedCycle);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void ImmediateBtstPhysicalPrefetchIsIndependentOfFollowingBatchedBranch(int dispatchValue)
	{
		var clearBus = new CycleCountingBus();
		var setBus = new CycleCountingBus();
		var program = Words(0x0800, 0x0002, 0x6702, 0x3085, 0x4E71);
		Write(clearBus.Memory, 0x1000, program);
		Write(setBus.Memory, 0x1000, program);
		var clear = CreateCycleParityCpu(clearBus, true, (M68kOpcodePlanDispatch)dispatchValue);
		var set = CreateCycleParityCpu(setBus, true, (M68kOpcodePlanDispatch)dispatchValue);
		clear.State.D[0] = 0;
		set.State.D[0] = 4;

		Assert.Equal(2, ((IM68kBatchCore)clear).ExecuteInstructions(2, long.MaxValue, new BusAccessBatchBoundary()));
		Assert.Equal(2, ((IM68kBatchCore)set).ExecuteInstructions(2, long.MaxValue, new BusAccessBatchBoundary()));

		Assert.Equal(
			clearBus.CpuBusPhases.Where(phase => phase.InstructionProgramCounter == 0x1000).Select(phase =>
				(phase.Address, phase.RequestedCycle, phase.CompletedCycle, phase.AccessKind)),
			setBus.CpuBusPhases.Where(phase => phase.InstructionProgramCounter == 0x1000).Select(phase =>
				(phase.Address, phase.RequestedCycle, phase.CompletedCycle, phase.AccessKind)));
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedShortBranchRetireMatchesScalarPrefetchBusOrder(int dispatchValue)
	{
		var scalarBus = new CycleCountingBus();
		var plannedBus = new CycleCountingBus();
		Write(scalarBus.Memory, 0x1000, Words(0x60FE)); // BRA.S self
		Write(plannedBus.Memory, 0x1000, Words(0x60FE));
		var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false);
		var planned = CreateCycleParityCpu(
			plannedBus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);

		for (var instruction = 0; instruction < 4; instruction++)
		{
			scalar.ExecuteInstruction();
			planned.ExecuteInstruction();
			AssertCycleParity(scalar, scalarBus, planned, plannedBus);
			Assert.Equal(
				((IM68000InterruptRecognition)scalar).LastInterruptSampleCycle,
				((IM68000InterruptRecognition)planned).LastInterruptSampleCycle);
		}
	}

	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedShortBranchInterruptEntryMatchesScalarPhysicalLedger(int dispatchValue)
	{
		var scalarBus = new CycleCountingBus();
		var plannedBus = new CycleCountingBus();
		var program = Words(0x60FE); // BRA.S self
		Write(scalarBus.Memory, 0x1000, program);
		Write(plannedBus.Memory, 0x1000, program);
		Write(scalarBus.Memory, 0x0064, Words(0x0000, 0x2000));
		Write(plannedBus.Memory, 0x0064, Words(0x0000, 0x2000));
		Write(scalarBus.Memory, 0x2000, Words(0x4E71, 0x4E71));
		Write(plannedBus.Memory, 0x2000, Words(0x4E71, 0x4E71));
		var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false);
		var planned = CreateCycleParityCpu(
			plannedBus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);
		scalar.State.StatusRegister = M68kCpuState.Supervisor;
		planned.State.StatusRegister = M68kCpuState.Supervisor;

		scalar.ExecuteInstruction();
		planned.ExecuteInstruction();
		scalar.RequestInterrupt(1, 0x0064);
		planned.RequestInterrupt(1, 0x0064);

		AssertCycleParity(scalar, scalarBus, planned, plannedBus);
		Assert.Equal(
			scalarBus.CpuBusPhases.Select(phase =>
				(phase.Address, phase.RequestedCycle, phase.CompletedCycle, phase.AccessKind)),
			plannedBus.CpuBusPhases.Select(phase =>
				(phase.Address, phase.RequestedCycle, phase.CompletedCycle, phase.AccessKind)));
	}
	[Fact]
	public void ShortBsrPushesReturnAddressHighWordBeforeLowWord()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6104, 0x4E71, 0x4E71, 0x4E71));
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);

		cpu.ExecuteInstruction();

		var stackWrites = bus.CpuBusPhases
			.Where(phase => phase.AccessKind == M68kBusAccessKind.CpuDataWrite)
			.ToArray();
		Assert.Equal(new uint[] { 0x2FFC, 0x2FFE }, stackWrites.Select(phase => phase.Address));
		Assert.Equal(new byte[] { 0x00, 0x00, 0x10, 0x02 }, bus.Memory[0x2FFC..0x3000]);
		Assert.Equal(0x1006u, cpu.State.ProgramCounter);
	}
	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable, false)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, false)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, false)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, true)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, true)]
	public void RegisterImmediatePollsIplAtSelectedOpcodeBeforeCommittedIrcCompletes(
		bool enableOpcodePlan,
		int dispatchValue,
		bool executeBatch)
	{
		var bus = new CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1006,
			DelayedInstructionFetchCycles = 16
		};
		Write(bus.Memory, 0x1000, Words(
			0x0C42, 0xF000, // CMPI.W #$F000,D2
			0x6602,         // BNE.S $1008
			0x4E71,
			0x4E71));
		var cpu = CreateCycleParityCpu(
			bus,
			enableOpcodePlan,
			(M68kOpcodePlanDispatch)dispatchValue);

		if (executeBatch)
		{
			Assert.Equal(1, ((IM68kBatchCore)cpu).ExecuteInstructions(
				1,
				long.MaxValue,
				new BusAccessBatchBoundary()));
		}
		else
		{
			cpu.ExecuteInstruction();
		}

		var nextOpcode = bus.CpuBusPhases.Single(phase =>
			phase.InstructionProgramCounter == 0x1000 &&
			phase.AccessKind == M68kBusAccessKind.CpuInstructionFetch &&
			phase.Address == 0x1004);
		var finalPrefetch = bus.CpuBusPhases.Single(phase =>
			phase.InstructionProgramCounter == 0x1000 &&
			phase.AccessKind == M68kBusAccessKind.CpuInstructionFetch &&
			phase.Address == 0x1006);
		var recognition = Assert.IsAssignableFrom<IM68000InterruptRecognition>(cpu);

		Assert.Equal(nextOpcode.CompletedCycle, recognition.LastInterruptSampleCycle);
		Assert.True(recognition.LastInterruptSampleCycle < finalPrefetch.CompletedCycle);
		Assert.True(finalPrefetch.RequestedCycle < finalPrefetch.CompletedCycle);
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable, false)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, false)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, false)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, true)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, true)]
	public void SequentialRetirementCommitsPendingTailBeforeSamplingIpl(
		bool enableOpcodePlan,
		int dispatchValue,
		bool executeBatch)
	{
		var bus = new CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1004,
			DelayedInstructionFetchCycles = 16
		};
		Write(bus.Memory, 0x1000, Words(
			0x7001, // MOVEQ #1,D0
			0x6602, // BNE.S $1006
			0x4E71,
			0x4E71));
		var cpu = CreateCycleParityCpu(
			bus,
			enableOpcodePlan,
			(M68kOpcodePlanDispatch)dispatchValue);
		var pipeline = Assert.IsAssignableFrom<IM68000PipelineStateTransfer>(cpu);
		var entry = pipeline.ExportM68000PipelineState() with
		{
			PrefetchAddress = 0x1000,
			Word0 = 0x7001,
			Word1 = 0x6602,
			ReadyCycle0 = 0,
			ReadyCycle1 = 2,
			PrefetchCount = 2,
			NextBusTransferCycle = 2,
			LastBusReadyCycle = 2,
			RetireBusCycle = 2,
			HasPendingPrefetch = true,
			PendingPrefetchAddress = 0x1004,
			PendingPrefetchEarliestCycle = 2,
			PendingPrefetchAddressPhaseIssued = false
		};
		pipeline.ImportM68000PipelineState(in entry);

		if (executeBatch)
		{
			Assert.Equal(1, ((IM68kBatchCore)cpu).ExecuteInstructions(
				1,
				long.MaxValue,
				new BusAccessBatchBoundary()));
		}
		else
		{
			cpu.ExecuteInstruction();
		}

		var committedTail = Assert.Single(bus.CpuBusPhases, phase =>
			phase.InstructionProgramCounter == 0x1000 &&
			phase.AccessKind == M68kBusAccessKind.CpuInstructionFetch &&
			phase.Address == 0x1004);
		var recognition = Assert.IsAssignableFrom<IM68000InterruptRecognition>(cpu);
		var after = pipeline.ExportM68000PipelineState();
		Assert.False(after.HasPendingPrefetch);
		Assert.Equal(2, after.PrefetchCount);
		Assert.Equal(committedTail.CompletedCycle, recognition.LastInterruptSampleCycle);
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable, false)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, false)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, false)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, true)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, true)]
	public void ShortBranchPollsIplAfterTargetOpcodeBeforeCommittedExtensionCompletes(
		bool enableOpcodePlan,
		int dispatchValue,
		bool executeBatch)
	{
		var bus = new CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1002,
			DelayedInstructionFetchOccurrence = 2,
			DelayedInstructionFetchCycles = 16
		};
		Write(bus.Memory, 0x1000, Words(0x60FE)); // BRA.S self
		var cpu = CreateCycleParityCpu(
			bus,
			enableOpcodePlan,
			(M68kOpcodePlanDispatch)dispatchValue);

		if (executeBatch)
		{
			Assert.Equal(1, ((IM68kBatchCore)cpu).ExecuteInstructions(
				1,
				long.MaxValue,
				new BusAccessBatchBoundary()));
		}
		else
		{
			cpu.ExecuteInstruction();
		}

		var targetOpcode = bus.CpuBusPhases.Last(phase =>
			phase.InstructionProgramCounter == 0x1000 &&
			phase.AccessKind == M68kBusAccessKind.CpuInstructionFetch &&
			phase.Address == 0x1000);
		var targetExtension = bus.CpuBusPhases.Last(phase =>
			phase.InstructionProgramCounter == 0x1000 &&
			phase.AccessKind == M68kBusAccessKind.CpuInstructionFetch &&
			phase.Address == 0x1002);
		var recognition = Assert.IsAssignableFrom<IM68000InterruptRecognition>(cpu);
		var pipeline = Assert.IsAssignableFrom<IM68000PipelineStateTransfer>(cpu)
			.ExportM68000PipelineState();

		Assert.Equal(targetOpcode.CompletedCycle, recognition.LastInterruptSampleCycle);
		Assert.Equal(targetExtension.RequestedCycle, recognition.LastInterruptSampleCycle);
		Assert.True(recognition.LastInterruptSampleCycle < targetExtension.CompletedCycle);
		Assert.Equal(targetExtension.CompletedCycle, pipeline.ExceptionEntryNotBeforeCycle);
	}

	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFixedPlanSequentialRetirementSamplesFinalCommittedTail(int dispatchValue)
	{
		var bus = new CycleCountingBus
		{
			FixedPlanRunEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1100
		};
		Write(bus.Memory, 0x1000, Words(
			0x7001, // MOVEQ #1,D0
			0x60FC)); // BRA.S MOVEQ
		var cpu = CreateCycleParityCpu(
			bus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var boundary = new BusAccessBatchBoundary();

		Assert.Equal(15, ((IM68kBatchCore)cpu).ExecuteInstructions(
			15,
			long.MaxValue,
			boundary));

		var recognition = Assert.IsAssignableFrom<IM68000InterruptRecognition>(cpu);
		var pipeline = Assert.IsAssignableFrom<IM68000PipelineStateTransfer>(cpu)
			.ExportM68000PipelineState();
		var diagnostic =
			$"pc=0x{cpu.State.ProgramCounter:X}, lastPc=0x{cpu.State.LastInstructionProgramCounter:X}, " +
			$"opcode=0x{cpu.State.LastOpcode:X4}, cycles={cpu.State.Cycles}, " +
			$"sample={recognition.LastInterruptSampleCycle}, " +
			$"ready={pipeline.ReadyCycle0},{pipeline.ReadyCycle1}, " +
			$"batch={boundary.PureCpuBatchCalls}/{boundary.PureCpuBatchInstructions}";
		Assert.True(boundary.PureCpuBatchCalls > 0);
		Assert.True(
			pipeline.ReadyCycle1 == recognition.LastInterruptSampleCycle,
			diagnostic);
		Assert.True(pipeline.ReadyCycle0 < recognition.LastInterruptSampleCycle);
	}

	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedShortBranchTransfersOpcodePollAndCommittedExtensionFloor(int dispatchValue)
	{
		var bus = new CycleCountingBus
		{
			FixedPlanRunEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1100
		};
		Write(bus.Memory, 0x1000, Words(
			0x7001, // MOVEQ #1,D0
			0x60FC)); // BRA.S MOVEQ
		var cpu = CreateCycleParityCpu(
			bus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var boundary = new BusAccessBatchBoundary();

		Assert.Equal(16, ((IM68kBatchCore)cpu).ExecuteInstructions(
			16,
			long.MaxValue,
			boundary));

		var recognition = Assert.IsAssignableFrom<IM68000InterruptRecognition>(cpu);
		var pipeline = Assert.IsAssignableFrom<IM68000PipelineStateTransfer>(cpu)
			.ExportM68000PipelineState();
		var diagnostic =
			$"pc=0x{cpu.State.ProgramCounter:X}, opcode=0x{cpu.State.LastOpcode:X4}, " +
			$"cycles={cpu.State.Cycles}, sample={recognition.LastInterruptSampleCycle}, " +
			$"ready={pipeline.ReadyCycle0},{pipeline.ReadyCycle1}, " +
			$"batch={boundary.PureCpuBatchCalls}/{boundary.PureCpuBatchInstructions}";

		Assert.True(boundary.PureCpuBatchCalls > 0);
		Assert.True(
			pipeline.ReadyCycle0 == recognition.LastInterruptSampleCycle,
			diagnostic);
		Assert.Equal(pipeline.ReadyCycle1, pipeline.ExceptionEntryNotBeforeCycle);
		Assert.True(pipeline.ReadyCycle0 < pipeline.ReadyCycle1);
	}

	[Fact]
	public void TakenShortBranchCommitsTargetExtensionBeforeInterruptEntry()
	{
		var bus = new CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1002,
			DelayedInstructionFetchOccurrence = 2,
			DelayedInstructionFetchCycles = 16
		};
		Write(bus.Memory, 0x1000, Words(0x60FE)); // BRA.S self
		Write(bus.Memory, 0x006C, Words(0x0000, 0x2000));
		Write(bus.Memory, 0x2000, Words(0x4E71, 0x4E71));
		var cpu = CreateCycleParityCpu(bus, enableOpcodePlan: true, M68kOpcodePlanDispatch.PackedPlan);
		cpu.State.StatusRegister = M68kCpuState.Supervisor;
		cpu.ExecuteInstruction();
		var recognition = Assert.IsAssignableFrom<IM68000InterruptRecognition>(cpu);
		var sampleCycle = recognition.LastInterruptSampleCycle;
		var targetExtension = bus.CpuBusPhases.Last(phase =>
			phase.InstructionProgramCounter == 0x1000 &&
			phase.AccessKind == M68kBusAccessKind.CpuInstructionFetch &&
			phase.Address == 0x1002);

		cpu.RequestInterrupt(3, (24u + 3u) * 4u);

		var firstExceptionTransfer = bus.CpuBusPhases.First(phase =>
			phase.AccessKind == M68kBusAccessKind.CpuDataWrite);
		Assert.True(sampleCycle < targetExtension.CompletedCycle);
		Assert.True(firstExceptionTransfer.RequestedCycle >= targetExtension.CompletedCycle);
	}

	[Fact]
	public void InterruptAbandonsTakenBranchSuccessorWhenTargetOpcodeIsStillFuture()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x006C, Words(0x0000, 0x2000));
		Write(bus.Memory, 0x2000, Words(0x4E71, 0x4E71));
		var cpu = CreateCycleParityCpu(bus, enableOpcodePlan: true, M68kOpcodePlanDispatch.PackedPlan);
		cpu.State.StatusRegister = M68kCpuState.Supervisor;
		cpu.State.Cycles = 6;
		var transfer = Assert.IsAssignableFrom<IM68000PipelineStateTransfer>(cpu);
		var state = transfer.ExportM68000PipelineState() with
		{
			PrefetchAddress = 0x1000,
			Word0 = 0x60FE,
			Word1 = 0x4E71,
			ReadyCycle0 = 24,
			ReadyCycle1 = 28,
			PrefetchCount = 2,
			NextBusTransferCycle = 28,
			LastBusReadyCycle = 28,
			RetireBusCycle = 28,
			ExceptionEntryNotBeforeCycle = 24
		};
		transfer.ImportM68000PipelineState(in state);

		cpu.RequestInterrupt(3, (24u + 3u) * 4u);

		var firstExceptionTransfer = bus.CpuBusPhases.First(phase =>
			phase.AccessKind == M68kBusAccessKind.CpuDataWrite);
		Assert.Equal(30, firstExceptionTransfer.RequestedCycle);
		Assert.Equal(68, cpu.State.Cycles);
	}

	[Theory]
	[InlineData((int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData((int)M68kOpcodePlanDispatch.PackedPlan)]
	public void ExecuteInstructionDoesNotEnterDeferredBatch(int dispatchValue)
	{
		var bus = new DeferredRetirementBus();
		Write(bus.Memory, 0x1000, Words(0x7001, 0x7202, 0x4E71));
		var cpu = new M68kInterpreter(
			bus,
			new M68kCpuState(),
			instructionFrequency: null,
			enableInstructionFetchWindow: true,
			enableCpuBusPhaseTrace: false,
			enableOpcodePlan: true,
			opcodePlanDispatch: (M68kOpcodePlanDispatch)dispatchValue);
		cpu.Reset(0x1000, 0x8000);
		var pipeline = (IM68000PipelineStateTransfer)cpu;
		var queued = pipeline.ExportM68000PipelineState() with
		{
			PrefetchAddress = 0x1000,
			Word0 = 0x7001,
			Word1 = 0x7202,
			DeferredBatchEligible0 = true,
			DeferredBatchEligible1 = true,
			PrefetchCount = 2
		};
		pipeline.ImportM68000PipelineState(in queued);

		cpu.ExecuteInstruction();

		Assert.Equal(0x1002u, cpu.State.ProgramCounter);
		Assert.Equal(1u, cpu.State.D[0]);
		Assert.Equal(0u, cpu.State.D[1]);
		Assert.Equal(0, bus.BeginInstructionTimingCalls);
		Assert.Equal(0, bus.FlushInstructionTimingCalls);
		Assert.Equal(0, bus.CompletedBatchInstructions);
		Assert.False(bus.IsDeferredCpuBusBatchActive);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void BatchedFixedPlanGraphMatchesSequentialExecuteInstruction(int dispatchValue)
	{
		var program = Words(
			0x7003, // MOVEQ #3,D0
			0x5281, // ADDQ.L #1,D1
			0x5340, // SUBQ.W #1,D0
			0x66FA, // BNE.S ADDQ
			0x60F6); // BRA.S reset
		var sequentialBus = CreateFastMemoryRunBus();
		var batchedBus = CreateFastMemoryRunBus();
		Write(sequentialBus.Memory, 0x1000, program);
		Write(batchedBus.Memory, 0x1000, program);
		var sequential = CreateCycleParityCpu(
			sequentialBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var batched = CreateCycleParityCpu(
			batchedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var boundary = new BusAccessBatchBoundary();

		ExecuteSequentially(sequential, 97);
		Assert.Equal(97, ((IM68kBatchCore)batched).ExecuteInstructions(
			97,
			long.MaxValue,
			boundary));

		AssertCachedRunParity(sequential, batched);
		Assert.True(boundary.PureCpuBatchCalls > 0);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void BatchedFastMemoryDbraMatchesSequentialExecuteInstruction(int dispatchValue)
	{
		var program = Words(
			0x2018, // MOVE.L (A0)+,D0
			0xD081, // ADD.L D1,D0
			0x23C0, 0x0000, 0x3000, // MOVE.L D0,$3000.L
			0x51CA, 0xFFF4); // DBRA D2,$1000
		var sequentialBus = CreateFastMemoryRunBus();
		var batchedBus = CreateFastMemoryRunBus();
		Write(sequentialBus.Memory, 0x1000, program);
		Write(batchedBus.Memory, 0x1000, program);
		for (var index = 0; index < 3; index++)
		{
			var value = unchecked(0x1020_3040u + (uint)index);
			WriteLongRaw(sequentialBus.Memory, 0x2000u + ((uint)index * 4), value);
			WriteLongRaw(batchedBus.Memory, 0x2000u + ((uint)index * 4), value);
		}

		var sequential = CreateCycleParityCpu(
			sequentialBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var batched = CreateCycleParityCpu(
			batchedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		sequential.State.A[0] = batched.State.A[0] = 0x2000;
		sequential.State.D[1] = batched.State.D[1] = 0x0101_0101;
		sequential.State.D[2] = batched.State.D[2] = 2;
		var boundary = new BusAccessBatchBoundary();

		ExecuteSequentially(sequential, 12);
		Assert.Equal(12, ((IM68kBatchCore)batched).ExecuteInstructions(
			12,
			long.MaxValue,
			boundary));

		AssertCachedRunParity(sequential, batched);
		Assert.Equal(
			ReadLongRaw(sequentialBus.Memory, 0x3000),
			ReadLongRaw(batchedBus.Memory, 0x3000));
		Assert.Equal(0, sequentialBus.FastLongReadCalls);
		Assert.True(batchedBus.FastLongReadCalls > 0);
		Assert.True(boundary.BusAccessBatchCalls > 0);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void BatchedTargetCycleMatchesSequentialStoppingRule(int dispatchValue)
	{
		var program = Words(0x5280, 0x60FC); // ADDQ.L #1,D0; BRA.S ADDQ
		var sequentialBus = CreateFastMemoryRunBus();
		var batchedBus = CreateFastMemoryRunBus();
		Write(sequentialBus.Memory, 0x1000, program);
		Write(batchedBus.Memory, 0x1000, program);
		var sequential = CreateCycleParityCpu(
			sequentialBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var batched = CreateCycleParityCpu(
			batchedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var targetCycle = sequential.State.Cycles + 83;
		var sequentialCount = 0;
		while (sequentialCount < 100 && sequential.State.Cycles < targetCycle)
		{
			sequential.ExecuteInstruction();
			sequentialCount++;
		}

		var batchedCount = ((IM68kBatchCore)batched).ExecuteInstructions(
			100,
			targetCycle,
			new BusAccessBatchBoundary());

		Assert.Equal(sequentialCount, batchedCount);
		AssertCachedRunParity(sequential, batched);
		Assert.True(batched.State.Cycles >= targetCycle);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void BatchedGraphExitAndExceptionMatchSequentialExecuteInstruction(int dispatchValue)
	{
		var program = Words(
			0x7001, // MOVEQ #1,D0
			0x5340, // SUBQ.W #1,D0
			0x66FC, // BNE.S SUBQ
			0x4AFC); // ILLEGAL
		var sequentialBus = CreateFastMemoryRunBus();
		var batchedBus = CreateFastMemoryRunBus();
		Write(sequentialBus.Memory, 0x1000, program);
		Write(batchedBus.Memory, 0x1000, program);
		WriteLongRaw(sequentialBus.Memory, 4u * 4u, 0x2000);
		WriteLongRaw(batchedBus.Memory, 4u * 4u, 0x2000);
		Write(sequentialBus.Memory, 0x2000, Words(0x4E71, 0x4E71));
		Write(batchedBus.Memory, 0x2000, Words(0x4E71, 0x4E71));
		var sequential = CreateCycleParityCpu(
			sequentialBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var batched = CreateCycleParityCpu(
			batchedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);

		ExecuteSequentially(sequential, 4);
		Assert.Equal(4, ((IM68kBatchCore)batched).ExecuteInstructions(
			4,
			long.MaxValue,
			new BusAccessBatchBoundary()));

		AssertCachedRunParity(sequential, batched);
		Assert.Equal(4, sequential.State.LastExceptionVector);
		Assert.Equal(sequential.State.LastExceptionVector, batched.State.LastExceptionVector);
		Assert.True(sequentialBus.Memory.AsSpan(0x7F00, 0x100).SequenceEqual(
			batchedBus.Memory.AsSpan(0x7F00, 0x100)));
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void BatchedTracedExecutionMatchesSequentialBusCallbacks(int dispatchValue)
	{
		var program = Words(0x7001, 0x5280, 0x60FC);
		var sequentialBus = new CycleCountingBus();
		var batchedBus = new CycleCountingBus();
		Write(sequentialBus.Memory, 0x1000, program);
		Write(batchedBus.Memory, 0x1000, program);
		var sequential = CreateCycleParityCpu(
			sequentialBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue);
		var batched = CreateCycleParityCpu(
			batchedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue);

		ExecuteSequentially(sequential, 31);
		Assert.Equal(31, ((IM68kBatchCore)batched).ExecuteInstructions(
			31,
			long.MaxValue,
			new BusAccessBatchBoundary()));

		AssertCycleParity(sequential, sequentialBus, batched, batchedBus);
	}
	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan)]
	public void ShortConditionalBranchNotTakenCommitsFallthroughFetchAfterInternalProgress(
		bool enableOpcodePlan,
		int dispatchValue)
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6702, 0x4E71, 0x4E71)); // BEQ.S not taken
		var cpu = CreateCycleParityCpu(
			bus,
			enableOpcodePlan,
			(M68kOpcodePlanDispatch)dispatchValue);
		cpu.State.StatusRegister &= unchecked((ushort)~M68kCpuState.Zero);

		var elapsed = cpu.ExecuteInstruction();
		var committedLookahead = Assert.Single(bus.CpuBusPhases, phase =>
			phase.InstructionProgramCounter == 0x1000 &&
			phase.AccessKind == M68kBusAccessKind.CpuInstructionFetch &&
			phase.Address == 0x1004);

		Assert.Equal(8, elapsed);
		Assert.Equal(6, committedLookahead.RequestedCycle);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void ShortConditionalBranchNotTakenRestoresIrcAfterOneWordEntry(
		int dispatchValue)
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6702, 0x4E71, 0x4E71)); // BEQ.S not taken
		var cpu = CreateCycleParityCpu(
			bus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);
		cpu.State.StatusRegister &= unchecked((ushort)~M68kCpuState.Zero);
		var pipeline = Assert.IsAssignableFrom<IM68000PipelineStateTransfer>(cpu);
		var entry = pipeline.ExportM68000PipelineState() with
		{
			PrefetchAddress = 0x1000,
			Word0 = 0x6702,
			Word1 = 0,
			ReadyCycle0 = 0,
			ReadyCycle1 = 0,
			PrefetchCount = 1,
			NextBusTransferCycle = 2,
			LastBusReadyCycle = 2,
			RetireBusCycle = 0
		};
		pipeline.ImportM68000PipelineState(in entry);

		var elapsed = cpu.ExecuteInstruction();
		var after = pipeline.ExportM68000PipelineState();
		var branchFetches = bus.CpuBusPhases
			.Where(phase =>
				phase.InstructionProgramCounter == 0x1000 &&
				phase.AccessKind == M68kBusAccessKind.CpuInstructionFetch)
			.ToArray();

		Assert.Equal(8, elapsed);
		Assert.Equal(new uint[] { 0x1002, 0x1004 }, branchFetches.Select(phase => phase.Address));
		Assert.Equal(2, after.PrefetchCount);
		Assert.Equal(0x1002u, after.PrefetchAddress);
	}
	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable, false)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, false)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, false)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, true)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, true)]
	public void ShortConditionalBranchNotTakenPreservesStartedFallthroughHeadBeforeInternalTailGap(
		bool enableOpcodePlan,
		int dispatchValue,
		bool executeBatch)
	{
		var bus = new M68000CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6702, 0x4E71, 0x4E71)); // BEQ.S not taken
		var cpu = CreateCycleParityCpu(
			bus,
			enableOpcodePlan,
			(M68kOpcodePlanDispatch)dispatchValue);
		cpu.State.StatusRegister &= unchecked((ushort)~M68kCpuState.Zero);
		cpu.State.Cycles = 0;
		var pipeline = Assert.IsAssignableFrom<IM68000PipelineStateTransfer>(cpu);
		var entry = pipeline.ExportM68000PipelineState() with
		{
			PrefetchAddress = 0x1000,
			Word0 = 0x6702,
			Word1 = 0,
			ReadyCycle0 = 0,
			ReadyCycle1 = 0,
			PrefetchCount = 1,
			NextBusTransferCycle = 2,
			LastBusReadyCycle = 2,
			RetireBusCycle = 0,
			HasPendingPrefetch = true,
			PendingPrefetchAddress = 0x1002,
			PendingPrefetchEarliestCycle = 2,
			PendingVirtualRequestedCycle = 0,
			PendingPrefetchAddressPhaseIssued = true
		};
		pipeline.ImportM68000PipelineState(in entry);
		bus.CpuBusPhases.Clear();

		if (executeBatch)
		{
			Assert.Equal(1, ((IM68kBatchCore)cpu).ExecuteInstructions(
				1,
				long.MaxValue,
				new BusAccessBatchBoundary()));
		}
		else
		{
			cpu.ExecuteInstruction();
		}

		var fetches = bus.CpuBusPhases
			.Where(phase =>
				phase.InstructionProgramCounter == 0x1000 &&
				phase.AccessKind == M68kBusAccessKind.CpuInstructionFetch)
			.ToArray();
		var after = pipeline.ExportM68000PipelineState();

		Assert.Equal(new uint[] { 0x1002, 0x1004 }, fetches.Select(phase => phase.Address));
		Assert.Equal(entry.PendingVirtualRequestedCycle, fetches[0].RequestedCycle);
		Assert.True(fetches[0].RequestedCycle < entry.PendingPrefetchEarliestCycle);
		Assert.Equal(fetches[0].CompletedCycle + 4, fetches[1].RequestedCycle);
		Assert.False(after.HasPendingPrefetch);
		Assert.False(after.PendingPrefetchAddressPhaseIssued);
		Assert.Equal(2, after.PrefetchCount);
		Assert.Equal(0x1002u, after.PrefetchAddress);
	}

	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void WordConditionalBranchNotTakenPreservesFallthroughQueueAndBusOrder(
		int dispatchValue)
	{
		var bus = new CycleCountingBus();
		Write(
			bus.Memory,
			0x1000,
			Words(0x6700, 0x0002, 0x4E71, 0x4E71)); // BEQ.W not taken
		var cpu = CreateCycleParityCpu(
			bus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);
		cpu.State.StatusRegister &= unchecked((ushort)~M68kCpuState.Zero);
		var pipeline = Assert.IsAssignableFrom<IM68000PipelineStateTransfer>(cpu);
		var entry = pipeline.ExportM68000PipelineState() with
		{
			PrefetchAddress = 0x1000,
			Word0 = 0x6700,
			Word1 = 0x0002,
			ReadyCycle0 = 0,
			ReadyCycle1 = 0,
			PrefetchCount = 2,
			NextBusTransferCycle = 0,
			LastBusReadyCycle = 0,
			RetireBusCycle = 0
		};
		pipeline.ImportM68000PipelineState(in entry);

		var elapsed = cpu.ExecuteInstruction();
		var after = pipeline.ExportM68000PipelineState();
		var branchFetches = bus.CpuBusPhases
			.Where(phase =>
				phase.InstructionProgramCounter == 0x1000 &&
				phase.AccessKind == M68kBusAccessKind.CpuInstructionFetch)
			.ToArray();

		Assert.Equal(12, elapsed);
		Assert.Equal(new uint[] { 0x1004, 0x1006 }, branchFetches.Select(phase => phase.Address));
		Assert.Equal(new long[] { 4, 6 }, branchFetches.Select(phase => phase.RequestedCycle));
		Assert.Equal(2, after.PrefetchCount);
		Assert.Equal(0x1004u, after.PrefetchAddress);
		Assert.Equal(0x4E71, after.Word0);
		Assert.Equal(0x4E71, after.Word1);
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan)]
	public void WordConditionalBranchCompletesBothFallthroughFetchesAfterDmaWait(
		bool enableOpcodePlan, int dispatch)
	{
		const int wait = 6;
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1008,
			DelayedInstructionFetchCycles = wait
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x6700, 0x0006, 0x4E71, 0x4E71));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.StatusRegister &= unchecked((ushort)~M68kCpuState.Zero);
		cpu.ExecuteInstruction(); // BRA primes the queue with the BEQ.W and its extension.
		var start = cpu.State.Cycles;

		var elapsed = cpu.ExecuteInstruction();

		var fetches = bus.InstructionFetchCycles.Where(fetch => fetch.Address is 0x1008 or 0x100A);
		Assert.Equal(new[] { (0x1008u, start + 6 + wait), (0x100Au, start + 10 + wait) }, fetches);
		Assert.Equal(12 + wait, elapsed);
		var after = ((IM68000PipelineStateTransfer)cpu).ExportM68000PipelineState();
		Assert.Equal(0x1008u, after.PrefetchAddress);
		Assert.Equal(2, after.PrefetchCount);
		Assert.False(after.HasPendingPrefetch);
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable, 0)]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable, 6)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, 0)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, 6)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, 0)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, 6)]
	public void PredecrementLongMoveSpendsTwoInternalClocksBeforeOperandRead(
		bool enableOpcodePlan, int dispatch, int wait)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedWordReadAddress = 0x2000,
			DelayedWordReadCycles = wait
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x2A20, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2000, Words(0x8142, 0x1700));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[0] = 0x2004;
		cpu.ExecuteInstruction(); // BRA primes MOVE.L -(A0),D5 and its successor.
		var successorFetch = bus.CpuBusPhases[^1].RequestedCycle;
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(new[] { 0x2000u, 0x2002u, 0x1008u }, bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(successorFetch + 6, bus.CpuBusPhases[0].RequestedCycle);
		Assert.Equal(bus.CpuBusPhases[0].RequestedCycle + 4 + wait, bus.CpuBusPhases[1].RequestedCycle);
		Assert.Equal(14 + wait, elapsed);
		Assert.Equal(0x2000u, cpu.State.A[0]);
		Assert.Equal(0x81421700u, cpu.State.D[5]);
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan)]
	public void IndexedWordMoveToAbsoluteLongWritesBeforeSuccessorFetches(
		bool enableOpcodePlan, int dispatch)
	{
		const int wait = 6;
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1008,
			DelayedInstructionFetchCycles = wait
		};
		// BRA.S primes the opcode and index extension. MOVE.W uses (A0,D0.W).
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x33F0, 0, 0, 0x2100, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2002, Words(0x8142));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[0] = 0x2000;
		cpu.State.D[0] = 2;
		cpu.ExecuteInstruction();
		var extensionRequest = bus.CpuBusPhases[^1].RequestedCycle;
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(new[] { 0x1008u, 0x2002u, 0x100Au, 0x2100u, 0x100Cu, 0x100Eu },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(extensionRequest + 6, bus.CpuBusPhases[0].RequestedCycle);
		Assert.True(bus.CpuBusPhases[3].IsWrite);
		Assert.Equal(26 + wait, elapsed);
		Assert.Equal(0x8142, ReadWord(bus.Memory, 0x2100));
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable, 0x33E8, 2)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, 0x33E8, 2)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, 0x33E8, 2)]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable, 0x33FA, 0x0FFC)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, 0x33FA, 0x0FFC)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, 0x33FA, 0x0FFC)]
	public void DisplacedWordMoveToAbsoluteLongWritesBeforeSuccessorFetches(
		bool enableOpcodePlan, int dispatch, ushort opcode, ushort displacement)
	{
		const int refillWait = 6;
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x100C,
			DelayedInstructionFetchCycles = refillWait
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, displacement, 0, 0x2100, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2002, Words(0x8142));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[0] = 0x2000;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(new[] { 0x1008u, 0x2002u, 0x100Au, 0x2100u, 0x100Cu, 0x100Eu },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.True(bus.CpuBusPhases[3].IsWrite);
		Assert.Equal(bus.CpuBusPhases[3].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(24 + refillWait, elapsed);
		Assert.Equal(0x8142, ReadWord(bus.Memory, 0x2100));
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable, 0x13D8, 1, 0x81EE)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, 0x13D8, 1, 0x81EE)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, 0x13D8, 1, 0x81EE)]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable, 0x33D8, 2, 0x8142)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, 0x33D8, 2, 0x8142)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, 0x33D8, 2, 0x8142)]
	public void PostincrementMoveToAbsoluteLongWritesBeforeBothRefills(
		bool enableOpcodePlan, int dispatch, ushort opcode, uint increment, ushort destinationWord)
	{
		const int refillWait = 6;
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x100A,
			DelayedInstructionFetchCycles = refillWait
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0, 0x2100, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2000, Words(0x8142));
		Write(bus.Memory, 0x2100, Words(0x12EE));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[0] = 0x2000;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(new[] { 0x2000u, 0x1008u, 0x2100u, 0x100Au, 0x100Cu },
			bus.CpuBusPhases.Select(phase => phase.Address));
		var write = bus.CpuBusPhases[2];
		Assert.True(write.IsWrite);
		Assert.Equal(write.CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(20 + refillWait, elapsed);
		Assert.Equal(0x2000u + increment, cpu.State.A[0]);
		Assert.Equal(destinationWord, ReadWord(bus.Memory, 0x2100));
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable, 0x8179, 0, 0x0142, 0x8000, 0x8142)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, 0x8179, 0, 0x0142, 0x8000, 0x8142)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, 0x8179, 0, 0x0142, 0x8000, 0x8142)]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable, 0xCD79, 6, 0x8142, 0x8100, 0x8100)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, 0xCD79, 6, 0x8142, 0x8100, 0x8100)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, 0xCD79, 6, 0x8142, 0x8100, 0x8100)]
	public void AbsoluteLongWordOrAndRefillBetweenOperandReadAndWrite(
		bool enableOpcodePlan, int dispatch, ushort opcode, int register, ushort operand, uint mask, ushort result)
	{
		const int refillWait = 6;
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x100C,
			DelayedInstructionFetchCycles = refillWait
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0, 0x3000, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x3000, Words(operand));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.D[register] = mask;
		cpu.State.StatusRegister |= M68kCpuState.Extend;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(new[] { 0x1008u, 0x100Au, 0x3000u, 0x100Cu, 0x3000u },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.False(bus.CpuBusPhases[2].IsWrite);
		Assert.True(bus.CpuBusPhases[4].IsWrite);
		Assert.Equal(bus.CpuBusPhases[1].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(20 + refillWait, elapsed);
		Assert.Equal(result, ReadWord(bus.Memory, 0x3000));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Negative));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Extend));
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan)]
	public void PostincrementWordOrRefillsBetweenOperandReadAndWrite(bool enableOpcodePlan, int dispatch)
	{
		const int refillWait = 6;
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1008,
			DelayedInstructionFetchCycles = refillWait
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x8B5E, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x3000, Words(0x0142, 0x55AA));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.D[5] = 0x8000;
		cpu.State.A[6] = 0x3000;
		cpu.State.StatusRegister |= M68kCpuState.Extend;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(new[] { 0x3000u, 0x1008u, 0x3000u },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.False(bus.CpuBusPhases[0].IsWrite);
		Assert.True(bus.CpuBusPhases[2].IsWrite);
		Assert.Equal(bus.CpuBusPhases[1].CompletedCycle, bus.CpuBusPhases[2].RequestedCycle);
		Assert.Equal(12 + refillWait, elapsed);
		Assert.Equal(0x8142, ReadWord(bus.Memory, 0x3000));
		Assert.Equal(0x55AA, ReadWord(bus.Memory, 0x3002));
		Assert.Equal(0x3002u, cpu.State.A[6]);
		Assert.True(cpu.State.GetFlag(M68kCpuState.Negative));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Extend));
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan)]
	public void ImmediateBsetPostincrementRefillsBetweenOperandReadAndWrite(bool enableOpcodePlan, int dispatch)
	{
		const int refillWait = 6;
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x100A,
			DelayedInstructionFetchCycles = refillWait
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x08DE, 0, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x3000, Words(0x1062));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[6] = 0x3000;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(new[] { 0x1008u, 0x3000u, 0x100Au, 0x3000u },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.False(bus.CpuBusPhases[1].IsWrite);
		Assert.True(bus.CpuBusPhases[3].IsWrite);
		Assert.Equal(bus.CpuBusPhases[2].CompletedCycle, bus.CpuBusPhases[3].RequestedCycle);
		Assert.Equal(16 + refillWait, elapsed);
		Assert.Equal(0x1162, ReadWord(bus.Memory, 0x3000));
		Assert.Equal(0x3001u, cpu.State.A[6]);
		Assert.True(cpu.State.GetFlag(M68kCpuState.Zero));
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan)]
	public void PcIndexedWordMoveWaitsBeforeTheSourceRefill(bool enableOpcodePlan, int dispatch)
	{
		var bus = new M68000CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x343B, 0, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x3000, Words(0x8142));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.D[0] = 0x3000 - 0x1006;
		cpu.ExecuteInstruction();
		var extensionRequest = bus.CpuBusPhases[^1].RequestedCycle;
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(new[] { 0x1008u, 0x3000u, 0x100Au }, bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(extensionRequest + 6, bus.CpuBusPhases[0].RequestedCycle);
		Assert.Equal(bus.CpuBusPhases[0].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(14, elapsed);
		Assert.Equal(0x8142u, cpu.State.D[2]);
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan)]
	public void IndexedWordMoveToDisplacementWaitsBeforeTheSourceRefill(bool enableOpcodePlan, int dispatch)
	{
		var bus = new M68000CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x3370, 0, 4, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2002, Words(0x8142));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[0] = 0x2000;
		cpu.State.A[1] = 0x3000;
		cpu.State.D[0] = 2;
		cpu.ExecuteInstruction();
		var extensionRequest = bus.CpuBusPhases[^1].RequestedCycle;
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(new[] { 0x1008u, 0x2002u, 0x100Au, 0x3004u, 0x100Cu },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(extensionRequest + 6, bus.CpuBusPhases[0].RequestedCycle);
		Assert.True(bus.CpuBusPhases[3].IsWrite);
		Assert.Equal(bus.CpuBusPhases[2].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(22, elapsed);
		Assert.Equal(0x8142, ReadWord(bus.Memory, 0x3004));
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan)]
	public void IndexedLongMoveToIndirectWaitsBeforeTheSourceRefill(bool enableOpcodePlan, int dispatch)
	{
		var bus = new M68000CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x22B0, 0, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2002, Words(0x8142, 0x1700));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[0] = 0x2000;
		cpu.State.A[1] = 0x3000;
		cpu.State.D[0] = 2;
		cpu.ExecuteInstruction();
		var extensionRequest = bus.CpuBusPhases[^1].RequestedCycle;
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(new[] { 0x1008u, 0x2002u, 0x3000u, 0x3002u, 0x100Au },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(M68kOperandSize.Long, bus.CpuBusPhases[1].Size);
		Assert.Equal(M68kOperandSize.Word, bus.CpuBusPhases[2].Size);
		Assert.Equal(M68kOperandSize.Word, bus.CpuBusPhases[3].Size);
		Assert.Equal(extensionRequest + 6, bus.CpuBusPhases[0].RequestedCycle);
		Assert.Equal(26, elapsed);
		Assert.Equal(0x8142, ReadWord(bus.Memory, 0x3000));
		Assert.Equal(0x1700, ReadWord(bus.Memory, 0x3002));
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan)]
	public void AbsoluteLongWordMoveReadsOperandBeforeFinalRefill(
		bool enableOpcodePlan, int dispatch)
	{
		const int wait = 6;
		var bus = new M68000CycleCountingBus
		{
			DelayedWordReadAddress = 0x3000,
			DelayedWordReadCycles = wait
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x3439, 0, 0x3000, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x3000, Words(0x8142));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(new[] { 0x1008u, 0x100Au, 0x3000u, 0x100Cu },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(16 + wait, elapsed);
		Assert.Equal(0x8142u, cpu.State.D[2]);
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan)]
	public void AbsoluteLongWordClearRefillsBetweenOperandReadAndWrite(
		bool enableOpcodePlan, int dispatch)
	{
		const int refillWait = 6;
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x100C,
			DelayedInstructionFetchCycles = refillWait
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x4279, 0, 0x3000, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x3000, Words(0x8142));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.StatusRegister |= M68kCpuState.Extend;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(new[] { 0x1008u, 0x100Au, 0x3000u, 0x100Cu, 0x3000u },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.False(bus.CpuBusPhases[2].IsWrite);
		Assert.True(bus.CpuBusPhases[4].IsWrite);
		Assert.Equal(20 + refillWait, elapsed);
		Assert.Equal(0, ReadWord(bus.Memory, 0x3000));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Zero));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Extend));
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan)]
	public void WordPostincrementMoveRefillsBeforeTheNextPopAfterDmaWait(
		bool enableOpcodePlan, int dispatch)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedWordReadAddress = 0x3000,
			DelayedWordReadCycles = 6
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x341F, 0x321F, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x3000, Words(0x8142, 0x2468));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[7] = 0x3000;
		cpu.ExecuteInstruction(); // Prime the queue with the two MOVE.W opcodes.
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();
		cpu.ExecuteInstruction();

		Assert.Equal(new[] { 0x3000u, 0x1008u, 0x3002u, 0x100Au },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(0x3004u, cpu.State.A[7]);
		Assert.Equal(0x8142u, cpu.State.D[2]);
		Assert.Equal(0x2468u, cpu.State.D[1]);
	}

	[Theory]
	[InlineData((int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData((int)M68kOpcodePlanDispatch.PackedPlan)]
	public void WordPostincrementMoveRetiresWhenTheFastRefillWordIsReady(int dispatch)
	{
		var bus = new M68000CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			FastInstructionFetchBusTail = true,
			DelayedWordReadAddress = 0x3000,
			DelayedWordReadCycles = 6
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x341F, 0x321F, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x3000, Words(0x8142, 0x2468));
		using var cpu = CreateCycleParityCpu(bus, true, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[7] = 0x3000;
		cpu.ExecuteInstruction(); // Prime the queue with the two MOVE.W opcodes.
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		Assert.Equal(0x1008u, bus.CpuBusPhases[1].Address);
		var refillReady = bus.CpuBusPhases[1].CompletedCycle;
		Assert.Equal(refillReady, cpu.State.Cycles);
		var pipeline = ((IM68000PipelineStateTransfer)cpu).ExportM68000PipelineState();
		Assert.Equal(refillReady + 4, pipeline.NextBusTransferCycle);

		cpu.ExecuteInstruction();

		var nextOperand = bus.CpuBusPhases[2];
		Assert.Equal(0x3002u, nextOperand.Address);
		Assert.True(nextOperand.RequestedCycle + bus.M68000BusCycleStartDelay >= pipeline.NextBusTransferCycle);
	}

	[Theory]
	[InlineData(0x0840, 3, 10, false)]
	[InlineData(0x0840, 25, 12, true)]
	[InlineData(0x0880, 3, 12, true)]
	[InlineData(0x0880, 25, 14, false)]
	[InlineData(0x08C0, 3, 10, true)]
	[InlineData(0x08C0, 25, 12, false)]
	public void ImmediateRegisterBitChangePreservesInternalClocksAfterDmaWait(
		ushort opcode, ushort bit, int nominalCycles, bool enableOpcodePlan)
	{
		const int wait = 6;
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x100A,
			DelayedInstructionFetchCycles = wait
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, bit, 0x4E71, 0x4E71));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, M68kOpcodePlanDispatch.PackedPlan);
		cpu.ExecuteInstruction(); // BRA primes the queue with the bit instruction and its extension.

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(nominalCycles + wait, elapsed);
		Assert.Equal(0x1008u, cpu.State.ProgramCounter);
	}

	[Theory]
	[InlineData(0x81C1, 0u, 50, 146, false, 0, 0, 0)] // DIVS.W D1,D0
	[InlineData(0x81C1, 0u, -50, 148, true, 0, 6, 0)]
	[InlineData(0x81C1, 0x0032_0000u, -50, 12, false, 0, 0, 0)]
	[InlineData(0x80C1, 0u, 50, 132, false, 0, 6, 0)] // DIVU.W D1,D0
	[InlineData(0x80C1, 0x0032_0000u, 50, 6, false, 0, 0, 0)]
	[InlineData(0x81D0, 0u, 50, 146, false, 6, 4, 0)] // DIVS.W (A0),D0
	[InlineData(0x80D0, 0u, 50, 132, false, 4, 0, 0)]
	[InlineData(0x81E0, 0u, 50, 146, false, 6, 4, 2)] // DIVS.W -(A0),D0
	[InlineData(0x81F0, 0u, 50, 146, false, 6, 4, 6)] // DIVS.W (0,A0,D2.W),D0
	[InlineData(0x80FB, 0u, 50, 132, false, 6, 4, 6)] // DIVU.W (0,PC,D2.W),D0
	public void M68000WordDividePollsAndRefillsAfterInternalExecution(
		ushort opcode, uint dividend, short divisor, int internalCycles, bool earlyIplPoll,
		int operandWait, int fetchWait, int operandReadOffset)
	{
		var indexed = opcode is 0x81F0 or 0x80FB;
		var nextOpcodeAddress = indexed ? 0x1008u : 0x1006u;
		var refillAddress = nextOpcodeAddress + 2;
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = refillAddress,
			DelayedInstructionFetchCycles = fetchWait,
			DelayedWordReadAddress = 0x2000,
			DelayedWordReadCycles = operandWait
		};
		Write(bus.Memory, 0x1000, indexed
			? Words(0x6002, 0x4E71, opcode, 0x2000, 0x4E71, 0x4E71)
			: Words(0x6002, 0x4E71, opcode, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2000, Words(unchecked((ushort)divisor)));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan: earlyIplPoll);
		cpu.ExecuteInstruction(); // Prime the divide and its following word.
		cpu.State.D[0] = dividend;
		cpu.State.D[1] = unchecked((ushort)divisor);
		cpu.State.D[2] = opcode == 0x80FB ? 0xFFAu : 0u;
		cpu.State.A[0] = opcode == 0x81E0 ? 0x2002u : 0x2000u;
		bus.CpuBusPhases.Clear();
		var start = cpu.State.Cycles;

		var elapsed = cpu.ExecuteInstruction();

		if ((opcode & 0x38) != 0)
		{
			var operand = Assert.Single(bus.CpuBusPhases, access => access.Address == 0x2000);
			Assert.Equal(start + operandReadOffset, operand.RequestedCycle);
		}
		if (indexed)
		{
			var opcodeFetch = Assert.Single(bus.CpuBusPhases, access => access.Address == nextOpcodeAddress);
			Assert.Equal(start + 2, opcodeFetch.RequestedCycle);
		}
		var phase = Assert.Single(bus.CpuBusPhases, access => access.Address == refillAddress);
		var sourceCycles = (opcode & 0x38) == 0 ? 0 : operandReadOffset + 4 + operandWait;
		var refill = start + sourceCycles + internalCycles;
		Assert.Equal(refill, phase.RequestedCycle);
		Assert.Equal(refill - (earlyIplPoll ? 2 : 0), ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(sourceCycles + internalCycles + 4 + fetchWait, elapsed);
		Assert.Equal(nextOpcodeAddress, cpu.State.ProgramCounter);
	}

	[Theory]
	[InlineData(0xC141, 6, 0x1008u, (int)M68kOpcodePlanDispatch.Scalar)]
	[InlineData(0xC149, 6, 0x1008u, (int)M68kOpcodePlanDispatch.PackedPlan)]
	[InlineData(0xC189, 6, 0x1008u, (int)M68kOpcodePlanDispatch.Scalar)]
	[InlineData(0xD0B9, 22, 0x100Cu, (int)M68kOpcodePlanDispatch.Scalar)]
	[InlineData(0x90B9, 22, 0x100Cu, (int)M68kOpcodePlanDispatch.PackedPlan)]
	[InlineData(0x5280, 8, 0x1008u, (int)M68kOpcodePlanDispatch.Scalar)] // ADDQ.L #1,D0
	[InlineData(0x5380, 8, 0x1008u, (int)M68kOpcodePlanDispatch.PackedPlan)] // SUBQ.L #1,D0
	[InlineData(0x5889, 8, 0x1008u, (int)M68kOpcodePlanDispatch.Scalar)] // ADDQ.L #4,A1
	[InlineData(0x5548, 8, 0x1008u, (int)M68kOpcodePlanDispatch.PackedPlan)] // SUBQ.W #2,A0
	[InlineData(0x0080, 16, 0x100Cu, (int)M68kOpcodePlanDispatch.Scalar)] // ORI.L #$2000,D0
	[InlineData(0x0080, 16, 0x100Cu, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(0x0080, 16, 0x100Cu, (int)M68kOpcodePlanDispatch.PackedPlan)]
	[InlineData(0x0280, 16, 0x100Cu, (int)M68kOpcodePlanDispatch.Scalar)] // ANDI.L #$2000,D0
	[InlineData(0x0280, 16, 0x100Cu, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(0x0280, 16, 0x100Cu, (int)M68kOpcodePlanDispatch.PackedPlan)]
	[InlineData(0x0A80, 16, 0x100Cu, (int)M68kOpcodePlanDispatch.Scalar)] // EORI.L #$2000,D0
	[InlineData(0x0A80, 16, 0x100Cu, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(0x0A80, 16, 0x100Cu, (int)M68kOpcodePlanDispatch.PackedPlan)]
	[InlineData(0x0C80, 14, 0x100Cu, (int)M68kOpcodePlanDispatch.Scalar)] // CMPI.L #$2000,D0
	[InlineData(0x0C80, 14, 0x100Cu, (int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData(0x0C80, 14, 0x100Cu, (int)M68kOpcodePlanDispatch.PackedPlan)]
	public void M68000InternalTailFollowsTheFinalPrefetchAfterDmaWait(
		ushort opcode, int nominalCycles, uint delayedFetchAddress, int dispatchValue)
	{
		const int wait = 6;
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = delayedFetchAddress,
			DelayedInstructionFetchCycles = wait,
			LongwordReadCycles = 6
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0, 0x2000, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2000, Words(0, 1));
		var dispatch = (M68kOpcodePlanDispatch)dispatchValue;
		using var cpu = CreateCycleParityCpu(bus, dispatch != M68kOpcodePlanDispatch.Scalar, dispatch);
		cpu.ExecuteInstruction();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(nominalCycles + wait, elapsed);
	}

	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void BatchedM68000LongImmediateDataInstructionsKeepInternalCyclesAfterDmaWait(int dispatchValue)
	{
		const int wait = 6;
		var dispatch = (M68kOpcodePlanDispatch)dispatchValue;
		var instructions = new (ushort Opcode, int Cycles)[]
		{
			(0x0080, 16), // ORI.L #$0B4A0003,D0
			(0x0280, 16), // ANDI.L #$0B4A0003,D0
			(0x0A80, 16), // EORI.L #$0B4A0003,D0
			(0x0C80, 14), // CMPI.L #$0B4A0003,D0
		};
		foreach (var (opcode, cycles) in instructions)
		{
			var bus = new M68000CycleCountingBus
			{
				DelayedInstructionFetchAddress = 0x100C,
				DelayedInstructionFetchCycles = wait
			};
			Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x0B4A, 0x0003, 0x4843, 0x3605));
			using var cpu = CreateCycleParityCpu(bus, true, dispatch, enableCpuBusPhaseTrace: false);
			cpu.ExecuteInstruction();
			var start = cpu.State.Cycles;
			var boundary = new BusAccessBatchBoundary();

			Assert.Equal(2, ((IM68kBatchCore)cpu).ExecuteInstructions(2, long.MaxValue, boundary));
			Assert.Equal(cycles + wait + 4, cpu.State.Cycles - start);
			Assert.Equal(0x100Cu, cpu.State.ProgramCounter);
		}
	}

	[Theory]
	[InlineData(0xDCE4, 0x21FEu, 0x21FEu, 0x2FFEu, 14)] // ADDA.W -(A4),A6
	[InlineData(0x9CE4, 0x21FEu, 0x21FEu, 0x3002u, 14)] // SUBA.W -(A4),A6
	[InlineData(0xDCD4, 0x2200u, 0x2200u, 0x2FFEu, 12)] // ADDA.W (A4),A6
	[InlineData(0x9CDC, 0x2200u, 0x2202u, 0x3002u, 12)] // SUBA.W (A4)+,A6
	[InlineData(0xDCF4, 0x2202u, 0x2200u, 0x2FFEu, 18)] // ADDA.W (2,A4,D0.W),A6
	[InlineData(0x9CF4, 0x2202u, 0x2200u, 0x3002u, 18)] // SUBA.W (2,A4,D0.W),A6
	public void M68000WordAddressArithmeticTimesOperandAndContendedRefill(
		ushort opcode, uint source, uint sourceRegisterAfter, uint destinationAfter, int nominalCycles)
	{
		const int refillWait = 6;
		var mode = (opcode >> 3) & 7;
		var indexed = mode == 6;
		var finalRefill = indexed ? 0x100Au : 0x1008u;
		var code = indexed
			? Words(0x6002, 0x4E71, opcode, 0x0002, 0x4E71, 0x4E71)
			: Words(0x6002, 0x4E71, opcode, 0x4E71, 0x4E71);
		foreach (var dispatch in new[] { M68kOpcodePlanDispatch.Scalar, M68kOpcodePlanDispatch.KindTable, M68kOpcodePlanDispatch.PackedPlan })
		{
			var bus = new M68000CycleCountingBus
			{
				DelayedInstructionFetchAddress = finalRefill,
				DelayedInstructionFetchCycles = refillWait
			};
			Write(bus.Memory, 0x1000, code);
			Write(bus.Memory, (int)source, Words(0xFFFE));
			using var cpu = CreateCycleParityCpu(bus, dispatch != M68kOpcodePlanDispatch.Scalar, dispatch);
			cpu.State.A[4] = 0x2200;
			cpu.State.A[6] = 0x3000;
			cpu.ExecuteInstruction();
			var previousFetch = bus.CpuBusPhases.Last(phase => phase.Address == 0x1006);
			bus.CpuBusPhases.Clear();

			var elapsed = cpu.ExecuteInstruction();

			var phases = bus.CpuBusPhases;
			Assert.Equal(indexed ? new[] { 0x1008u, source, finalRefill } : new[] { source, finalRefill },
				phases.Select(phase => phase.Address));
			Assert.Equal(previousFetch.RequestedCycle + (mode is 4 or 6 ? 6 : 4), phases[0].RequestedCycle);
			Assert.Equal(M68kBusAccessKind.CpuDataRead, phases[^2].AccessKind);
			Assert.Equal(phases[^2].RequestedCycle + 4, phases[^1].RequestedCycle);
			Assert.Equal(nominalCycles + refillWait, elapsed);
			Assert.Equal(sourceRegisterAfter, cpu.State.A[4]);
			Assert.Equal(destinationAfter, cpu.State.A[6]);
		}
	}

	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void BatchedM68000QuickArithmeticRetainsInternalCyclesAfterDmaWait(int dispatchValue)
	{
		const int wait = 6;
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1008,
			DelayedInstructionFetchCycles = wait
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x5380, 0x4E71, 0x4E71, 0x4E71));
		using var cpu = CreateCycleParityCpu(
			bus, true, (M68kOpcodePlanDispatch)dispatchValue, enableCpuBusPhaseTrace: false);
		cpu.State.D[0] = 2;
		cpu.ExecuteInstruction();
		var start = cpu.State.Cycles;
		var boundary = new BusAccessBatchBoundary();

		Assert.Equal(2, ((IM68kBatchCore)cpu).ExecuteInstructions(2, long.MaxValue, boundary));
		Assert.Equal(2, boundary.BusAccessBatchInstructions);
		Assert.Equal(8 + wait + 4, cpu.State.Cycles - start);
		Assert.Equal(1u, cpu.State.D[0]);
	}

	[Theory]
	[InlineData(0xD030, 0)] // ADD.B (0,A0,D2.W),D0
	[InlineData(0xD030, 6)]
	[InlineData(0x9030, 0)] // SUB.B (0,A0,D2.W),D0
	[InlineData(0x9030, 6)]
	[InlineData(0x8030, 0)] // OR.B (0,A0,D2.W),D0
	[InlineData(0x8030, 6)]
	[InlineData(0x3030, 0)] // MOVE.W (0,A0,D2.W),D0
	[InlineData(0x3030, 6)]
	public void M68000IndexedDataSourceKeepsTheRefillsOnEitherSideOfTheOperand(
		ushort opcode, int readWait)
	{
		var bus = new M68000CycleCountingBus
		{
			DataByteReadDelayCycles = readWait,
			DelayedWordReadAddress = 0x2006,
			DelayedWordReadCycles = readWait
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x2000, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2006, Words(0x0102));
		using var cpu = CreateCycleParityCpu(bus, true);
		cpu.State.A[0] = 0x2000;
		cpu.State.D[2] = 6;
		cpu.ExecuteInstruction();
		var extensionRequest = bus.CpuBusPhases[^1].RequestedCycle;
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(new uint[] { 0x1008, 0x2006, 0x100a },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(extensionRequest + 6, bus.CpuBusPhases[0].RequestedCycle);
		Assert.Equal(bus.CpuBusPhases[0].RequestedCycle + 4, bus.CpuBusPhases[1].RequestedCycle);
		Assert.Equal(bus.CpuBusPhases[1].RequestedCycle + 4 + readWait, bus.CpuBusPhases[2].RequestedCycle);
		Assert.Equal(14 + readWait, elapsed);
	}

	[Theory]
	[InlineData(-1, 0x95F3, 0x3000u)]
	[InlineData(0, 0x95F3, 0x3000u)]
	[InlineData(1, 0x95F3, 0x3000u)]
	[InlineData(2, 0x95F3, 0x3000u)]
	[InlineData(-1, 0xD5F3, 0x5000u)]
	[InlineData(0, 0xD5F3, 0x5000u)]
	[InlineData(1, 0xD5F3, 0x5000u)]
	[InlineData(2, 0xD5F3, 0x5000u)]
	public void M68000IndexedLongAddressArithmeticTimesBothRefills(int dispatch, ushort opcode, uint expected)
	{
		const int operandWait = 6;
		const int finalRefillWait = 8;
		var bus = new M68000CycleCountingBus
		{
			LongwordReadCycles = 6 + operandWait,
			DelayedInstructionFetchAddress = 0x100A,
			DelayedInstructionFetchCycles = finalRefillWait
		};
		// SUBA.L/ADDA.L (0,A3,D1.W),A2 after a branch that primes the extension.
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x1000, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2006, Words(0, 0x1000));
		using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
			dispatch < 0 ? M68kOpcodePlanDispatch.Scalar : (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[2] = 0x4000;
		cpu.State.A[3] = 0x2000;
		cpu.State.D[1] = 6;
		cpu.State.StatusRegister = 0x271F;
		cpu.ExecuteInstruction();
		var extensionRequest = bus.CpuBusPhases[^1].RequestedCycle;
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(extensionRequest + 6, bus.CpuBusPhases[0].RequestedCycle);
		Assert.Equal(new uint[] { 0x1008, 0x2006, 0x100A },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(bus.CpuBusPhases[0].RequestedCycle + 4, bus.CpuBusPhases[1].RequestedCycle);
		Assert.Equal(bus.CpuBusPhases[1].CompletedCycle, bus.CpuBusPhases[2].RequestedCycle);
		Assert.Equal(bus.CpuBusPhases[2].CompletedCycle + 2, cpu.State.Cycles);
		Assert.Equal(20 + operandWait + finalRefillWait, elapsed);
		Assert.Equal(expected, cpu.State.A[2]);
		Assert.Equal(0x271F, cpu.State.StatusRegister);
	}

	[Theory]
	[InlineData(4, 10, false)]
	[InlineData(20, 12, true)]
	public void M68000ImmediateBsetRetainsItsInternalClocksAfterDmaWait(
		ushort bit, int nominalCycles, bool enableOpcodePlan)
	{
		const int wait = 6;
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x100Au,
			DelayedInstructionFetchCycles = wait
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x08C7, bit, 0x4E71, 0x4E71));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, M68kOpcodePlanDispatch.PackedPlan);
		cpu.ExecuteInstruction();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(nominalCycles + wait, elapsed);
		Assert.Equal(1u << bit, cpu.State.D[7]);
	}

	[Theory]
	[InlineData(0, 0x20FC)]
	[InlineData(1, 0x20FC)]
	[InlineData(2, 0x20FC)]
	[InlineData(0, 0x30F9)]
	[InlineData(1, 0x30F9)]
	[InlineData(2, 0x30F9)]
	public void M68000ExtendedSourceMoveToPostincrementRefillsAfterTheWrite(int dispatch, ushort opcode)
	{
		const int refillWait = 6;
		var bus = new M68000CycleCountingBus
		{
			LongwordWriteCycles = 6,
			DelayedInstructionFetchAddress = 0x100C,
			DelayedInstructionFetchCycles = refillWait
		};
		var immediate = opcode == 0x20FC;
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode,
			immediate ? (ushort)0x1122 : (ushort)0, immediate ? (ushort)0x3344 : (ushort)0x3000, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2000, Words(0xAAAA, 0xBBBB));
		Write(bus.Memory, 0x3000, Words(0x8142));
		using var cpu = CreateCycleParityCpu(bus, dispatch != (int)M68kOpcodePlanDispatch.Scalar,
			(M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[0] = 0x2000;
		cpu.State.StatusRegister |= M68kCpuState.Extend;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		Assert.Equal(immediate
				? new uint[] { 0x1008, 0x100A, 0x2000, 0x100C }
				: new uint[] { 0x1008, 0x100A, 0x3000, 0x2000, 0x100C },
			phases.Select(phase => phase.Address));
		Assert.True(phases[^2].IsWrite);
		Assert.Equal(20 + refillWait, elapsed);
		Assert.Equal(phases[1].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(immediate ? 0x2004u : 0x2002u, cpu.State.A[0]);
		Assert.Equal(immediate ? 0x11223344u : 0x8142BBBBu, ReadLong(bus.Memory, 0x2000));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Extend));
		Assert.Equal(!immediate, cpu.State.GetFlag(M68kCpuState.Negative));
	}

	[Theory]
	[InlineData((int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData((int)M68kOpcodePlanDispatch.PackedPlan)]
	public void M68000MoveLongPostincrementRefillsBeforeFollowingDbra(int dispatch)
	{
		var bus = new M68000CycleCountingBus
		{
			LongwordWriteCycles = 6,
			ZeroWaitInstructionFetch = true,
			FastInstructionFetchBusTail = true
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x20C2, 0x51C8, 0xFFFC, 0x4E71));
		using var cpu = CreateCycleParityCpu(bus, true, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[0] = 0x2000;
		cpu.State.D[0] = 3;
		cpu.State.D[2] = 0x12345678;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var write = Assert.Single(bus.CpuBusPhases.Where(phase => phase.IsWrite));
		var refill = Assert.Single(bus.CpuBusPhases.Where(phase => phase.AccessKind == M68kBusAccessKind.CpuInstructionFetch));
		Assert.Equal(0x1008u, refill.Address);
		Assert.Equal(write.RequestedCycle + 8, refill.RequestedCycle);

		Assert.Equal(0x2004u, cpu.State.A[0]);
		Assert.Equal(0x1006u, cpu.State.ProgramCounter);
	}

	[Theory]
	[InlineData((int)M68kOpcodePlanDispatch.Scalar)]
	[InlineData((int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData((int)M68kOpcodePlanDispatch.PackedPlan)]
	public void M68000PredecrementByteMoveSpendsAddressTimeBeforeSourceRead(int dispatch)
	{
		var bus = new M68000CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x1323, 0x4E71, 0x4E71, 0x4E71));
		using var cpu = CreateCycleParityCpu(bus, dispatch != (int)M68kOpcodePlanDispatch.Scalar,
			(M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[3] = 0x2200;
		cpu.State.A[1] = 0x2000;
		bus.Memory[0x21FF] = 0xA5;
		cpu.ExecuteInstruction();
		var previousFetch = bus.CpuBusPhases.Last(phase => phase.Address == 0x1006);
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var source = bus.CpuBusPhases.First();
		Assert.Equal(0x21FFu, source.Address);
		Assert.Equal(M68kBusAccessKind.CpuDataRead, source.AccessKind);
		Assert.Equal(previousFetch.RequestedCycle + 6, source.RequestedCycle);
		Assert.Equal(new uint[] { 0x21FF, 0x1008, 0x1FFF },
			bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(0xA5, bus.Memory[0x1FFF]);
	}

	[Theory]
	[InlineData((int)M68kOpcodePlanDispatch.Scalar)]
	[InlineData((int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData((int)M68kOpcodePlanDispatch.PackedPlan)]
	public void M68000PredecrementWordMoveSpendsAddressTimeBeforeSourceRead(int dispatch)
	{
		var bus = new M68000CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x3C23, 0x4E71, 0x4E71, 0x4E71));
		using var cpu = CreateCycleParityCpu(bus, dispatch != (int)M68kOpcodePlanDispatch.Scalar,
			(M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[3] = 0x2200;
		cpu.State.D[6] = 0x12345678;
		Write(bus.Memory, 0x21FE, Words(0xA5A6));
		cpu.ExecuteInstruction();
		var previousFetch = bus.CpuBusPhases.Last(phase => phase.Address == 0x1006);
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var source = bus.CpuBusPhases.First();
		Assert.Equal(0x21FEu, source.Address);
		Assert.Equal(M68kBusAccessKind.CpuDataRead, source.AccessKind);
		Assert.Equal(previousFetch.RequestedCycle + 6, source.RequestedCycle);
		var refill = Assert.Single(bus.CpuBusPhases.Where(phase =>
			phase.AccessKind == M68kBusAccessKind.CpuInstructionFetch));
		Assert.Equal(0x1008u, refill.Address);
		Assert.Equal(source.RequestedCycle + 4, refill.RequestedCycle);
		Assert.Equal(0x21FEu, cpu.State.A[3]);
		Assert.Equal(0x1234A5A6u, cpu.State.D[6]);
	}

	[Theory]
	[InlineData((int)M68kOpcodePlanDispatch.Scalar, 0)]
	[InlineData((int)M68kOpcodePlanDispatch.Scalar, 2)]
	[InlineData((int)M68kOpcodePlanDispatch.KindTable, 0)]
	[InlineData((int)M68kOpcodePlanDispatch.KindTable, 2)]
	[InlineData((int)M68kOpcodePlanDispatch.PackedPlan, 0)]
	[InlineData((int)M68kOpcodePlanDispatch.PackedPlan, 2)]
	public void M68000PredecrementMoveaLongSpendsAddressTimeBeforeSourceRead(int dispatch, int destination)
	{
		var bus = new M68000CycleCountingBus();
		ushort opcode = (ushort)(0x2060 | (destination << 9));
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x4E71, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x21FC, Words(0x1234, 0x5678));
		using var cpu = CreateCycleParityCpu(bus, dispatch != (int)M68kOpcodePlanDispatch.Scalar,
			(M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[0] = 0x2200;
		cpu.ExecuteInstruction();
		var previousFetch = bus.CpuBusPhases.Last(phase => phase.Address == 0x1006);
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var source = bus.CpuBusPhases.First();
		Assert.Equal(0x21FCu, source.Address);
		Assert.Equal(M68kBusAccessKind.CpuDataRead, source.AccessKind);
		Assert.Equal(previousFetch.RequestedCycle + 6, source.RequestedCycle);
		Assert.Equal(new uint[] { 0x21FC, 0x21FE, 0x1008 }, bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(source.CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(0x12345678u, cpu.State.A[destination]);
		Assert.Equal(destination == 0 ? 0x12345678u : 0x21FCu, cpu.State.A[0]);
	}

	[Theory]
	[InlineData((int)M68kOpcodePlanDispatch.Scalar)]
	[InlineData((int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData((int)M68kOpcodePlanDispatch.PackedPlan)]
	public void M68000IndexedByteMoveSpendsIndexTimeBeforeTheFirstRefill(int dispatch)
	{
		var bus = new M68000CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x1532, 0x20FF, 0x4E71, 0x4E71));
		using var cpu = CreateCycleParityCpu(bus, dispatch != (int)M68kOpcodePlanDispatch.Scalar,
			(M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[2] = 0x2000;
		cpu.State.D[2] = 4;
		bus.Memory[0x2003] = 0xA5;
		cpu.ExecuteInstruction();
		var indexWord = bus.CpuBusPhases.Last(phase => phase.Address == 0x1006);
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var refill = bus.CpuBusPhases.First();
		Assert.Equal(0x1008u, refill.Address);
		Assert.Equal(indexWord.RequestedCycle + 6, refill.RequestedCycle);
		Assert.Equal(0xA5, bus.Memory[0x1FFF]);
	}

	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedShortSelfBranchBatchMatchesScalarQueueAndBusOrder(int dispatchValue)
	{
		var scalarBus = new CycleCountingBus();
		var plannedBus = new CycleCountingBus();
		Write(scalarBus.Memory, 0x1000, Words(0x60FE)); // BRA.S self
		Write(plannedBus.Memory, 0x1000, Words(0x60FE));
		var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false);
		var planned = CreateCycleParityCpu(
			plannedBus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);
		planned.PlannedInterpreterCountersEnabled = true;
		var scalarBoundary = new BusAccessBatchBoundary();
		var plannedBoundary = new BusAccessBatchBoundary();

		Assert.Equal(32, ((IM68kBatchCore)scalar).ExecuteInstructions(32, long.MaxValue, scalarBoundary));
		Assert.Equal(32, ((IM68kBatchCore)planned).ExecuteInstructions(32, long.MaxValue, plannedBoundary));

		AssertCycleParity(scalar, scalarBus, planned, plannedBus);
		Assert.Equal(
			((IM68000PrefetchDiagnostics)scalar).CapturePrefetchDiagnosticState(),
			((IM68000PrefetchDiagnostics)planned).CapturePrefetchDiagnosticState());
		Assert.Equal(32, scalarBoundary.BeforeInstructionCalls);
		Assert.Equal(32, scalarBoundary.AfterInstructionCalls);
		Assert.Equal(0, scalarBoundary.BusAccessBatchCalls);
		Assert.Equal(32, plannedBoundary.BeforeInstructionCalls);
		Assert.Equal(32, plannedBoundary.AfterInstructionCalls);
		Assert.Equal(0, plannedBoundary.BusAccessBatchCalls);
		Assert.Equal(0, plannedBoundary.BusAccessBatchInstructions);
		var counters = planned.CapturePlannedInterpreterCounters();
		Assert.Equal(32, counters.FastInstructions);
		Assert.Equal(32, counters.BranchInstructions);
		Assert.Equal(0, counters.ScalarFallbackInstructions);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedShortSelfBranchBatchPreservesQueuedOpcodeAfterExternalWrite(int dispatchValue)
	{
		var scalarBus = new CycleCountingBus();
		var plannedBus = new CycleCountingBus();
		Write(scalarBus.Memory, 0x1000, Words(0x60FE)); // BRA.S self
		Write(plannedBus.Memory, 0x1000, Words(0x60FE));
		var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false);
		var planned = CreateCycleParityCpu(
			plannedBus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);
		scalar.ExecuteInstruction();
		planned.ExecuteInstruction();
		Write(scalarBus.Memory, 0x1000, Words(0x4E71)); // NOP, old BRA remains queued
		Write(plannedBus.Memory, 0x1000, Words(0x4E71));
		var scalarBoundary = new BusAccessBatchBoundary();
		var plannedBoundary = new BusAccessBatchBoundary();

		Assert.Equal(2, ((IM68kBatchCore)scalar).ExecuteInstructions(2, long.MaxValue, scalarBoundary));
		Assert.Equal(2, ((IM68kBatchCore)planned).ExecuteInstructions(2, long.MaxValue, plannedBoundary));

		AssertCycleParity(scalar, scalarBus, planned, plannedBus);
		Assert.Equal(
			((IM68000PrefetchDiagnostics)scalar).CapturePrefetchDiagnosticState(),
			((IM68000PrefetchDiagnostics)planned).CapturePrefetchDiagnosticState());
		Assert.Equal(0x4E71, planned.State.LastOpcode);
		Assert.Equal(0x1002u, planned.State.ProgramCounter);
		Assert.Equal(0, plannedBoundary.BusAccessBatchCalls);
		Assert.Equal(0, plannedBoundary.BusAccessBatchInstructions);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedFixedPlanBatchMatchesScalarQueueAndBusOrder(int dispatchValue)
	{
		var program = Words(
			0x7001, // MOVEQ #1,D0
			0x7202, // MOVEQ #2,D1
			0x7400, // MOVEQ #0,D2
			0xD081, // ADD.L D1,D0
			0x5482, // ADDQ.L #2,D2
			0x4E71, // NOP
			0x60F8); // BRA.S arithmetic loop
		var scalarBus = new CycleCountingBus();
		var plannedBus = new CycleCountingBus();
		Write(scalarBus.Memory, 0x1000, program);
		Write(plannedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false);
		var planned = CreateCycleParityCpu(
			plannedBus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);
		planned.PlannedInterpreterCountersEnabled = true;
		var scalarBoundary = new BusAccessBatchBoundary();
		var plannedBoundary = new BusAccessBatchBoundary();

		Assert.Equal(70, ((IM68kBatchCore)scalar).ExecuteInstructions(70, long.MaxValue, scalarBoundary));
		Assert.Equal(70, ((IM68kBatchCore)planned).ExecuteInstructions(70, long.MaxValue, plannedBoundary));

		AssertCycleParity(scalar, scalarBus, planned, plannedBus);
		Assert.Equal(
			((IM68000PrefetchDiagnostics)scalar).CapturePrefetchDiagnosticState(),
			((IM68000PrefetchDiagnostics)planned).CapturePrefetchDiagnosticState());
		Assert.Equal(70, scalarBoundary.BeforeInstructionCalls);
		Assert.Equal(70, scalarBoundary.AfterInstructionCalls);
		Assert.Equal(70, plannedBoundary.BeforeInstructionCalls);
		Assert.Equal(70, plannedBoundary.AfterInstructionCalls);
		Assert.Equal(0, plannedBoundary.BusAccessBatchCalls);
		Assert.Equal(0, plannedBoundary.BusAccessBatchInstructions);
		var counters = planned.CapturePlannedInterpreterCounters();
		Assert.Equal(70, counters.FastInstructions);
		Assert.Equal(0, counters.ScalarFallbackInstructions);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedFixedPlanBatchExecutesEveryAdmittedKindDirectly(int dispatchValue)
	{
		var opcodes = new ushort[]
		{
			0x7001, // MOVEQ #1,D0
			0x5240, // ADDQ.W #1,D0
			0x5280, // ADDQ.L #1,D0
			0x8081, // OR.L D1,D0
			0xB183, // EOR.L D0,D3
			0xC087, // AND.L D7,D0
			0xD080, // ADD.L D0,D0
			0x4E71, // NOP
			0x60EE  // BRA.S loop
		};
		var expectedKinds = new[]
		{
			M68kOpcodePlanKind.Moveq,
			M68kOpcodePlanKind.QuickRegister,
			M68kOpcodePlanKind.QuickLongDataRegister,
			M68kOpcodePlanKind.DataRegisterLongOrToRegister,
			M68kOpcodePlanKind.DataRegisterLongEorToDestination,
			M68kOpcodePlanKind.DataRegisterLongAndToRegister,
			M68kOpcodePlanKind.DataRegisterLongAddToRegister,
			M68kOpcodePlanKind.Nop,
			M68kOpcodePlanKind.ShortUnconditionalBranch
		};
		Assert.Equal(expectedKinds, opcodes.Select(opcode => M68kOpcodePlanTable.Kinds[opcode]));

		var program = Words(opcodes);
		var scalarBus = new CycleCountingBus();
		var plannedBus = new CycleCountingBus();
		Write(scalarBus.Memory, 0x1000, program);
		Write(plannedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false);
		var planned = CreateCycleParityCpu(
			plannedBus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);
		scalar.State.D[1] = planned.State.D[1] = 0x0101_0101;
		scalar.State.D[3] = planned.State.D[3] = 0xA5A5_5A5A;
		scalar.State.D[7] = planned.State.D[7] = 0x0FFF_FFFF;
		planned.PlannedInterpreterCountersEnabled = true;
		var scalarBoundary = new BusAccessBatchBoundary();
		var plannedBoundary = new BusAccessBatchBoundary();

		Assert.Equal(96, ((IM68kBatchCore)scalar).ExecuteInstructions(96, long.MaxValue, scalarBoundary));
		Assert.Equal(96, ((IM68kBatchCore)planned).ExecuteInstructions(96, long.MaxValue, plannedBoundary));

		AssertCycleParity(scalar, scalarBus, planned, plannedBus);
		Assert.Equal(
			((IM68000PrefetchDiagnostics)scalar).CapturePrefetchDiagnosticState(),
			((IM68000PrefetchDiagnostics)planned).CapturePrefetchDiagnosticState());
		Assert.Equal(0, plannedBoundary.BusAccessBatchCalls);
		Assert.Equal(0, plannedBoundary.BusAccessBatchInstructions);
		var counters = planned.CapturePlannedInterpreterCounters();
		Assert.Equal(96, counters.FastInstructions);
		Assert.Equal(0, counters.ScalarFallbackInstructions);
		Assert.True(counters.NopInstructions > 0);
		Assert.True(counters.MoveqInstructions > 0);
		Assert.True(counters.BranchInstructions > 0);
		Assert.True(counters.QuickRegisterInstructions > 0);
		Assert.True(counters.RegisterArithmeticInstructions > 0);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedFixedPlanBatchExitsToScalarAtUnsupportedOpcode(int dispatchValue)
	{
		// NBCD is the sentinel for "the plan table does not cover this opcode":
		// one word, register-direct, no memory access, and no BCD plan kind
		// exists. Guarded so that widening plan coverage to NBCD fails here
		// loudly instead of silently voiding the test.
		const ushort unplannedOpcode = 0x4800; // NBCD D0
		Assert.Equal(M68kOpcodePlanKind.Unsupported, M68kOpcodePlanTable.Kinds[unplannedOpcode]);
		var program = Words(
			0x7001, // MOVEQ #1,D0
			0x7202, // MOVEQ #2,D1
			0x7403, // MOVEQ #3,D2
			0x7604, // MOVEQ #4,D3
			unplannedOpcode,
			0x4E71); // NOP
		var scalarBus = new CycleCountingBus();
		var plannedBus = new CycleCountingBus();
		Write(scalarBus.Memory, 0x1000, program);
		Write(plannedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false);
		var planned = CreateCycleParityCpu(
			plannedBus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);
		planned.PlannedInterpreterCountersEnabled = true;
		var scalarBoundary = new BusAccessBatchBoundary();
		var plannedBoundary = new BusAccessBatchBoundary();

		Assert.Equal(5, ((IM68kBatchCore)scalar).ExecuteInstructions(5, long.MaxValue, scalarBoundary));
		Assert.Equal(5, ((IM68kBatchCore)planned).ExecuteInstructions(5, long.MaxValue, plannedBoundary));

		AssertCycleParity(scalar, scalarBus, planned, plannedBus);
		Assert.Equal(unplannedOpcode, planned.State.LastOpcode);
		Assert.Equal(0, plannedBoundary.BusAccessBatchInstructions);
		Assert.Equal(1, planned.CapturePlannedInterpreterCounters().ScalarFallbackInstructions);
	}
	[Theory]
	// Long forms of CLR/NEG/NOT retire in six cycles: four for the opcode plus
	// two internal. Every other currently supported long register form takes
	// eight, so this is the one genuinely new timing shape in the group.
	[InlineData((ushort)0x4280, 6)] // CLR.L D0
	[InlineData((ushort)0x4487, 6)] // NEG.L D7
	[InlineData((ushort)0x4682, 6)] // NOT.L D2
	// TST never writes back, so even the long form is a plain four-cycle form.
	[InlineData((ushort)0x4A80, 4)] // TST.L D0
	[InlineData((ushort)0x4A40, 4)] // TST.W D0
	[InlineData((ushort)0x4A00, 4)] // TST.B D0
	// Byte and word forms are four cycles across the whole group.
	[InlineData((ushort)0x4200, 4)] // CLR.B D0
	[InlineData((ushort)0x4240, 4)] // CLR.W D0
	[InlineData((ushort)0x4400, 4)] // NEG.B D0
	[InlineData((ushort)0x4441, 4)] // NEG.W D1
	[InlineData((ushort)0x4600, 4)] // NOT.B D0
	[InlineData((ushort)0x4643, 4)] // NOT.W D3
	public void DataRegisterUnaryRetiresInTheDocumentedCycleCount(ushort opcode, int expectedCycles)
	{
		foreach (var enableOpcodePlan in new[] { false, true })
		{
			foreach (var dispatch in new[] { M68kOpcodePlanDispatch.KindTable, M68kOpcodePlanDispatch.PackedPlan })
			{
				var bus = new CycleCountingBus();
				Write(bus.Memory, 0x1000, Words(opcode, 0x4E71));
				var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, dispatch);
				cpu.State.D[0] = 0x8123_4567;
				cpu.State.D[1] = 0x0000_8000;
				cpu.State.D[2] = 0xFFFF_FFFF;
				cpu.State.D[3] = 0x0000_0001;
				cpu.State.D[7] = 0x0000_0000;

				var cycles = cpu.ExecuteInstruction();

				Assert.Equal(expectedCycles, cycles);
				Assert.Equal(expectedCycles, cpu.State.Cycles);
				// One opcode word plus the sequential lookahead, both serial and
				// both placed before the internal cycles are charged.
				Assert.Equal(
					new[] { (Address: 0x1000u, Cycle: 0L), (Address: 0x1002u, Cycle: 2L) },
					bus.InstructionFetchCycles.Take(2).ToArray());
			}
		}
	}

	[Theory]
	[InlineData((ushort)0x4280)] // CLR.L D0
	[InlineData((ushort)0x4480)] // NEG.L D0
	[InlineData((ushort)0x4680)] // NOT.L D0
	[InlineData((ushort)0x4A80)] // TST.L D0
	[InlineData((ushort)0x4200)] // CLR.B D0
	[InlineData((ushort)0x4240)] // CLR.W D0
	public void DataRegisterUnaryKeepsBusPhaseParityWithTheScalarDecoder(ushort opcode)
	{
		// Three placements that stress prefetch accounting differently: the
		// instruction alone, the instruction as the second half of a queued
		// prefetch pair, and the instruction immediately before a taken branch.
		var programs = new[]
		{
			Words(opcode, 0x4E71, 0x4E71, 0x4E71),
			Words(0x7001, opcode, 0x4E71, 0x4E71),
			Words(0x7001, opcode, 0x60FC, 0x4E71)
		};

		foreach (var program in programs)
		{
			foreach (var dispatch in new[] { M68kOpcodePlanDispatch.KindTable, M68kOpcodePlanDispatch.PackedPlan })
			{
				var scalarBus = new CycleCountingBus();
				var plannedBus = new CycleCountingBus();
				Write(scalarBus.Memory, 0x1000, program);
				Write(plannedBus.Memory, 0x1000, program);
				var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false);
				var planned = CreateCycleParityCpu(plannedBus, enableOpcodePlan: true, dispatch);
				scalar.State.D[0] = 0x8123_4567;
				planned.State.D[0] = 0x8123_4567;

				ExecuteSequentially(scalar, 6);
				ExecuteSequentially(planned, 6);

				AssertCycleParity(scalar, scalarBus, planned, plannedBus);
			}
		}
	}

	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void DataRegisterUnaryLongFormRetiresSixCyclesInsideAnInstructionStream(int dispatchValue)
	{
		// CLR.L D0 sits between two four-cycle forms so the six-cycle retirement
		// has to be visible as a cycle delta rather than only in a total.
		var program = Words(
			0x7001, // MOVEQ #1,D0    4
			0x4280, // CLR.L D0       6
			0x4A80, // TST.L D0       4
			0x4680, // NOT.L D0       6
			0x4E71); // NOP           4
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, program);
		var cpu = CreateCycleParityCpu(bus, enableOpcodePlan: true, (M68kOpcodePlanDispatch)dispatchValue);

		var deltas = new int[5];
		for (var i = 0; i < deltas.Length; i++)
		{
			deltas[i] = cpu.ExecuteInstruction();
		}

		Assert.Equal(new[] { 4, 6, 4, 6, 4 }, deltas);
		Assert.Equal(24, cpu.State.Cycles);
		Assert.Equal(0xFFFF_FFFFu, cpu.State.D[0]);
	}

	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedFixedPlanBatchExecutesDataRegisterUnaryWithoutFallingBack(int dispatchValue)
	{
		// A stream that mixes an admitted kind (MOVEQ, which the cached run graph
		// can start on) with the register unary forms must retire every
		// instruction through a planned path and stay cycle-identical to the
		// scalar decoder. Nothing here may reach the scalar fallback.
		var program = Words(
			0x7001, // MOVEQ #1,D0
			0x4280, // CLR.L D0
			0x4680, // NOT.L D0
			0x4A80, // TST.L D0
			0x4240, // CLR.W D0
			0x4400, // NEG.B D0
			0x60F2); // BRA.S MOVEQ
		var scalarBus = new CycleCountingBus();
		var plannedBus = new CycleCountingBus();
		Write(scalarBus.Memory, 0x1000, program);
		Write(plannedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false);
		var planned = CreateCycleParityCpu(
			plannedBus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);
		planned.PlannedInterpreterCountersEnabled = true;
		planned.ResetPlannedInterpreterCounters();
		var scalarBoundary = new BusAccessBatchBoundary();
		var plannedBoundary = new BusAccessBatchBoundary();

		Assert.Equal(28, ((IM68kBatchCore)scalar).ExecuteInstructions(28, long.MaxValue, scalarBoundary));
		Assert.Equal(28, ((IM68kBatchCore)planned).ExecuteInstructions(28, long.MaxValue, plannedBoundary));

		AssertCycleParity(scalar, scalarBus, planned, plannedBus);
		var counters = planned.CapturePlannedInterpreterCounters();
		Assert.Equal(0, counters.ScalarFallbackInstructions);
		Assert.Equal(28, counters.FastInstructions);
	}

	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedFixedPlanBatchHonorsTargetCycleAndInstructionLimit(int dispatchValue)
	{
		var program = Words(
			0x7001, // MOVEQ #1,D0
			0x7202, // MOVEQ #2,D1
			0x7403, // MOVEQ #3,D2
			0x5280, // ADDQ.L #1,D0
			0x60FA); // BRA.S MOVEQ D2
		var scalarBus = new CycleCountingBus();
		var plannedBus = new CycleCountingBus();
		Write(scalarBus.Memory, 0x1000, program);
		Write(plannedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false);
		var planned = CreateCycleParityCpu(
			plannedBus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);
		var targetCycle = scalar.State.Cycles + 80;
		var scalarTargetBoundary = new BusAccessBatchBoundary();
		var plannedTargetBoundary = new BusAccessBatchBoundary();

		var scalarToTarget = ((IM68kBatchCore)scalar).ExecuteInstructions(100, targetCycle, scalarTargetBoundary);
		var plannedToTarget = ((IM68kBatchCore)planned).ExecuteInstructions(100, targetCycle, plannedTargetBoundary);

		Assert.Equal(scalarToTarget, plannedToTarget);
		AssertCycleParity(scalar, scalarBus, planned, plannedBus);
		Assert.True(planned.State.Cycles >= targetCycle);
		Assert.Equal(0, plannedTargetBoundary.BusAccessBatchInstructions);

		var scalarLimitBoundary = new BusAccessBatchBoundary();
		var plannedLimitBoundary = new BusAccessBatchBoundary();
		Assert.Equal(5, ((IM68kBatchCore)scalar).ExecuteInstructions(5, long.MaxValue, scalarLimitBoundary));
		Assert.Equal(5, ((IM68kBatchCore)planned).ExecuteInstructions(5, long.MaxValue, plannedLimitBoundary));
		AssertCycleParity(scalar, scalarBus, planned, plannedBus);
		Assert.Equal(
			((IM68000PrefetchDiagnostics)scalar).CapturePrefetchDiagnosticState(),
			((IM68000PrefetchDiagnostics)planned).CapturePrefetchDiagnosticState());
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedFixedPlanBatchCommitsStateBeforeAfterBatchBoundary(int dispatchValue)
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(
			0x7001, // MOVEQ #1,D0
			0x7202, // MOVEQ #2,D1
			0x7403, // MOVEQ #3,D2
			0x7604, // MOVEQ #4,D3
			0x4E71)); // NOP
		var cpu = CreateCycleParityCpu(
			bus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);
		var boundary = new BusAccessBatchBoundary();

		Assert.Equal(4, ((IM68kBatchCore)cpu).ExecuteInstructions(4, long.MaxValue, boundary));

		Assert.Equal(0, boundary.BusAccessBatchCalls);
		Assert.Equal(4, boundary.BeforeInstructionCalls);
		Assert.Equal(4, boundary.AfterInstructionCalls);
		Assert.Equal(0u, boundary.AfterBatchProgramCounter);
		Assert.Equal(0, boundary.AfterBatchCycles);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedFixedPlanBatchCommitsPartialStateWhenInstructionFetchThrows(int dispatchValue)
	{
		var scalarBus = new CycleCountingBus
		{
			ThrowingInstructionFetchAddress = 0x1008
		};
		var plannedBus = new CycleCountingBus
		{
			ThrowingInstructionFetchAddress = 0x1008
		};
		var program = Words(
			0x7001, // MOVEQ #1,D0
			0x7202, // MOVEQ #2,D1
			0x7403, // MOVEQ #3,D2
			0x7604, // MOVEQ #4,D3
			0x7805); // MOVEQ #5,D4
		Write(scalarBus.Memory, 0x1000, program);
		Write(plannedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false);
		var planned = CreateCycleParityCpu(
			plannedBus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);

		Assert.Throws<InvalidOperationException>(() =>
			((IM68kBatchCore)scalar).ExecuteInstructions(8, long.MaxValue, new BusAccessBatchBoundary()));
		Assert.Throws<InvalidOperationException>(() =>
			((IM68kBatchCore)planned).ExecuteInstructions(8, long.MaxValue, new BusAccessBatchBoundary()));

		AssertCycleParity(scalar, scalarBus, planned, plannedBus);
		Assert.Equal(
			((IM68000PrefetchDiagnostics)scalar).CapturePrefetchDiagnosticState(),
			((IM68000PrefetchDiagnostics)planned).CapturePrefetchDiagnosticState());
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedFixedPlanBatchCommitsBeforeScalarStopInstruction(int dispatchValue)
	{
		var program = Words(
			0x7001, // MOVEQ #1,D0
			0x7202, // MOVEQ #2,D1
			0x7403, // MOVEQ #3,D2
			0x7604, // MOVEQ #4,D3
			0x4E72, 0x2700); // STOP #$2700
		var scalarBus = new CycleCountingBus();
		var plannedBus = new CycleCountingBus();
		Write(scalarBus.Memory, 0x1000, program);
		Write(plannedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false);
		var planned = CreateCycleParityCpu(
			plannedBus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);

		Assert.Equal(5, ((IM68kBatchCore)scalar).ExecuteInstructions(5, long.MaxValue, new BusAccessBatchBoundary()));
		Assert.Equal(5, ((IM68kBatchCore)planned).ExecuteInstructions(5, long.MaxValue, new BusAccessBatchBoundary()));

		Assert.True(planned.State.Stopped);
		AssertCycleParity(scalar, scalarBus, planned, plannedBus);
		Assert.Equal(
			((IM68000PrefetchDiagnostics)scalar).CapturePrefetchDiagnosticState(),
			((IM68000PrefetchDiagnostics)planned).CapturePrefetchDiagnosticState());
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedFixedPlanBatchMatchesScalarWithDelayedRetirementPrefetch(int dispatchValue)
	{
		var program = Words(
			0x7001, // MOVEQ #1,D0
			0x7202, // MOVEQ #2,D1
			0xD081, // ADD.L D1,D0
			0x4E71, // NOP
			0x60F8); // BRA.S ADD
		var scalarBus = new CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1008,
			DelayedInstructionFetchOccurrence = 2,
			DelayedInstructionFetchCycles = 12
		};
		var plannedBus = new CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x1008,
			DelayedInstructionFetchOccurrence = 2,
			DelayedInstructionFetchCycles = 12
		};
		Write(scalarBus.Memory, 0x1000, program);
		Write(plannedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false);
		var planned = CreateCycleParityCpu(
			plannedBus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);
		var scalarBoundary = new BusAccessBatchBoundary();
		var plannedBoundary = new BusAccessBatchBoundary();

		Assert.Equal(80, ((IM68kBatchCore)scalar).ExecuteInstructions(80, long.MaxValue, scalarBoundary));
		Assert.Equal(80, ((IM68kBatchCore)planned).ExecuteInstructions(80, long.MaxValue, plannedBoundary));

		AssertCycleParity(scalar, scalarBus, planned, plannedBus);
		Assert.Equal(
			((IM68000PrefetchDiagnostics)scalar).CapturePrefetchDiagnosticState(),
			((IM68000PrefetchDiagnostics)planned).CapturePrefetchDiagnosticState());
		Assert.Contains(plannedBus.CpuBusPhases, phase =>
			phase.AccessKind == M68kBusAccessKind.CpuInstructionFetch &&
			phase.Address == 0x1008 &&
			phase.CompletedCycle - phase.RequestedCycle >= 14);
		Assert.Equal(0, plannedBoundary.BusAccessBatchInstructions);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedFixedPlanBatchRejectsOddTargetBranchPair(int dispatchValue)
	{
		var program = Words(
			0x7001, // MOVEQ #1,D0
			0x4E71, // NOP
			0x6001); // BRA.S to odd address
		var scalarBus = new CycleCountingBus();
		var plannedBus = new CycleCountingBus();
		Write(scalarBus.Memory, 0x000C, 0x00, 0x00, 0x40, 0x00);
		Write(plannedBus.Memory, 0x000C, 0x00, 0x00, 0x40, 0x00);
		Write(scalarBus.Memory, 0x1000, program);
		Write(plannedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false);
		var planned = CreateCycleParityCpu(
			plannedBus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue);
		var scalarBoundary = new BusAccessBatchBoundary();
		var plannedBoundary = new BusAccessBatchBoundary();

		Assert.Equal(3, ((IM68kBatchCore)scalar).ExecuteInstructions(3, long.MaxValue, scalarBoundary));
		Assert.Equal(3, ((IM68kBatchCore)planned).ExecuteInstructions(3, long.MaxValue, plannedBoundary));

		AssertCycleParity(scalar, scalarBus, planned, plannedBus);
		Assert.Equal(3, planned.State.LastExceptionVector);
		Assert.Equal(0, plannedBoundary.BusAccessBatchCalls);
		Assert.Equal(0, plannedBoundary.BusAccessBatchInstructions);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFixedPlanRunMatchesScalarAcrossLoopAndLimits(int dispatchValue)
	{
		var program = Words(
			0x7001, // MOVEQ #1,D0
			0x7202, // MOVEQ #2,D1
			0x7400, // MOVEQ #0,D2
			0xD081, // ADD.L D1,D0
			0x5482, // ADDQ.L #2,D2
			0x4E71, // NOP
			0x60F8); // BRA.S arithmetic loop
		var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
		var cachedBus = new CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			FixedPlanRunEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1100
		};
		Write(scalarBus.Memory, 0x1000, program);
		Write(cachedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, enableOpcodePlan: false, enableCpuBusPhaseTrace: false);
		var cached = CreateCycleParityCpu(
			cachedBus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var scalarBoundary = new BusAccessBatchBoundary();
		var cachedBoundary = new BusAccessBatchBoundary();

		Assert.Equal(73, ((IM68kBatchCore)scalar).ExecuteInstructions(73, long.MaxValue, scalarBoundary));
		Assert.Equal(73, ((IM68kBatchCore)cached).ExecuteInstructions(73, long.MaxValue, cachedBoundary));
		AssertCachedRunParity(scalar, cached);
		Assert.True(cachedBus.FixedPlanWindowRequests > 0);
		Assert.True(cachedBoundary.PureCpuBatchCalls > 0);
		Assert.Equal(cached.State.ProgramCounter, cachedBoundary.AfterBatchProgramCounter);
		Assert.Equal(cached.State.Cycles, cachedBoundary.AfterBatchCycles);
		Assert.Equal(cached.State.LastOpcode, cachedBoundary.AfterBatchLastOpcode);

		var target = scalar.State.Cycles + 83;
		var scalarToTarget = ((IM68kBatchCore)scalar).ExecuteInstructions(100, target, scalarBoundary);
		var cachedToTarget = ((IM68kBatchCore)cached).ExecuteInstructions(100, target, cachedBoundary);
		Assert.Equal(scalarToTarget, cachedToTarget);
		AssertCachedRunParity(scalar, cached);
		Assert.True(cached.State.Cycles >= target);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFixedPlanRunFollowsSafeForwardShortBranch(int dispatchValue)
	{
		var program = Words(
			0x7001, // MOVEQ #1,D0
			0x7202, // MOVEQ #2,D1
			0x6004, // BRA.S target
			0x76FF, // skipped
			0x4E71, // skipped
			0x7403, // target: MOVEQ #3,D2
			0x5480, // ADDQ.L #2,D0
			0x60FA); // BRA.S target
		var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
		var cachedBus = new CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			FixedPlanRunEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1100
		};
		Write(scalarBus.Memory, 0x1000, program);
		Write(cachedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
		var cached = CreateCycleParityCpu(
			cachedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var scalarBoundary = new BusAccessBatchBoundary();
		var cachedBoundary = new BusAccessBatchBoundary();

		Assert.Equal(41, ((IM68kBatchCore)scalar).ExecuteInstructions(41, long.MaxValue, scalarBoundary));
		Assert.Equal(41, ((IM68kBatchCore)cached).ExecuteInstructions(41, long.MaxValue, cachedBoundary));

		AssertCachedRunParity(scalar, cached);
		Assert.Equal(0u, cached.State.D[3]);
		Assert.True(cachedBoundary.PureCpuBatchCalls > 0);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFixedPlanRunPreservesPlannedCounters(int dispatchValue)
	{
		var bus = new CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			FixedPlanRunEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1100
		};
		Write(bus.Memory, 0x1000, Words(
			0x7001, // MOVEQ #1,D0
			0x5280, // ADDQ.L #1,D0
			0x8080, // OR.L D0,D0
			0x4E71, // NOP
			0x60F8)); // BRA.S ADDQ
		var cpu = CreateCycleParityCpu(
			bus,
			enableOpcodePlan: true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		cpu.PlannedInterpreterCountersEnabled = true;

		Assert.Equal(96, ((IM68kBatchCore)cpu).ExecuteInstructions(
			96,
			long.MaxValue,
			new BusAccessBatchBoundary()));

		var counters = cpu.CapturePlannedInterpreterCounters();
		Assert.Equal(96, counters.FastInstructions);
		Assert.Equal(0, counters.ScalarFallbackInstructions);
		Assert.True(counters.MoveqInstructions > 0);
		Assert.True(counters.QuickRegisterInstructions > 0);
		Assert.True(counters.RegisterArithmeticInstructions > 0);
		Assert.True(counters.NopInstructions > 0);
		Assert.True(counters.BranchInstructions > 0);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFixedPlanRunAcceleratedLoopMatchesEveryAdmittedRegisterKind(int dispatchValue)
	{
		var program = Words(
			0x7001, // MOVEQ #1,D0
			0x5240, // ADDQ.W #1,D0
			0x5280, // ADDQ.L #1,D0
			0x5288, // ADDQ.L #1,A0
			0x8081, // OR.L D1,D0
			0xB183, // EOR.L D0,D3
			0xC087, // AND.L D7,D0
			0xD080, // ADD.L D0,D0
			0x4E71, // NOP
			0x60EC); // BRA.S loop
		var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
		var cachedBus = new CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			FixedPlanRunEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1100
		};
		Write(scalarBus.Memory, 0x1000, program);
		Write(cachedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
		var cached = CreateCycleParityCpu(
			cachedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		scalar.State.D[1] = cached.State.D[1] = 0x0101_0101;
		scalar.State.D[3] = cached.State.D[3] = 0xA5A5_5A5A;
		scalar.State.D[7] = cached.State.D[7] = 0x0FFF_FFFF;
		scalar.State.A[0] = cached.State.A[0] = 0x2000;

		Assert.Equal(1003, ((IM68kBatchCore)scalar).ExecuteInstructions(
			1003,
			long.MaxValue,
			new BusAccessBatchBoundary()));
		Assert.Equal(1003, ((IM68kBatchCore)cached).ExecuteInstructions(
			1003,
			long.MaxValue,
			new BusAccessBatchBoundary()));

		AssertCachedRunParity(scalar, cached);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFixedPlanRunGuardsChangedOpcodeBeyondQueuedWords(int dispatchValue)
	{
		var program = Words(
			0x7001, // MOVEQ #1,D0
			0x7202, // MOVEQ #2,D1
			0x7403, // MOVEQ #3,D2
			0x7604, // MOVEQ #4,D3
			0x7805, // MOVEQ #5,D4
			0x7A06, // MOVEQ #6,D5 -- changed after cache construction
			0x60F4); // BRA.S D1
		var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
		var cachedBus = new CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			FixedPlanRunEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1100
		};
		Write(scalarBus.Memory, 0x1000, program);
		Write(cachedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
		var cached = CreateCycleParityCpu(
			cachedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var scalarBoundary = new BusAccessBatchBoundary();
		var cachedBoundary = new BusAccessBatchBoundary();

		// One prologue instruction plus the complete cached loop returns to $1002
		// with the cache key and queued IR/IRC unchanged.
		Assert.Equal(7, ((IM68kBatchCore)scalar).ExecuteInstructions(7, long.MaxValue, scalarBoundary));
		Assert.Equal(7, ((IM68kBatchCore)cached).ExecuteInstructions(7, long.MaxValue, cachedBoundary));
		AssertCachedRunParity(scalar, cached);
		Assert.True(cachedBoundary.PureCpuBatchCalls > 0);

		// Keep the window generation unchanged to exercise the per-entry opcode guard.
		scalarBus.WriteWordRaw(0x100A, 0x4285); // CLR.L D5, unsupported by fixed runs
		cachedBus.WriteWordRaw(0x100A, 0x4285);
		Assert.Equal(6, ((IM68kBatchCore)scalar).ExecuteInstructions(6, long.MaxValue, scalarBoundary));
		Assert.Equal(6, ((IM68kBatchCore)cached).ExecuteInstructions(6, long.MaxValue, cachedBoundary));

		AssertCachedRunParity(scalar, cached);
		Assert.Equal(0u, cached.State.D[5]);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFixedPlanRunPreservesStaleQueuedOpcodeAtModifiedLoopTarget(int dispatchValue)
	{
		var program = Words(
			0x7001, // prologue
			0x7202, // MOVEQ #2,D1 -- loop target changed while queued
			0x5480, // ADDQ.L #2,D0
			0x4E71, // NOP
			0x60F8); // BRA.S loop target
		var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
		var cachedBus = new CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			FixedPlanRunEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1100
		};
		Write(scalarBus.Memory, 0x1000, program);
		Write(cachedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
		var cached = CreateCycleParityCpu(
			cachedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var scalarBoundary = new BusAccessBatchBoundary();
		var cachedBoundary = new BusAccessBatchBoundary();

		// Prologue plus one loop leaves the original target opcode in IR.
		Assert.Equal(5, ((IM68kBatchCore)scalar).ExecuteInstructions(5, long.MaxValue, scalarBoundary));
		Assert.Equal(5, ((IM68kBatchCore)cached).ExecuteInstructions(5, long.MaxValue, cachedBoundary));
		AssertCachedRunParity(scalar, cached);
		scalarBus.WriteWordRaw(0x1002, 0x7207); // MOVEQ #7,D1, generation deliberately unchanged
		cachedBus.WriteWordRaw(0x1002, 0x7207);

		Assert.Equal(8, ((IM68kBatchCore)scalar).ExecuteInstructions(8, long.MaxValue, scalarBoundary));
		Assert.Equal(8, ((IM68kBatchCore)cached).ExecuteInstructions(8, long.MaxValue, cachedBoundary));

		AssertCachedRunParity(scalar, cached);
		Assert.Equal(7u, cached.State.D[1]);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFixedPlanRunRebuildsAfterWindowGenerationChange(int dispatchValue)
	{
		var program = Words(
			0x7001, // MOVEQ #1,D0
			0x7202, // MOVEQ #2,D1
			0x7403, // MOVEQ #3,D2
			0x7604, // MOVEQ #4,D3
			0x60F8); // BRA.S D1
		var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
		var cachedBus = new CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			FixedPlanRunEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1100
		};
		Write(scalarBus.Memory, 0x1000, program);
		Write(cachedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
		var cached = CreateCycleParityCpu(
			cachedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var scalarBoundary = new BusAccessBatchBoundary();
		var cachedBoundary = new BusAccessBatchBoundary();

		Assert.Equal(11, ((IM68kBatchCore)scalar).ExecuteInstructions(11, long.MaxValue, scalarBoundary));
		Assert.Equal(11, ((IM68kBatchCore)cached).ExecuteInstructions(11, long.MaxValue, cachedBoundary));
		AssertCachedRunParity(scalar, cached);
		var requestsBeforeInvalidation = cachedBus.FixedPlanWindowRequests;

		cachedBus.AdvanceFixedPlanWindowGeneration();
		Assert.Equal(17, ((IM68kBatchCore)scalar).ExecuteInstructions(17, long.MaxValue, scalarBoundary));
		Assert.Equal(17, ((IM68kBatchCore)cached).ExecuteInstructions(17, long.MaxValue, cachedBoundary));

		AssertCachedRunParity(scalar, cached);
		Assert.True(cachedBus.FixedPlanWindowRequests > requestsBeforeInvalidation);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFixedPlanRunDirectMappedCollisionReplacesAndRebuilds(int dispatchValue)
	{
		var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
		var cachedBus = new CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			FixedPlanRunEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1300
		};
		var loop = Words(0x7001, 0x5280, 0x4E71, 0x60FA);
		Write(scalarBus.Memory, 0x1000, loop);
		Write(scalarBus.Memory, 0x1200, loop);
		Write(cachedBus.Memory, 0x1000, loop);
		Write(cachedBus.Memory, 0x1200, loop);
		var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
		var cached = CreateCycleParityCpu(
			cachedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var scalarBoundary = new BusAccessBatchBoundary();
		var cachedBoundary = new BusAccessBatchBoundary();

		foreach (var programCounter in new uint[] { 0x1000, 0x1200, 0x1000 })
		{
			scalar.Reset(programCounter, 0x8000);
			cached.Reset(programCounter, 0x8000);
			Assert.Equal(19, ((IM68kBatchCore)scalar).ExecuteInstructions(
				19,
				long.MaxValue,
				scalarBoundary));
			Assert.Equal(19, ((IM68kBatchCore)cached).ExecuteInstructions(
				19,
				long.MaxValue,
				cachedBoundary));
			AssertCachedRunParity(scalar, cached);
		}

		Assert.True(cachedBoundary.PureCpuBatchCalls >= 3);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFixedPlanRunExitsBeforeUnsafeWindowFetch(int dispatchValue)
	{
		var program = Words(
			0x7001, // MOVEQ #1,D0
			0x7202, // MOVEQ #2,D1
			0x7403, // MOVEQ #3,D2
			0x7604, // MOVEQ #4,D3
			0x7805, // MOVEQ #5,D4
			0x7A06); // MOVEQ #6,D5, outside direct window
		var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
		var cachedBus = new CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			FixedPlanRunEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x100A
		};
		Write(scalarBus.Memory, 0x1000, program);
		Write(cachedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
		var cached = CreateCycleParityCpu(
			cachedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var scalarBoundary = new BusAccessBatchBoundary();
		var cachedBoundary = new BusAccessBatchBoundary();

		Assert.Equal(6, ((IM68kBatchCore)scalar).ExecuteInstructions(6, long.MaxValue, scalarBoundary));
		Assert.Equal(6, ((IM68kBatchCore)cached).ExecuteInstructions(6, long.MaxValue, cachedBoundary));

		AssertCachedRunParity(scalar, cached);
		Assert.Contains(cachedBus.InstructionFetchCycles, fetch => fetch.Address == 0x100A);
		Assert.Equal(0, cachedBoundary.PureCpuBatchCalls);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CpuBusPhaseTracingDisablesCachedFixedPlanRuns(int dispatchValue)
	{
		var program = Words(
			0x7001, // MOVEQ #1,D0
			0x7202, // MOVEQ #2,D1
			0x7403, // MOVEQ #3,D2
			0x7604, // MOVEQ #4,D3
			0x60F8); // BRA.S D1
		var scalarBus = new CycleCountingBus();
		var tracedBus = new CycleCountingBus
		{
			FixedPlanRunEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1100
		};
		Write(scalarBus.Memory, 0x1000, program);
		Write(tracedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, false);
		var traced = CreateCycleParityCpu(
			tracedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue);
		var scalarBoundary = new BusAccessBatchBoundary();
		var tracedBoundary = new BusAccessBatchBoundary();

		Assert.Equal(48, ((IM68kBatchCore)scalar).ExecuteInstructions(48, long.MaxValue, scalarBoundary));
		Assert.Equal(48, ((IM68kBatchCore)traced).ExecuteInstructions(48, long.MaxValue, tracedBoundary));

		AssertCycleParity(scalar, scalarBus, traced, tracedBus);
		Assert.Equal(0, tracedBoundary.PureCpuBatchCalls);
		Assert.Equal(0, tracedBus.FixedPlanWindowRequests);
		Assert.NotEmpty(tracedBus.CpuBusPhases);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void InstructionFrequencyTracingDisablesCachedFixedPlanRuns(int dispatchValue)
	{
		var bus = new CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			FixedPlanRunEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1100
		};
		Write(bus.Memory, 0x1000, Words(0x7001, 0x7202, 0x7403, 0x7604, 0x60F8));
		var cpu = CreateCycleParityCpu(
			bus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		((IM68kInstructionFrequencyProvider)cpu).InstructionFrequencyEnabled = true;
		var boundary = new BusAccessBatchBoundary();

		Assert.Equal(32, ((IM68kBatchCore)cpu).ExecuteInstructions(32, long.MaxValue, boundary));

		Assert.Equal(0, boundary.PureCpuBatchCalls);
		Assert.Equal(0, bus.FixedPlanWindowRequests);
		Assert.True(boundary.BeforeInstructionCalls > 0);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFixedPlanRunRejectsPendingPrefetchAdmission(int dispatchValue)
	{
		var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
		var cachedBus = new CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			FixedPlanRunEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1100
		};
		var program = Words(0x7001, 0x7202, 0x7403, 0x7604, 0x4E71);
		Write(scalarBus.Memory, 0x1000, program);
		Write(cachedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
		var cached = CreateCycleParityCpu(
			cachedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var scalarPipeline = (IM68000PipelineStateTransfer)scalar;
		var cachedPipeline = (IM68000PipelineStateTransfer)cached;
		var entry = scalarPipeline.ExportM68000PipelineState() with
		{
			PrefetchAddress = 0x1000,
			Word0 = 0x7001,
			Word1 = 0x7202,
			PrefetchCount = 2,
			HasPendingPrefetch = true,
			PendingPrefetchAddress = 0x1004,
			PendingPrefetchEarliestCycle = 8,
			PendingPrefetchAddressPhaseIssued = false
		};
		scalarPipeline.ImportM68000PipelineState(in entry);
		cachedPipeline.ImportM68000PipelineState(in entry);
		var scalarBoundary = new BusAccessBatchBoundary();
		var cachedBoundary = new BusAccessBatchBoundary();

		Assert.Equal(1, ((IM68kBatchCore)scalar).ExecuteInstructions(1, long.MaxValue, scalarBoundary));
		Assert.Equal(1, ((IM68kBatchCore)cached).ExecuteInstructions(1, long.MaxValue, cachedBoundary));

		AssertCachedRunParity(scalar, cached);
		Assert.Equal(0, cachedBoundary.PureCpuBatchCalls);
		Assert.Equal(0, cachedBus.FixedPlanWindowRequests);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFixedPlanRunCommitsPrefixBeforeUnsafeFetchThrows(int dispatchValue)
	{
		var scalarBus = new CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			ThrowingInstructionFetchAddress = 0x100A
		};
		var cachedBus = new CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			ThrowingInstructionFetchAddress = 0x100A,
			FixedPlanRunEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x100A
		};
		var program = Words(0x7001, 0x7202, 0x7403, 0x7604, 0x7805, 0x7A06);
		Write(scalarBus.Memory, 0x1000, program);
		Write(cachedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
		var cached = CreateCycleParityCpu(
			cachedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var scalarBoundary = new BusAccessBatchBoundary();
		var cachedBoundary = new BusAccessBatchBoundary();

		Assert.Throws<InvalidOperationException>(() =>
			((IM68kBatchCore)scalar).ExecuteInstructions(8, long.MaxValue, scalarBoundary));
		Assert.Throws<InvalidOperationException>(() =>
			((IM68kBatchCore)cached).ExecuteInstructions(8, long.MaxValue, cachedBoundary));

		AssertCachedRunParity(scalar, cached);
		Assert.Equal(0, cachedBoundary.PureCpuBatchCalls);
		Assert.Equal(0x1006u, cached.State.LastInstructionProgramCounter);
		Assert.Equal(0x7604, cached.State.LastOpcode);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFixedPlanRunStopsBeforeOddShortBranchTarget(int dispatchValue)
	{
		var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
		var cachedBus = new CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			FixedPlanRunEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1100
		};
		Write(scalarBus.Memory, 0x000C, 0x00, 0x00, 0x40, 0x00);
		Write(cachedBus.Memory, 0x000C, 0x00, 0x00, 0x40, 0x00);
		var program = Words(0x7001, 0x7202, 0x7403, 0x6001);
		Write(scalarBus.Memory, 0x1000, program);
		Write(cachedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
		var cached = CreateCycleParityCpu(
			cachedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);

		Assert.Equal(4, ((IM68kBatchCore)scalar).ExecuteInstructions(
			4,
			long.MaxValue,
			new BusAccessBatchBoundary()));
		Assert.Equal(4, ((IM68kBatchCore)cached).ExecuteInstructions(
			4,
			long.MaxValue,
			new BusAccessBatchBoundary()));

		AssertCachedRunParity(scalar, cached);
		Assert.Equal(3, cached.State.LastExceptionVector);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedShortSelfBranchMatchesScalarAcrossInstructionAndCycleLimits(int dispatchValue)
	{
		var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
		var cachedBus = new CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			FixedPlanRunEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1100
		};
		var program = Words(0x60FE, 0x4E71, 0x4E71);
		Write(scalarBus.Memory, 0x1000, program);
		Write(cachedBus.Memory, 0x1000, program);
		var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
		var cached = CreateCycleParityCpu(
			cachedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		var scalarBoundary = new BusAccessBatchBoundary();
		var cachedBoundary = new BusAccessBatchBoundary();

		Assert.Equal(37, ((IM68kBatchCore)scalar).ExecuteInstructions(37, long.MaxValue, scalarBoundary));
		Assert.Equal(37, ((IM68kBatchCore)cached).ExecuteInstructions(37, long.MaxValue, cachedBoundary));
		AssertCachedRunParity(scalar, cached);
		Assert.True(cachedBoundary.PureCpuBatchCalls > 0);

		var targetCycle = scalar.State.Cycles + 45;
		var scalarCount = ((IM68kBatchCore)scalar).ExecuteInstructions(100, targetCycle, scalarBoundary);
		var cachedCount = ((IM68kBatchCore)cached).ExecuteInstructions(100, targetCycle, cachedBoundary);
		Assert.Equal(scalarCount, cachedCount);
		AssertCachedRunParity(scalar, cached);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFixedPlanGraphMatchesAllShortConditionalBranchConditions(int dispatchValue)
	{
		for (var condition = 2; condition <= 15; condition++)
		{
			foreach (var expectedTaken in new[] { false, true })
			{
				var conditionFlags = Enumerable.Range(0, 16)
					.Select(value => (ushort)value)
					.First(flags => M68kIntegerSemantics.EvaluateCondition(
						flags,
						condition) == expectedTaken);
				var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
				var cachedBus = new CycleCountingBus
				{
					ZeroWaitInstructionFetch = true,
					FixedPlanRunEnabled = true,
					FixedPlanWindowStart = 0x1000,
					FixedPlanWindowEndExclusive = 0x1100
				};
				var program = Words(
					(ushort)(0x6004 | (condition << 8)), // Bcc.S $1006
					0x7001, // fallthrough: MOVEQ #1,D0
					0x6002, // BRA.S join
					0x7002, // taken: MOVEQ #2,D0
					0x60F6); // join: BRA.S $1000
				Write(scalarBus.Memory, 0x1000, program);
				Write(cachedBus.Memory, 0x1000, program);
				var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
				var cached = CreateCycleParityCpu(
					cachedBus,
					true,
					(M68kOpcodePlanDispatch)dispatchValue,
					enableCpuBusPhaseTrace: false);
			scalar.State.StatusRegister = cached.State.StatusRegister = (ushort)(
				M68kCpuState.Supervisor | conditionFlags);
				var scalarBoundary = new BusAccessBatchBoundary();
				var cachedBoundary = new BusAccessBatchBoundary();

				Assert.Equal(17, ((IM68kBatchCore)scalar).ExecuteInstructions(
					17,
					long.MaxValue,
					scalarBoundary));
				Assert.Equal(17, ((IM68kBatchCore)cached).ExecuteInstructions(
					17,
					long.MaxValue,
					cachedBoundary));

				AssertCachedRunParity(scalar, cached);
				Assert.True(cachedBoundary.PureCpuBatchCalls > 0);
			}
		}
	}
	[Theory]
	[InlineData((int)M68kOpcodePlanDispatch.KindTable, 0x2010)]
	[InlineData((int)M68kOpcodePlanDispatch.KindTable, 0x2018)]
	[InlineData((int)M68kOpcodePlanDispatch.PackedPlan, 0x2010)]
	[InlineData((int)M68kOpcodePlanDispatch.PackedPlan, 0x2018)]
	public void CachedFastMemoryMoveLongSamplesIplAfterTheFirstWord(int dispatch, ushort opcode)
	{
		var bus = new M68000CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			FastInstructionFetchBusTail = true,
			ZeroWaitDataWordAccess = true,
			FixedPlanRunEnabled = true,
			FastMemoryEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1100
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x7201, opcode, 0x60FA));
		Write(bus.Memory, 0x2000, Words(0x8123, 0x4567));
		using var cpu = CreateCycleParityCpu(bus, true, (M68kOpcodePlanDispatch)dispatch, enableCpuBusPhaseTrace: false);
		cpu.State.A[0] = 0x2000;
		cpu.ExecuteInstruction();
		var entryCycle = cpu.State.Cycles;
		var boundary = new BusAccessBatchBoundary();

		Assert.Equal(2, ((IM68kBatchCore)cpu).ExecuteInstructions(2, long.MaxValue, boundary));

		Assert.True(boundary.BusAccessBatchCalls > 0);
		Assert.Equal((0x2000u, false), Assert.Single(bus.FastLongAccesses));
		Assert.Equal(0x8123_4567u, cpu.State.D[0]);
		Assert.Equal(0x1008u, cpu.State.ProgramCounter);
		// MOVEQ uses four clocks, followed by the two-clock first data strobe.
		Assert.Equal(entryCycle + 4 + bus.M68000BusCycleStartDelay,
			((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(entryCycle + 16, cpu.State.Cycles);
	}

	[Theory]
	[InlineData((int)M68kOpcodePlanDispatch.KindTable)]
	[InlineData((int)M68kOpcodePlanDispatch.PackedPlan)]
	public void CachedAbsoluteLongMoveSamplesIplAfterTheLowWordWrite(int dispatch)
	{
		var bus = new M68000CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			FastInstructionFetchBusTail = true,
			ZeroWaitDataWordAccess = true,
			FixedPlanRunEnabled = true,
			FastMemoryEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1100
		};
		var scalarBus = new M68000CycleCountingBus
		{
			ZeroWaitInstructionFetch = true,
			FastInstructionFetchBusTail = true,
			ZeroWaitDataWordAccess = true
		};
		var program = Words(0x6002, 0x4E71, 0x7001, 0x23C0, 0, 0x3000, 0x60F6);
		Write(bus.Memory, 0x1000, program);
		Write(scalarBus.Memory, 0x1000, program);
		using var cpu = CreateCycleParityCpu(bus, true, (M68kOpcodePlanDispatch)dispatch, enableCpuBusPhaseTrace: false);
		using var scalar = CreateCycleParityCpu(scalarBus, false);
		ExecuteSequentially(scalar, 3);
		cpu.ExecuteInstruction();
		var boundary = new BusAccessBatchBoundary();

		Assert.Equal(2, ((IM68kBatchCore)cpu).ExecuteInstructions(2, long.MaxValue, boundary));

		Assert.True(boundary.BusAccessBatchCalls > 0);
		Assert.Equal((0x3000u, true), Assert.Single(bus.FastLongAccesses));
		Assert.Equal(1u, ReadLong(bus.Memory, 0x3000));
		var highWrite = Assert.Single(scalarBus.CpuBusPhases, phase => phase.IsWrite && phase.Address == 0x3000);
		var lowWrite = Assert.Single(scalarBus.CpuBusPhases, phase => phase.IsWrite && phase.Address == 0x3002);
		var recognition = (IM68000InterruptRecognition)cpu;
		Assert.Equal(4, lowWrite.CompletedCycle - highWrite.CompletedCycle);
		Assert.Equal(lowWrite.CompletedCycle, recognition.LastInterruptSampleCycle);
		Assert.True(recognition.HasRecognizedInterrupt(3, highWrite.CompletedCycle, 0));
		Assert.Equal(scalar.State.Cycles, cpu.State.Cycles);
	}

	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFastMemoryRunReadsAddressIndirectWithoutUpdatingAddressRegister(int dispatchValue)
	{
		var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
		var cachedBus = CreateFastMemoryRunBus();
		var program = Words(0x2010, 0xD280, 0x60FA); // MOVE.L (A0),D0; ADD.L D0,D1; BRA.S loop
		Write(scalarBus.Memory, 0x1000, program);
		Write(cachedBus.Memory, 0x1000, program);
		WriteLongRaw(scalarBus.Memory, 0x2000, 0x1234_5678);
		WriteLongRaw(cachedBus.Memory, 0x2000, 0x1234_5678);
		var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
		var cached = CreateCycleParityCpu(
			cachedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		scalar.State.A[0] = cached.State.A[0] = 0x2000;
		var boundary = new BusAccessBatchBoundary();

		Assert.Equal(12, ((IM68kBatchCore)scalar).ExecuteInstructions(12, long.MaxValue, new BusAccessBatchBoundary()));
		Assert.Equal(12, ((IM68kBatchCore)cached).ExecuteInstructions(12, long.MaxValue, boundary));

		AssertCachedRunParity(scalar, cached);
		Assert.Equal(0x2000u, cached.State.A[0]);
		Assert.True(boundary.BusAccessBatchCalls > 0);
		Assert.NotEmpty(cachedBus.FastLongAccesses);
		Assert.All(cachedBus.FastLongAccesses, access => Assert.Equal((0x2000u, false), access));
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFastMemoryRunMatchesScalarThroughDbraExpiry(int dispatchValue)
	{
		var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
		var cachedBus = CreateFastMemoryRunBus();
		var program = Words(
			0x2018,             // MOVE.L (A0)+,D0
			0xD081,             // ADD.L D1,D0
			0x23C0, 0x0000, 0x3000, // MOVE.L D0,$3000.L
			0x51CA, 0xFFF4);    // DBRA D2,$1000
		Write(scalarBus.Memory, 0x1000, program);
		Write(cachedBus.Memory, 0x1000, program);
		for (var i = 0; i < 3; i++)
		{
			var value = unchecked(0x1020_3040u + (uint)i);
			WriteLongRaw(scalarBus.Memory, 0x2000u + ((uint)i * 4), value);
			WriteLongRaw(cachedBus.Memory, 0x2000u + ((uint)i * 4), value);
		}
		var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
		var cached = CreateCycleParityCpu(
			cachedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		scalar.State.A[0] = cached.State.A[0] = 0x2000;
		scalar.State.D[1] = cached.State.D[1] = 0x0101_0101;
		scalar.State.D[2] = cached.State.D[2] = 2;
		var scalarBoundary = new BusAccessBatchBoundary();
		var cachedBoundary = new BusAccessBatchBoundary();

		Assert.Equal(12, ((IM68kBatchCore)scalar).ExecuteInstructions(12, long.MaxValue, scalarBoundary));
		Assert.Equal(12, ((IM68kBatchCore)cached).ExecuteInstructions(12, long.MaxValue, cachedBoundary));

		AssertCachedRunParity(scalar, cached);
		Assert.Equal(ReadLongRaw(scalarBus.Memory, 0x3000), ReadLongRaw(cachedBus.Memory, 0x3000));
		Assert.True(cachedBus.FastLongReadCalls > 0);
		Assert.True(cachedBus.FastLongWriteCalls > 0);
		Assert.True(cachedBoundary.BusAccessBatchCalls > 0);
		Assert.Equal(
			new[]
			{
				(0x3000u, true),
				(0x2004u, false), (0x3000u, true),
				(0x2008u, false), (0x3000u, true)
			},
			cachedBus.FastLongAccesses);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFastMemoryGraphAdmitsDifferentLoopShapes(int dispatchValue)
	{
		var cases = new[]
		{
			(Program: Words(0x2018, 0x51CA, 0xFFFC), Instructions: 6, Counter: 2u),
			(Program: Words(0x2018, 0x5382, 0x66FA), Instructions: 6, Counter: 2u),
			(Program: Words(
				0xD081,
				0x2018,
				0x23C0, 0x0000, 0x3000,
				0x51CA, 0xFFF4), Instructions: 12, Counter: 2u)
		};

		foreach (var testCase in cases)
		{
			var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
			var cachedBus = CreateFastMemoryRunBus();
			Write(scalarBus.Memory, 0x1000, testCase.Program);
			Write(cachedBus.Memory, 0x1000, testCase.Program);
			for (var index = 0; index < 4; index++)
			{
				var value = 0x1020_3040u + (uint)index;
				WriteLongRaw(scalarBus.Memory, 0x2000u + ((uint)index * 4), value);
				WriteLongRaw(cachedBus.Memory, 0x2000u + ((uint)index * 4), value);
			}

			var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
			var cached = CreateCycleParityCpu(
				cachedBus,
				true,
				(M68kOpcodePlanDispatch)dispatchValue,
				enableCpuBusPhaseTrace: false);
			scalar.State.A[0] = cached.State.A[0] = 0x2000;
			scalar.State.D[1] = cached.State.D[1] = 0x0101_0101;
			scalar.State.D[2] = cached.State.D[2] = testCase.Counter;
			var scalarBoundary = new BusAccessBatchBoundary();
			var cachedBoundary = new BusAccessBatchBoundary();

			Assert.Equal(testCase.Instructions, ((IM68kBatchCore)scalar).ExecuteInstructions(
				testCase.Instructions,
				long.MaxValue,
				scalarBoundary));
			Assert.Equal(testCase.Instructions, ((IM68kBatchCore)cached).ExecuteInstructions(
				testCase.Instructions,
				long.MaxValue,
				cachedBoundary));

			AssertCachedRunParity(scalar, cached);
			Assert.True(cachedBus.FastLongReadCalls > 0);
			Assert.True(cachedBoundary.BusAccessBatchCalls > 0);
			Assert.True(scalarBus.Memory.AsSpan(0x3000, 4).SequenceEqual(
				cachedBus.Memory.AsSpan(0x3000, 4)));
		}
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFastMemoryRunRestoresStoreEntryWhenFastWriteIsRejected(int dispatchValue)
	{
		var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
		var cachedBus = CreateFastMemoryRunBus();
		cachedBus.RejectedFastWriteAddress = 0x3000;
		var program = Words(
			0x2018,
			0xD081,
			0x23C0, 0x0000, 0x3000,
			0x51CA, 0xFFF4);
		Write(scalarBus.Memory, 0x1000, program);
		Write(cachedBus.Memory, 0x1000, program);
		WriteLongRaw(scalarBus.Memory, 0x2000, 0x7FFF_FFFF);
		WriteLongRaw(cachedBus.Memory, 0x2000, 0x7FFF_FFFF);
		var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
		var cached = CreateCycleParityCpu(
			cachedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		scalar.State.A[0] = cached.State.A[0] = 0x2000;
		scalar.State.D[1] = cached.State.D[1] = 1;
		scalar.State.D[2] = cached.State.D[2] = 1;

		Assert.Equal(8, ((IM68kBatchCore)scalar).ExecuteInstructions(8, long.MaxValue, new BusAccessBatchBoundary()));
		Assert.Equal(8, ((IM68kBatchCore)cached).ExecuteInstructions(8, long.MaxValue, new BusAccessBatchBoundary()));

		AssertCachedRunParity(scalar, cached);
		Assert.Equal(ReadLongRaw(scalarBus.Memory, 0x3000), ReadLongRaw(cachedBus.Memory, 0x3000));
		Assert.True(cachedBus.FastLongWriteCalls > 0);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFastMemoryRunFallsBackForRejectedAndOddReads(int dispatchValue)
	{
		foreach (var (sourceAddress, rejectedAddress) in new[]
		{
			(0x2000u, (uint?)0x2000u),
			(0x2001u, (uint?)null)
		})
		{
			var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
			var cachedBus = CreateFastMemoryRunBus();
			Write(scalarBus.Memory, 0x000C, 0x00, 0x00, 0x40, 0x00);
			Write(cachedBus.Memory, 0x000C, 0x00, 0x00, 0x40, 0x00);
			var program = Words(
				0x2018,
				0xD081,
				0x23C0, 0x0000, 0x3000,
				0x51CA, 0xFFF4);
			Write(scalarBus.Memory, 0x1000, program);
			Write(cachedBus.Memory, 0x1000, program);
			WriteLongRaw(scalarBus.Memory, 0x2000, 0x0102_0304);
			WriteLongRaw(cachedBus.Memory, 0x2000, 0x0102_0304);
			var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
			var cached = CreateCycleParityCpu(
				cachedBus,
				true,
				(M68kOpcodePlanDispatch)dispatchValue,
				enableCpuBusPhaseTrace: false);
			scalar.State.A[0] = cached.State.A[0] = 0x2000;
			scalar.State.D[2] = cached.State.D[2] = 1;

			// The reset queue contains one word, so execute the first iteration
			// scalarly and return with the two-word loop-entry queue populated.
			Assert.Equal(4, ((IM68kBatchCore)scalar).ExecuteInstructions(4, long.MaxValue, new BusAccessBatchBoundary()));
			Assert.Equal(4, ((IM68kBatchCore)cached).ExecuteInstructions(4, long.MaxValue, new BusAccessBatchBoundary()));
			AssertCachedRunParity(scalar, cached);
			scalar.State.A[0] = cached.State.A[0] = sourceAddress;
			cachedBus.RejectedFastReadAddress = rejectedAddress;

			Assert.Equal(2, ((IM68kBatchCore)scalar).ExecuteInstructions(2, long.MaxValue, new BusAccessBatchBoundary()));
			Assert.Equal(2, ((IM68kBatchCore)cached).ExecuteInstructions(2, long.MaxValue, new BusAccessBatchBoundary()));

			AssertCachedRunParity(scalar, cached);
			if ((sourceAddress & 1) != 0)
			{
				Assert.Equal(3, cached.State.LastExceptionVector);
			}
			else
			{
				Assert.True(cachedBus.FastLongReadCalls > 0);
			}
		}
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void CachedFastMemoryRunRevalidatesExtensionsAndSelfModifiedCode(int dispatchValue)
	{
		var scalarBus = new CycleCountingBus { ZeroWaitInstructionFetch = true };
		var cachedBus = CreateFastMemoryRunBus();
		var program = Words(
			0x2018,
			0xD081,
			0x23C0, 0x0000, 0x3000,
			0x51CA, 0xFFF4);
		Write(scalarBus.Memory, 0x1000, program);
		Write(cachedBus.Memory, 0x1000, program);
		WriteLongRaw(scalarBus.Memory, 0x2000, 0x1111_1111);
		WriteLongRaw(cachedBus.Memory, 0x2000, 0x1111_1111);
		WriteLongRaw(scalarBus.Memory, 0x2004, 0x4E71_4E71);
		WriteLongRaw(cachedBus.Memory, 0x2004, 0x4E71_4E71);
		var scalar = CreateCycleParityCpu(scalarBus, false, enableCpuBusPhaseTrace: false);
		var cached = CreateCycleParityCpu(
			cachedBus,
			true,
			(M68kOpcodePlanDispatch)dispatchValue,
			enableCpuBusPhaseTrace: false);
		scalar.State.A[0] = cached.State.A[0] = 0x2000;
		scalar.State.D[2] = cached.State.D[2] = 2;

		Assert.Equal(4, ((IM68kBatchCore)scalar).ExecuteInstructions(4, long.MaxValue, new BusAccessBatchBoundary()));
		Assert.Equal(4, ((IM68kBatchCore)cached).ExecuteInstructions(4, long.MaxValue, new BusAccessBatchBoundary()));
		AssertCachedRunParity(scalar, cached);

		// Change an unqueued extension word without changing the window generation.
		scalarBus.WriteWordRaw(0x1008, 0x1000);
		cachedBus.WriteWordRaw(0x1008, 0x1000);
		Assert.Equal(4, ((IM68kBatchCore)scalar).ExecuteInstructions(4, long.MaxValue, new BusAccessBatchBoundary()));
		Assert.Equal(4, ((IM68kBatchCore)cached).ExecuteInstructions(4, long.MaxValue, new BusAccessBatchBoundary()));
		AssertCachedRunParity(scalar, cached);
		Assert.True(cachedBus.Memory.AsSpan(0x1000, 4).SequenceEqual(scalarBus.Memory.AsSpan(0x1000, 4)));
		Assert.Equal(0x4E71, ReadWord(cachedBus.Memory, 0x1000));
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedMoveLongDataToAbsoluteLongMatchesScalar(int dispatchValue)
	{
		var dispatch = (M68kOpcodePlanDispatch)dispatchValue;
		var program = Words(0x23C0, 0x0000, 0x3000); // MOVE.L D0,$3000.L
		var scalar = CreateParityCpu(program, enableOpcodePlan: false);
		var planned = CreateParityCpu(program, enableOpcodePlan: true, dispatch);
		SetupMoveFastShapeParityState(scalar.Cpu.State, scalar.Bus);
		SetupMoveFastShapeParityState(planned.Cpu.State, planned.Bus);
		scalar.Cpu.ExecuteInstruction();
		planned.Cpu.ExecuteInstruction();
		AssertParity(scalar, planned);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedQuickLongDataRegisterMatchesScalar(int dispatchValue)
	{
		var dispatch = (M68kOpcodePlanDispatch)dispatchValue;
		var opcodes = new ushort[] { 0x5080, 0x5482, 0x5183, 0x5F84 };
		foreach (var opcode in opcodes)
		{
			var scalar = CreateParityCpu(Words(opcode), enableOpcodePlan: false);
			var planned = CreateParityCpu(Words(opcode), enableOpcodePlan: true, dispatch);
			scalar.Cpu.State.D[opcode & 7] = 0x7FFF_FFFE;
			planned.Cpu.State.D[opcode & 7] = 0x7FFF_FFFE;
			scalar.Cpu.State.StatusRegister = M68kCpuState.Supervisor | M68kCpuState.Extend | M68kCpuState.Carry;
			planned.Cpu.State.StatusRegister = scalar.Cpu.State.StatusRegister;
			scalar.Cpu.ExecuteInstruction();
			planned.Cpu.ExecuteInstruction();
			AssertParity(scalar, planned);
		}
	}
	[Theory]
	[InlineData(0x41C0)] // LEA D0,A0
	[InlineData(0x4848)] // PEA A0
	[InlineData(0x4E80)] // JSR D0
	[InlineData(0x4EC0)] // JMP D0
	public void InvalidControlEffectiveAddressRaisesIllegalInstructionException(ushort opcode)
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, Words(opcode));
		bus.WriteLong(0x0010, 0x4000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);

		cpu.ExecuteInstruction();

		Assert.Equal(4, cpu.State.LastExceptionVector);
		Assert.Equal(0x4000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(0x1000u, ReadBigEndianUInt32(bus.Memory, 0x2FFC, "stacked program counter"));
	}
	[Fact]
	public void PlannedInterpreterMatchesScalarForBranchBtstAndImmediateLoop()
	{
		var program = Words(
			0x322E, 0x0002, // MOVE.W 2(A6),D1
			0x0201, 0x00FF, // ANDI.B #$FF,D1
			0x6702, // BEQ.S skip
			0x5380, // SUBQ.L #1,D0
			0x0814, 0x000E, // BTST #14,(A4)
			0x66F2, // BNE.S start
			0x4E71); // NOP
		var scalar = CreateParityCpu(program, enableOpcodePlan: false);
		var planned = CreateParityCpu(program, enableOpcodePlan: true);
		SetupBranchParityState(scalar.Cpu.State, scalar.Bus);
		SetupBranchParityState(planned.Cpu.State, planned.Bus);
		planned.Cpu.PlannedInterpreterCountersEnabled = true;
		ExecuteBoth(scalar.Cpu, planned.Cpu, 48);
		AssertParity(scalar, planned);
		var counters = planned.Cpu.CapturePlannedInterpreterCounters();
		Assert.True(counters.BranchInstructions > 0);
		Assert.True(counters.ImmediateInstructions > 0);
		Assert.True(counters.ImmediateBtstInstructions > 0);
		Assert.True(counters.QuickRegisterInstructions > 0);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedDispatchVariantMatchesScalarForDbraD0Loop(int dispatchValue)
	{
		var dispatch = (M68kOpcodePlanDispatch)dispatchValue;
		var program = Words(
			0x51C8, 0xFFFE, // DBRA D0,loop
			0x4E71); // NOP
		var scalar = CreateParityCpu(program, enableOpcodePlan: false);
		var planned = CreateParityCpu(program, enableOpcodePlan: true, dispatch);
		scalar.Cpu.State.D[0] = 3;
		planned.Cpu.State.D[0] = 3;
		ExecuteBoth(scalar.Cpu, planned.Cpu, 5);
		AssertParity(scalar, planned);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedDispatchVariantMatchesScalarForBranchBtstAndImmediateLoop(int dispatchValue)
	{
		var dispatch = (M68kOpcodePlanDispatch)dispatchValue;
		var program = Words(
			0x322E, 0x0002, // MOVE.W 2(A6),D1
			0x0201, 0x00FF, // ANDI.B #$FF,D1
			0x6702, // BEQ.S skip
			0x5380, // SUBQ.L #1,D0
			0x0814, 0x000E, // BTST #14,(A4)
			0x66F2, // BNE.S start
			0x4E71); // NOP
		var scalar = CreateParityCpu(program, enableOpcodePlan: false);
		var planned = CreateParityCpu(program, enableOpcodePlan: true, dispatch);
		SetupBranchParityState(scalar.Cpu.State, scalar.Bus);
		SetupBranchParityState(planned.Cpu.State, planned.Bus);
		planned.Cpu.PlannedInterpreterCountersEnabled = true;
		ExecuteBoth(scalar.Cpu, planned.Cpu, 48);
		AssertParity(scalar, planned);
		Assert.True(planned.Cpu.CapturePlannedInterpreterCounters().FastInstructions > 0);
	}
	[Fact]
	public void PlannedInterpreterUsesFetchedOpcodeNotProgramCounterCache()
	{
		var scalar = CreateParityCpu(Words(0x4E71), enableOpcodePlan: false);
		var planned = CreateParityCpu(Words(0x4E71), enableOpcodePlan: true);
		scalar.Cpu.ExecuteInstruction();
		planned.Cpu.ExecuteInstruction();
		Write(scalar.Bus.Memory, 0x1000, 0x70, 0x05); // MOVEQ #5,D0
		Write(planned.Bus.Memory, 0x1000, 0x70, 0x05);
		scalar.Cpu.State.ProgramCounter = 0x1000;
		planned.Cpu.State.ProgramCounter = 0x1000;
		scalar.Cpu.ExecuteInstruction();
		planned.Cpu.ExecuteInstruction();
		AssertParity(scalar, planned);
		Assert.Equal(5u, planned.Cpu.State.D[0]);
	}
	[Fact]
	public void WaitBlitPollingLoopUsesDocumentedCpuCadence()
	{
		var bus = new CycleCountingBus();
		Write(bus.Memory, 0x1000, 0x70, 0x04); // MOVEQ #4,D0
		Write(bus.Memory, 0x1002, 0x51, 0xC8, 0xFF, 0xFE); // DBRA D0,.wpre
		Write(bus.Memory, 0x1006, 0x30, 0x2E, 0x00, 0x02); // MOVE.W 2(A6),D0
		Write(bus.Memory, 0x100A, 0x08, 0x00, 0x00, 0x0E); // BTST #14,D0
		Write(bus.Memory, 0x100E, 0x66, 0xF6); // BNE .wbusy
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.A[6] = 0x00DFF000;
		bus.WriteWordRaw(0x00DFF002, 0x4000);
		for (var i = 0; i < 64 && bus.DataReadCycles.Count(read => (read.Address & 0x00FF_FFFE) == 0x00DFF002) < 2; i++)
		{
			cpu.ExecuteInstruction();
		}
		var dmaconrReadCycles = bus.DataReadCycles
			.Where(read => (read.Address & 0x00FF_FFFE) == 0x00DFF002)
			.Select(read => read.Cycle)
			.ToArray();
		Assert.True(
			dmaconrReadCycles.Length >= 2,
			"Expected at least two DMACONR reads; data reads were " +
			string.Join(", ", bus.DataReadCycles.Select(read => $"0x{read.Address:X8}@{read.Cycle}")));
		Assert.Equal(60, dmaconrReadCycles[0]);
		// MOVE.W d16(An),Dn (12), BTST #imm,Dn (10), BNE taken (10).
		Assert.Equal(32, dmaconrReadCycles[1] - dmaconrReadCycles[0]);
	}
	[Fact]
	public void MoveaDoesNotAlterConditionCodes()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x20, 0x40); // MOVEA.L D0,A0
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x2000);
		cpu.State.D[0] = 0x1234_5678;
		cpu.State.StatusRegister = M68kCpuState.Supervisor |
			M68kCpuState.Extend |
			M68kCpuState.Negative |
			M68kCpuState.Zero |
			M68kCpuState.Overflow |
			M68kCpuState.Carry;
		cpu.ExecuteInstruction();
		Assert.Equal(0x1234_5678u, cpu.State.A[0]);
		Assert.True(cpu.State.GetFlag(M68kCpuState.Extend));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Negative));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Zero));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Overflow));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Carry));
	}
	[Fact]
	public void MovemPredecrementAndPostincrementRoundTripRegisters()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x48, 0xE7, 0xC0, 0xC0); // MOVEM.L D0-D1/A0-A1,-(A7)
		Write(bus.Memory, 0x1004, 0x4C, 0xDF, 0x03, 0x03); // MOVEM.L (A7)+,D0-D1/A0-A1
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.D[0] = 0x1111_2222;
		cpu.State.D[1] = 0x3333_4444;
		cpu.State.A[0] = 0x5555_6666;
		cpu.State.A[1] = 0x7777_8888;
		cpu.ExecuteInstruction();
		cpu.State.D[0] = 0;
		cpu.State.D[1] = 0;
		cpu.State.A[0] = 0;
		cpu.State.A[1] = 0;
		cpu.ExecuteInstruction();
		Assert.Equal(0x1111_2222u, cpu.State.D[0]);
		Assert.Equal(0x3333_4444u, cpu.State.D[1]);
		Assert.Equal(0x5555_6666u, cpu.State.A[0]);
		Assert.Equal(0x7777_8888u, cpu.State.A[1]);
		Assert.Equal(0x3000u, cpu.State.A[7]);
	}
	[Fact]
	public void MovemDiagRomSaveRestoreMaskPreservesReturnAddress()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x48, 0xE7, 0x7C, 0x40); // MOVEM.L D1-D5/A1,-(A7)
		Write(bus.Memory, 0x1004, 0x4C, 0xDF, 0x02, 0x3E); // MOVEM.L (A7)+,D1-D5/A1
		Write(bus.Memory, 0x1008, 0x4E, 0x75); // RTS
		bus.WriteLong(0x2FFC, 0x0000_4000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.A[7] = 0x2FFC;
		cpu.State.D[1] = 0x1111_1111;
		cpu.State.D[2] = 0x2222_2222;
		cpu.State.D[3] = 0x3333_3333;
		cpu.State.D[4] = 0x4444_4444;
		cpu.State.D[5] = 0x5555_5555;
		cpu.State.A[1] = 0xAAAA_AAAA;
		cpu.ExecuteInstruction();
		Assert.Equal(0x2FE4u, cpu.State.A[7]);
		Assert.Equal(0x1111_1111u, ReadLong(bus.Memory, 0x2FE4));
		Assert.Equal(0x2222_2222u, ReadLong(bus.Memory, 0x2FE8));
		Assert.Equal(0x3333_3333u, ReadLong(bus.Memory, 0x2FEC));
		Assert.Equal(0x4444_4444u, ReadLong(bus.Memory, 0x2FF0));
		Assert.Equal(0x5555_5555u, ReadLong(bus.Memory, 0x2FF4));
		Assert.Equal(0xAAAA_AAAAu, ReadLong(bus.Memory, 0x2FF8));
		Assert.Equal(0x0000_4000u, ReadLong(bus.Memory, 0x2FFC));
		cpu.State.D[1] = 0;
		cpu.State.D[2] = 0;
		cpu.State.D[3] = 0;
		cpu.State.D[4] = 0;
		cpu.State.D[5] = 0;
		cpu.State.A[1] = 0;
		cpu.ExecuteInstruction();
		cpu.ExecuteInstruction();
		Assert.Equal(0x0000_4000u, cpu.State.ProgramCounter);
		Assert.Equal(0x3000u, cpu.State.A[7]);
		Assert.Equal(0x1111_1111u, cpu.State.D[1]);
		Assert.Equal(0x2222_2222u, cpu.State.D[2]);
		Assert.Equal(0x3333_3333u, cpu.State.D[3]);
		Assert.Equal(0x4444_4444u, cpu.State.D[4]);
		Assert.Equal(0x5555_5555u, cpu.State.D[5]);
		Assert.Equal(0xAAAA_AAAAu, cpu.State.A[1]);
	}
	[Fact]
	public void MoveUspUsesCorrectSupervisorDirection()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x4E, 0x60); // MOVE A0,USP
		Write(bus.Memory, 0x1002, 0x4E, 0x69); // MOVE USP,A1
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.A[0] = 0x1234_5678;
		cpu.ExecuteInstruction();
		cpu.ExecuteInstruction();
		Assert.Equal(0x1234_5678u, cpu.State.UserStackPointer);
		Assert.Equal(0x1234_5678u, cpu.State.A[1]);
		Assert.Equal(0x3000u, cpu.State.A[7]);
	}
	[Fact]
	public void AbcdDataRegisterUsesStickyZeroAndDecimalCarry()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0xC5, 0x01); // ABCD D1,D2
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.D[1] = 0x49;
		cpu.State.D[2] = 0x50;
		cpu.State.StatusRegister = M68kCpuState.Supervisor | M68kCpuState.Extend | M68kCpuState.Zero;
		cpu.ExecuteInstruction();
		Assert.Equal(0x00u, cpu.State.D[2] & 0xFF);
		Assert.True(cpu.State.GetFlag(M68kCpuState.Extend));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Carry));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Zero));
	}
	[Fact]
	public void SbcdDataRegisterSubtractsPackedDecimalWithExtend()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x85, 0x01); // SBCD D1,D2
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.D[1] = 0x01;
		cpu.State.D[2] = 0x20;
		cpu.State.StatusRegister = M68kCpuState.Supervisor | M68kCpuState.Extend;
		cpu.ExecuteInstruction();
		Assert.Equal(0x18u, cpu.State.D[2] & 0xFF);
		Assert.False(cpu.State.GetFlag(M68kCpuState.Extend));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Carry));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
	}
	[Fact]
	public void AbcdPredecrementMemoryAddsPackedDecimalAndUpdatesAddresses()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0xC5, 0x09); // ABCD -(A1),-(A2)
		Write(bus.Memory, 0x2000, 0x49);
		Write(bus.Memory, 0x2100, 0x50);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.A[1] = 0x2001;
		cpu.State.A[2] = 0x2101;
		cpu.State.StatusRegister = M68kCpuState.Supervisor | M68kCpuState.Extend | M68kCpuState.Zero;
		var cycles = cpu.ExecuteInstruction();
		Assert.Equal(0x2000u, cpu.State.A[1]);
		Assert.Equal(0x2100u, cpu.State.A[2]);
		Assert.Equal(0x00, bus.Memory[0x2100]);
		Assert.Equal(18, cycles);
		Assert.True(cpu.State.GetFlag(M68kCpuState.Extend));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Carry));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Zero));
	}
	[Fact]
	public void SbcdPredecrementMemorySubtractsPackedDecimalWithExtend()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x85, 0x09); // SBCD -(A1),-(A2)
		Write(bus.Memory, 0x2000, 0x01);
		Write(bus.Memory, 0x2100, 0x20);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.A[1] = 0x2001;
		cpu.State.A[2] = 0x2101;
		cpu.State.StatusRegister = M68kCpuState.Supervisor | M68kCpuState.Extend;
		var cycles = cpu.ExecuteInstruction();
		Assert.Equal(0x2000u, cpu.State.A[1]);
		Assert.Equal(0x2100u, cpu.State.A[2]);
		Assert.Equal(0x18, bus.Memory[0x2100]);
		Assert.Equal(18, cycles);
		Assert.False(cpu.State.GetFlag(M68kCpuState.Extend));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Carry));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
	}
	[Fact]
	public void NbcdDataRegisterNegatesPackedDecimalWithExtend()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x48, 0x02); // NBCD D2
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.D[2] = 0x1234_5601;
		cpu.State.StatusRegister = M68kCpuState.Supervisor | M68kCpuState.Extend | M68kCpuState.Zero;
		var cycles = cpu.ExecuteInstruction();
		Assert.Equal(0x1234_5698u, cpu.State.D[2]);
		Assert.Equal(6, cycles);
		Assert.True(cpu.State.GetFlag(M68kCpuState.Negative));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Overflow));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Carry));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Extend));
	}
	[Fact]
	public void NbcdPostIncrementMemoryNegatesPackedDecimalAndAdvancesAddress()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x48, 0x18); // NBCD (A0)+
		Write(bus.Memory, 0x2000, 0x20);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.A[0] = 0x2000;
		cpu.State.StatusRegister = M68kCpuState.Supervisor | M68kCpuState.Zero;
		var cycles = cpu.ExecuteInstruction();
		Assert.Equal(0x2001u, cpu.State.A[0]);
		Assert.Equal(0x80, bus.Memory[0x2000]);
		Assert.Equal(12, cycles);
		Assert.True(cpu.State.GetFlag(M68kCpuState.Negative));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Carry));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Extend));
	}
	[Fact]
	public void NegxByteDataRegisterUsesExtendAndClearsZeroForNonZeroResult()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x40, 0x00); // NEGX.B D0
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.D[0] = 0x1234_5601;
		cpu.State.StatusRegister = M68kCpuState.Supervisor | M68kCpuState.Extend | M68kCpuState.Zero;
		var cycles = cpu.ExecuteInstruction();
		Assert.Equal(0x1234_56FEu, cpu.State.D[0]);
		Assert.Equal(4, cycles);
		Assert.True(cpu.State.GetFlag(M68kCpuState.Negative));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Overflow));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Carry));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Extend));
	}
	[Fact]
	public void NegxByteZeroResultPreservesClearedZeroFlag()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x40, 0x00); // NEGX.B D0
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.D[0] = 0;
		cpu.State.StatusRegister = M68kCpuState.Supervisor;
		var cycles = cpu.ExecuteInstruction();
		Assert.Equal(0u, cpu.State.D[0]);
		Assert.Equal(4, cycles);
		Assert.False(cpu.State.GetFlag(M68kCpuState.Negative));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Overflow));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Carry));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Extend));
	}
	[Fact]
	public void MovecRaisesIllegalInstructionExceptionOnM68000()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x4E, 0x7B); // MOVEC on a 68000 raises illegal instruction
		bus.WriteLong(0x0010, 0x2000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.ExecuteInstruction();
		Assert.Equal(0x2000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(M68kCpuState.Supervisor, (ushort)(ReadBigEndianUInt16(bus.Memory, 0x2FFA, "saved status register") & M68kCpuState.Supervisor));
		Assert.Equal(0x1000u, ReadBigEndianUInt32(bus.Memory, 0x2FFC, "saved program counter"));
	}
	[Fact]
	public void IllegalInstructionVectorsThroughIllegalInstructionException()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x4A, 0xFC); // ILLEGAL
		bus.WriteLong(0x0010, 0x2000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.ExecuteInstruction();
		Assert.Equal(0x2000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(M68kCpuState.Supervisor, (ushort)(ReadBigEndianUInt16(bus.Memory, 0x2FFA, "saved status register") & M68kCpuState.Supervisor));
		Assert.Equal(0x1000u, ReadBigEndianUInt32(bus.Memory, 0x2FFC, "saved program counter"));
	}
	[Fact]
	public void LineAAndLineFOpcodesVectorThroughEmulatorExceptions()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0xA0, 0x00); // Line-A emulator exception
		Write(bus.Memory, 0x2000, 0xF0, 0x00); // Line-F emulator exception
		bus.WriteLong(10 * 4, 0x3000);
		bus.WriteLong(11 * 4, 0x4000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x5000);
		cpu.ExecuteInstruction();
		Assert.Equal(0x3000u, cpu.State.ProgramCounter);
		Assert.Equal(0x4FFAu, cpu.State.A[7]);
		Assert.Equal(0x1000u, ReadBigEndianUInt32(bus.Memory, 0x4FFC, "line-A stacked program counter"));
		cpu.State.ProgramCounter = 0x2000;
		cpu.ExecuteInstruction();
		Assert.Equal(0x4000u, cpu.State.ProgramCounter);
		Assert.Equal(0x4FF4u, cpu.State.A[7]);
		Assert.Equal(0x2000u, ReadBigEndianUInt32(bus.Memory, 0x4FF6, "line-F stacked program counter"));
	}
	[Fact]
	public void UnregisteredLineFHostTrapOpcodeRaisesRealLineFException()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0xFF, 0x00, 0x12, 0x34);
		bus.WriteLong(11 * 4, 0x4000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x5000);
		cpu.ExecuteInstruction();
		Assert.Equal(0x4000u, cpu.State.ProgramCounter);
		Assert.Equal(0x4FFAu, cpu.State.A[7]);
		Assert.Equal(0x1000u, ReadBigEndianUInt32(bus.Memory, 0x4FFC, "line-F stacked program counter"));
		Assert.Contains(bus.Accesses, access => access.Address == 0x1002 && access.Kind == M68kBusAccessKind.CpuInstructionFetch);
	}
	[Fact]
	public void ResetInstructionSignalsExternalDevices()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x4E, 0x70); // RESET
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.ExecuteInstruction();
		Assert.Equal(1, bus.ExternalResetCount);
		Assert.Equal(0x1002u, cpu.State.ProgramCounter);
	}
	[Fact]
	public void StopInstructionWaitsUntilAcceptedInterrupt()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x4E, 0x72, 0x20, 0x00); // STOP #$2000
		bus.WriteLong(0x0070, 0x2000); // level 4 autovector
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.ExecuteInstruction();
		var stoppedCycle = cpu.State.Cycles;
		cpu.ExecuteInstruction();
		Assert.True(cpu.State.Stopped);
		Assert.Equal(0x1004u, cpu.State.ProgramCounter);
		Assert.Equal(stoppedCycle + 1, cpu.State.Cycles);
		cpu.RequestInterrupt(4, 0x70);
		Assert.False(cpu.State.Stopped);
		Assert.Equal(0x2000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(0x1004u, ReadBigEndianUInt32(bus.Memory, 0x2FFC, "saved program counter"));
	}
	[Fact]
	public void StopInstructionRaisesPrivilegeViolationInUserMode()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x4E, 0x72, 0x20, 0x00); // STOP #$2000
		bus.WriteLong(0x0020, 0x2000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.ResetStackPointers(supervisorStackPointer: 0x3000, userStackPointer: 0x4000, supervisorMode: false);
		cpu.ExecuteInstruction();
		Assert.False(cpu.State.Stopped);
		Assert.Equal(0x2000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(0x1000u, ReadBigEndianUInt32(bus.Memory, 0x2FFC, "saved program counter"));
	}
	[Fact]
	public void StopDoesNotRefillTheFallthroughQueue()
	{
		foreach (var dispatch in new[] { -1, 0, 1, 2 })
		{
			var bus = new M68000CycleCountingBus();
			Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x4E72, 0x2000, 0x4E71, 0x4E71));
			using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
				dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
			cpu.ExecuteInstruction();
			Assert.Contains(bus.CpuBusPhases, phase => phase.Address == 0x1006);
			bus.CpuBusPhases.Clear();

			cpu.ExecuteInstruction();

			Assert.True(cpu.State.Stopped);
			Assert.Equal(0x1008u, cpu.State.ProgramCounter);
			Assert.Empty(bus.CpuBusPhases);
		}
	}
	[Theory]
	[InlineData(0, 4)]
	[InlineData(2, 6)]
	public void StoppedCpuSamplesIplBeforeCompletingThePollingInterval(int phase, int sampleDelay)
	{
		var bus = new M68000CycleCountingBus();
		Write(bus.Memory, 0x1000, Words(0x4E72, 0x2000, 0x4E71));
		Write(bus.Memory, 0x64, Words(0x0000, 0x2000));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan: false);
		cpu.ExecuteInstruction();
		var recognition = (IM68000InterruptRecognition)cpu;
		var stopCycle = cpu.State.Cycles;
		var pinChange = stopCycle + 16 + phase;
		var pollCycle = pinChange + sampleDelay;

		Assert.True(recognition.HasRecognizedInterrupt(1, stopCycle - 8, 0));
		cpu.State.Cycles = pollCycle - 1;
		Assert.False(recognition.HasRecognizedInterrupt(1, pinChange, 0));
		cpu.State.Cycles = pollCycle;
		Assert.False(recognition.HasRecognizedInterrupt(1, pinChange, 1));
		Assert.True(recognition.HasRecognizedInterrupt(1, pinChange, 0));
		bus.CpuBusPhases.Clear();
		cpu.RequestInterrupt(1, 0x64);
		Assert.Equal(0x2000u, cpu.State.ProgramCounter);
		Assert.Equal(pollCycle + 10, bus.CpuBusPhases.First(transfer => transfer.Address == 0x7FFE).RequestedCycle);
	}
	[Fact]
	public void TimedWritesReachBusInProgramOrder()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x33, 0xFC, 0x80, 0x0F, 0x00, 0xDF, 0xF0, 0x96); // MOVE.W #$800F,$DFF096
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x2000);
		cpu.ExecuteInstruction();
		Assert.True(bus.Writes.Count >= 2);
		Assert.Equal((uint)0x00DFF096, bus.Writes[^2].Address);
		Assert.Equal((uint)0x00DFF097, bus.Writes[^1].Address);
		Assert.True(bus.Writes[^1].Cycle >= bus.Writes[^2].Cycle);
	}
	[Fact]
	public void JsrPcRelativeUsesExtensionWordAsBase()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x4E, 0xBA, 0x00, 0x08); // JSR 8(PC), target 0x100A
		Write(bus.Memory, 0x1004, 0x4E, 0x75); // RTS to sentinel after subroutine returns
		Write(bus.Memory, 0x100A, 0x70, 0x7F); // MOVEQ #$7F,D0
		Write(bus.Memory, 0x100C, 0x4E, 0x75); // RTS
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x2000);
		bus.WriteLong(0x1FFC, 0xFFFF_FFFC);
		cpu.State.A[7] = 0x1FFC;
		for (var i = 0; i < 8 && cpu.State.ProgramCounter != 0xFFFF_FFFC; i++)
		{
			cpu.ExecuteInstruction();
		}
		Assert.Equal(0x7Fu, cpu.State.D[0]);
	}
	[Fact]
	public void ExtWordClearsStaleByteStateForJumpTableIndexes()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x04, 0x00, 0x00, 0x80); // SUBI.B #$80,D0
		Write(bus.Memory, 0x1004, 0x48, 0x80); // EXT.W D0
		Write(bus.Memory, 0x1006, 0x41, 0xFA, 0x00, 0x10); // LEA table(PC),A0
		Write(bus.Memory, 0x100A, 0xD0, 0xC0); // ADDA.W D0,A0
		Write(bus.Memory, 0x100C, 0x30, 0x10); // MOVE.W (A0),D0
		Write(bus.Memory, 0x100E, 0x4E, 0x75); // RTS
		Write(bus.Memory, 0x1018, 0x00, 0x24); // table entry selected by D0.W = 0
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x2000);
		bus.WriteLong(0x1FFC, 0xFFFF_FFFC);
		cpu.State.A[7] = 0x1FFC;
		cpu.State.D[0] = 0x1234_5680;
		for (var i = 0; i < 8 && cpu.State.ProgramCounter != 0xFFFF_FFFC; i++)
		{
			cpu.ExecuteInstruction();
		}
		Assert.Equal(0x1234_0024u, cpu.State.D[0]);
	}
	[Fact]
	public void DynamicBclrClearsMemoryBitAndSetsZeroFromPreviousValue()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x03, 0xB9, 0x00, 0x00, 0x20, 0x00); // BCLR D1,$2000.L
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.D[1] = 3;
		bus.Memory[0x2000] = 0xFF;
		cpu.ExecuteInstruction();
		Assert.Equal(0xF7, bus.Memory[0x2000]);
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
		Assert.Equal(0x1006u, cpu.State.ProgramCounter);
	}
	[Fact]
	public void ImmediateBitOperationRejectsAddressRegisterDestination()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x08, 0xC8, 0x00, 0x00); // BSET #0,A0 is illegal on MC68000
		Write(bus.Memory, 4 * 4, 0x00, 0x00, 0x40, 0x00);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.ExecuteInstruction();
		Assert.Equal(4, cpu.State.LastExceptionVector);
		Assert.Equal(0x4000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.SupervisorStackPointer);
		Assert.Equal((ushort)M68kCpuState.ResetStatusRegister, ReadWord(bus.Memory, 0x2FFA));
		Assert.Equal(0x1000u, ReadLong(bus.Memory, 0x2FFC));
	}
	[Fact]
	public void DynamicBtstAllowsPcRelativeSource()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, Words(
			0x013A, 0x0002, // BTST D0,2(PC)
			0x0100, 0x0000));
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.D[0] = 0;

		cpu.ExecuteInstruction();

		Assert.Equal(0x1004u, cpu.State.ProgramCounter);
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
	}
	[Fact]
	public void MoveCcrToAddressRegisterRaisesIllegalInstructionException()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, Words(0x44C8)); // MOVE.B A0,CCR is illegal
		bus.WriteLong(4 * 4, 0x4000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);

		cpu.ExecuteInstruction();

		Assert.Equal(4, cpu.State.LastExceptionVector);
		Assert.Equal(0x4000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(0x1000u, ReadLong(bus.Memory, 0x2FFC));
	}
	[Fact]
	public void MoveSrToAddressRegisterRaisesIllegalInstructionException()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, Words(0x46C8)); // MOVE SR,A0 is illegal
		bus.WriteLong(4 * 4, 0x4000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.StatusRegister = 0;

		cpu.ExecuteInstruction();

		Assert.Equal(4, cpu.State.LastExceptionVector);
		Assert.Equal(0x4000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(0x1000u, ReadLong(bus.Memory, 0x2FFC));
	}
	[Fact]
	public void RegisterToDataRegisterArithmeticEncodingRaisesIllegalInstructionException()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, Words(0xC180)); // AND.L D0,D0 in the register-to-EA form is illegal
		bus.WriteLong(4 * 4, 0x4000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);

		cpu.ExecuteInstruction();

		Assert.Equal(4, cpu.State.LastExceptionVector);
		Assert.Equal(0x4000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(0x1000u, ReadLong(bus.Memory, 0x2FFC));
	}
	[Theory]
	[InlineData(0x4888)] // EXT.W A0 is illegal
	[InlineData(0x48C8)] // EXT.L A0 is illegal
	public void ExtAddressRegisterEncodingRaisesIllegalInstructionException(ushort opcode)
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, Words(opcode));
		bus.WriteLong(4 * 4, 0x4000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);

		cpu.ExecuteInstruction();

		Assert.Equal(4, cpu.State.LastExceptionVector);
		Assert.Equal(0x4000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(0x1000u, ReadLong(bus.Memory, 0x2FFC));
	}
	[Fact]
	public void TasAddressRegisterEncodingRaisesIllegalInstructionException()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, Words(0x4AC8)); // TAS A0 is illegal
		bus.WriteLong(4 * 4, 0x4000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);

		cpu.ExecuteInstruction();

		Assert.Equal(4, cpu.State.LastExceptionVector);
		Assert.Equal(0x4000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(0x1000u, ReadLong(bus.Memory, 0x2FFC));
	}
	[Fact]
	public void ByteQuickArithmeticToAddressRegisterRaisesIllegalInstructionException()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, Words(0x5008)); // ADDQ.B #8,A0 is illegal
		bus.WriteLong(4 * 4, 0x4000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);

		cpu.ExecuteInstruction();

		Assert.Equal(4, cpu.State.LastExceptionVector);
		Assert.Equal(0x4000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(0x1000u, ReadLong(bus.Memory, 0x2FFC));
	}
	[Fact]
	public void QuickArithmeticRejectsPcRelativeDestination()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, Words(0x503A, 0x0002)); // ADDQ.B #8,2(PC) is illegal
		bus.WriteLong(4 * 4, 0x4000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);

		cpu.ExecuteInstruction();

		Assert.Equal(4, cpu.State.LastExceptionVector);
		Assert.Equal(0x4000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(0x1000u, ReadLong(bus.Memory, 0x2FFC));
	}
	[Fact]
	public void ByteArithmeticRejectsAddressRegisterSource()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, Words(0x8008)); // OR.B A0,D0 is illegal
		bus.WriteLong(4 * 4, 0x4000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);

		cpu.ExecuteInstruction();

		Assert.Equal(4, cpu.State.LastExceptionVector);
		Assert.Equal(0x4000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(0x1000u, ReadLong(bus.Memory, 0x2FFC));
	}
	[Theory]
	[InlineData(0x80C8)] // DIVU.W A0,D0 is illegal
	[InlineData(0xC0C8)] // MULU.W A0,D0 is illegal
	public void MultiplyAndDivideRejectAddressRegisterSource(ushort opcode)
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, Words(opcode));
		bus.WriteLong(4 * 4, 0x4000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);

		cpu.ExecuteInstruction();

		Assert.Equal(4, cpu.State.LastExceptionVector);
		Assert.Equal(0x4000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(0x1000u, ReadLong(bus.Memory, 0x2FFC));
	}
	[Fact]
	public void MovepExecutesOn68000Interpreter()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x05, 0x49, 0x00, 0x11); // MOVEP.L $11(A1),D2
		Write(bus.Memory, 0x1004, 0x01, 0x89, 0x00, 0x19); // MOVEP.W D0,$19(A1)
		bus.Memory[0x3011] = 0x12;
		bus.Memory[0x3013] = 0x34;
		bus.Memory[0x3015] = 0x56;
		bus.Memory[0x3017] = 0x78;
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.A[1] = 0x3000;
		cpu.State.D[0] = 0xAABB_CDEF;
		cpu.State.D[2] = 0xFFFF_FFFF;
		cpu.State.StatusRegister = M68kCpuState.Supervisor |
			M68kCpuState.Extend |
			M68kCpuState.Negative |
			M68kCpuState.Zero |
			M68kCpuState.Overflow |
			M68kCpuState.Carry;
		cpu.ExecuteInstruction();
		cpu.ExecuteInstruction();
		Assert.Equal(0x1234_5678u, cpu.State.D[2]);
		Assert.Equal(0xCD, bus.Memory[0x3019]);
		Assert.Equal(0xEF, bus.Memory[0x301B]);
		Assert.Equal(0x1008u, cpu.State.ProgramCounter);
		Assert.Equal(M68kCpuState.Supervisor |
			M68kCpuState.Extend |
			M68kCpuState.Negative |
			M68kCpuState.Zero |
			M68kCpuState.Overflow |
			M68kCpuState.Carry,
			cpu.State.StatusRegister);
	}
	[Fact]
	public void ImmediateBtstDisplacementAddressUsesMemoryEaTiming()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x08, 0x2A, 0x00, 0x06, 0x00, 0x02); // BTST #6,2(A2)
		bus.Memory[0x2002] = 0x40;
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.A[2] = 0x2000;
		cpu.ExecuteInstruction();
		Assert.Equal(16, cpu.State.Cycles);
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
		Assert.Equal(0x1006u, cpu.State.ProgramCounter);
	}
	[Fact]
	public void AddqSubqAddressRegistersUseLongArithmeticAndDoNotChangeFlags()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x55, 0x48); // SUBQ.W #2,A0, size ignored for address registers
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.A[0] = 0x0007_B3E6;
		cpu.State.StatusRegister = M68kCpuState.Supervisor | M68kCpuState.Zero | M68kCpuState.Carry;
		cpu.ExecuteInstruction();
		Assert.Equal(0x0007_B3E4u, cpu.State.A[0]);
		Assert.True(cpu.State.GetFlag(M68kCpuState.Zero));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Carry));
	}
	[Fact]
	public void DivsAcceptsNegativeQuotientThatFitsWord()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x81, 0xD0); // DIVS.W (A0),D0
		Write(bus.Memory, 0x2000, 0x00, 0x03);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.A[0] = 0x2000;
		cpu.State.D[0] = 0xFFFF_FFF6; // -10
		cpu.ExecuteInstruction();
		Assert.Equal(0xFFFF_FFFDu, cpu.State.D[0]); // remainder -1, quotient -3
		Assert.False(cpu.State.GetFlag(M68kCpuState.Overflow));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Carry));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Negative));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
	}
	[Fact]
	public void DivsByZeroVectorsThroughZeroDivideException()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x81, 0xFC, 0x00, 0x00); // DIVS.W #0,D0
		bus.WriteLong(5 * 4, 0x0000_2000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.D[0] = 0x1234_5678;
		cpu.ExecuteInstruction();
		Assert.False(cpu.State.Halted);
		Assert.Equal(0x0000_2000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(M68kCpuState.Supervisor, (ushort)(ReadBigEndianUInt16(bus.Memory, 0x2FFA, "saved status register") & M68kCpuState.Supervisor));
		Assert.Equal(0x0000_1004u, ReadBigEndianUInt32(bus.Memory, 0x2FFC, "saved program counter"));
		Assert.Equal(0x1234_5678u, cpu.State.D[0]);
	}
	[Fact]
	public void DivuByZeroVectorsThroughZeroDivideException()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x80, 0xFC, 0x00, 0x00); // DIVU.W #0,D0
		bus.WriteLong(5 * 4, 0x0000_2000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.D[0] = 0x89AB_CDEF;
		cpu.ExecuteInstruction();
		Assert.False(cpu.State.Halted);
		Assert.Equal(0x0000_2000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(0x0000_1004u, ReadBigEndianUInt32(bus.Memory, 0x2FFC, "saved program counter"));
		Assert.Equal(0x89AB_CDEFu, cpu.State.D[0]);
	}
	[Fact]
	public void DivsOverflowLeavesDestinationUnchanged()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x81, 0xD0); // DIVS.W (A0),D0
		Write(bus.Memory, 0x2000, 0x00, 0x01);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.A[0] = 0x2000;
		cpu.State.D[0] = 0xFFFF_7FFF; // -32769
		cpu.ExecuteInstruction();
		Assert.Equal(0xFFFF_7FFFu, cpu.State.D[0]);
		Assert.True(cpu.State.GetFlag(M68kCpuState.Overflow));
	}
	[Fact]
	public void CmpaWordComparesSignExtendedOperandAgainstFullAddressRegister()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0xB0, 0xC0); // CMPA.W D0,A0
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.A[0] = 0x0001_0000;
		cpu.State.D[0] = 0;
		cpu.State.StatusRegister |= M68kCpuState.Zero;
		cpu.ExecuteInstruction();
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Negative));
	}
	[Fact]
	public void CmpmByteComparesPostincrementMemoryAndPreservesExtend()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0xB9, 0x0B); // CMPM.B (A3)+,(A4)+
		bus.Memory[0x2000] = (byte)'m';
		bus.Memory[0x3000] = (byte)'m';
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x4000);
		cpu.State.A[3] = 0x2000;
		cpu.State.A[4] = 0x3000;
		cpu.State.StatusRegister = M68kCpuState.Supervisor | M68kCpuState.Extend;
		var cycles = cpu.ExecuteInstruction();
		Assert.Equal(0x2001u, cpu.State.A[3]);
		Assert.Equal(0x3001u, cpu.State.A[4]);
		Assert.True(cpu.State.GetFlag(M68kCpuState.Zero));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Extend));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Negative));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Overflow));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Carry));
		Assert.Equal(12, cycles);
	}
	[Fact]
	public void TrapPushesExceptionFrameAndVectorsThroughTrapTable()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x4E, 0x41); // TRAP #1
		bus.WriteLong((32 + 1) * 4, 0x0000_2000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.StatusRegister = M68kCpuState.Supervisor | M68kCpuState.Zero | M68kCpuState.Carry;
		cpu.ExecuteInstruction();
		Assert.Equal(0x0000_2000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(M68kCpuState.Supervisor | M68kCpuState.Zero | M68kCpuState.Carry, (ushort)((bus.Memory[0x2FFA] << 8) | bus.Memory[0x2FFB]));
		Assert.Equal(0x0000_1002u, ((uint)bus.Memory[0x2FFC] << 24) |
			((uint)bus.Memory[0x2FFD] << 16) |
			((uint)bus.Memory[0x2FFE] << 8) |
			bus.Memory[0x2FFF]);
		Assert.True(cpu.State.Cycles >= 34);
	}
	[Fact]
	public void StatusRegisterSupervisorBitSwitchesBetweenUserAndSupervisorStacks()
	{
		var bus = new TestBus();
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x0400);
		cpu.State.ResetStackPointers(supervisorStackPointer: 0x0400, userStackPointer: 0x2000, supervisorMode: false);
		cpu.State.SetActiveStackPointer(0x1FF0);
		cpu.State.StatusRegister |= M68kCpuState.Supervisor;
		Assert.Equal(0x1FF0u, cpu.State.UserStackPointer);
		Assert.Equal(0x0400u, cpu.State.A[7]);
		cpu.State.SetActiveStackPointer(0x03F8);
		cpu.State.StatusRegister &= unchecked((ushort)~M68kCpuState.Supervisor);
		Assert.Equal(0x03F8u, cpu.State.SupervisorStackPointer);
		Assert.Equal(0x1FF0u, cpu.State.A[7]);
	}
	[Fact]
	public void TrapFromUserModeUsesSupervisorStack()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x4E, 0x41); // TRAP #1
		bus.WriteLong((32 + 1) * 4, 0x0000_2000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x0400);
		cpu.State.ResetStackPointers(supervisorStackPointer: 0x0400, userStackPointer: 0x3000, supervisorMode: false);
		cpu.ExecuteInstruction();
		Assert.True(cpu.State.GetFlag(M68kCpuState.Supervisor));
		Assert.Equal(0x03FAu, cpu.State.A[7]);
		Assert.Equal(0x3000u, cpu.State.UserStackPointer);
		Assert.Equal(0x0000, (bus.Memory[0x03FA] << 8) | bus.Memory[0x03FB]);
		Assert.Equal(0x0000_1002u, ((uint)bus.Memory[0x03FC] << 24) |
			((uint)bus.Memory[0x03FD] << 16) |
			((uint)bus.Memory[0x03FE] << 8) |
			bus.Memory[0x03FF]);
	}
	[Fact]
	public void RteRestoresUserStackAfterReadingSupervisorExceptionFrame()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x4E, 0x73); // RTE
		Write(bus.Memory, 0x03FA, 0x00, 0x00, 0x00, 0x00, 0x20, 0x00);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x0400);
		cpu.State.ResetStackPointers(supervisorStackPointer: 0x03FA, userStackPointer: 0x3000, supervisorMode: true);
		cpu.ExecuteInstruction();
		Assert.False(cpu.State.GetFlag(M68kCpuState.Supervisor));
		Assert.Equal(0x0000_2000u, cpu.State.ProgramCounter);
		Assert.Equal(0x3000u, cpu.State.A[7]);
		Assert.Equal(0x0400u, cpu.State.SupervisorStackPointer);
	}
	[Fact]
	public void RteCommittedTargetExtensionBlocksRetirementAndImmediateInterruptEntry()
	{
		var bus = new CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x2002,
			DelayedInstructionFetchCycles = 24
		};
		Write(bus.Memory, 0x0064, 0x00, 0x00, 0x30, 0x00);
		Write(bus.Memory, 0x1000, 0x4E, 0x73); // RTE
		Write(bus.Memory, 0x03FA, 0x00, 0x00, 0x00, 0x00, 0x20, 0x00);
		Write(bus.Memory, 0x2000, 0x4E, 0x71, 0x4E, 0x71);
		Write(bus.Memory, 0x3000, 0x4E, 0x71, 0x4E, 0x71);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x0400);
		cpu.State.ResetStackPointers(
			supervisorStackPointer: 0x03FA,
			userStackPointer: 0x4000,
			supervisorMode: true);

		var elapsed = cpu.ExecuteInstruction();
		var transition = ((IM68000PipelineStateTransfer)cpu).ExportM68000PipelineState();
		var extensionReadyCycle = transition.ReadyCycle1;

		Assert.Equal(extensionReadyCycle, elapsed);
		Assert.Equal(extensionReadyCycle, transition.ExceptionEntryNotBeforeCycle);

		var interruptPhaseStart = bus.CpuBusPhases.Count;
		cpu.RequestInterrupt(1, 0x0064);
		var firstInterruptPhase = bus.CpuBusPhases
			.Skip(interruptPhaseStart)
			.First();

		Assert.True(firstInterruptPhase.RequestedCycle >= extensionReadyCycle);
	}

	[Theory]
	[InlineData(0x4E50, 0x1122_3344u)]
	[InlineData(0x4E57, 0x8000u)]
	public void LinkWritesSavedFrameHighWordFirstAfterItsExtensionFetch(ushort opcode, uint savedFrame)
	{
		var bus = new M68000CycleCountingBus { DelayedWordWriteAddress = 0x7FFE, DelayedWordWriteCycles = 10 };
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0xFFF8, 0x4E71, 0x4E71));
		using var cpu = CreateCycleParityCpu(bus, true, M68kOpcodePlanDispatch.PackedPlan);
		cpu.State.A[0] = 0x1122_3344;
		cpu.ExecuteInstruction();
		var entryReady = bus.CpuBusPhases[^1].CompletedCycle;
		bus.CpuBusPhases.Clear();

		Assert.Equal(26, cpu.ExecuteInstruction());

		Assert.Equal(new uint[] { 0x1008, 0x7FFC, 0x7FFE, 0x100A }, bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(entryReady, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(savedFrame, ReadLong(bus.Memory, 0x7FFC));
		Assert.Equal(0x7FF4u, cpu.State.A[7]);
		Assert.Equal(opcode == 0x4E50 ? 0x7FFCu : 0x1122_3344u, cpu.State.A[0]);
	}

	[Theory]
	[InlineData(0x4850, 0, 0, 0, 0x1234_5670u)]
	[InlineData(0x4857, 0, 0, 0, 0x8000u)]
	[InlineData(0x4868, 0xFFF8, 0, 1, 0x1234_5668u)]
	[InlineData(0x4870, 0x1004, 0, 1, 0x1234_5684u)]
	[InlineData(0x4878, 0x8123, 0, 1, 0xFFFF_8123u)]
	[InlineData(0x4879, 0x1234, 0x5678, 2, 0x1234_5678u)]
	[InlineData(0x487A, 4, 0, 1, 0x100Au)]
	[InlineData(0x487B, 0x1004, 0, 1, 0x101Au)]
	public void PeaWritesTheAddressHighWordFirstWithModeSpecificRefill(
		ushort opcode, ushort first, ushort second, int extensionWords, uint effectiveAddress)
	{
		var bus = new M68000CycleCountingBus { DelayedWordWriteAddress = 0x7FFE, DelayedWordWriteCycles = 10 };
		var words = new List<ushort> { 0x6002, 0x4E71, opcode };
		if (extensionWords > 0) words.Add(first);
		if (extensionWords > 1) words.Add(second);
		words.AddRange([0x4E71, 0x4E71]);
		Write(bus.Memory, 0x1000, Words(words.ToArray()));
		using var cpu = CreateCycleParityCpu(bus, true, M68kOpcodePlanDispatch.PackedPlan);
		cpu.State.A[0] = 0x1234_5670;
		cpu.State.D[1] = 0x10;
		cpu.ExecuteInstruction();
		var entryReady = bus.CpuBusPhases[^1].CompletedCycle;
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		var absolute = opcode is 0x4878 or 0x4879;
		var indexed = opcode is 0x4870 or 0x487B;
		var phases = bus.CpuBusPhases;
		var finalFetch = 0x1008u + (uint)extensionWords * 2;
		var extensionFetches = Enumerable.Range(0, extensionWords).Select(word => 0x1008u + (uint)word * 2);
		uint[] finalPhases = absolute ? [0x7FFC, 0x7FFE, finalFetch] : [finalFetch, 0x7FFC, 0x7FFE];
		Assert.Equal(extensionFetches.Concat(finalPhases), phases.Select(phase => phase.Address));
		if (indexed)
		{
			Assert.Equal(entryReady + 2, phases[0].RequestedCycle);
			Assert.Equal(phases[0].CompletedCycle + 2, phases[1].RequestedCycle);
		}
		var expectedSample = absolute ? phases[extensionWords + 1].CompletedCycle
			: indexed ? entryReady + 2
			: extensionWords == 0 ? entryReady
			: phases[extensionWords - 1].CompletedCycle;
		Assert.Equal(expectedSample, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(12 + 4 * extensionWords + (indexed ? 4 : 0) + bus.DelayedWordWriteCycles, elapsed);
		Assert.Equal(effectiveAddress, ReadLong(bus.Memory, 0x7FFC));
		Assert.Equal(0x7FFCu, cpu.State.A[7]);
	}

	[Theory]
	[InlineData(0x4E58, 0x3000u, 0x3004u)]
	[InlineData(0x4E5F, 0x8000u, 0x1234_5678u)]
	public void UnlinkSamplesIplBeforeReadingTheSavedFrame(ushort opcode, uint frame, uint finalSp)
	{
		var bus = new M68000CycleCountingBus { DelayedWordReadAddress = frame + 2, DelayedWordReadCycles = 10 };
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x4E71, 0x4E71));
		Write(bus.Memory, (int)frame, Words(0x1234, 0x5678));
		using var cpu = CreateCycleParityCpu(bus, true, M68kOpcodePlanDispatch.PackedPlan);
		cpu.State.A[0] = frame;
		cpu.ExecuteInstruction();
		var entryReady = bus.CpuBusPhases[^1].CompletedCycle;
		bus.CpuBusPhases.Clear();

		Assert.Equal(22, cpu.ExecuteInstruction());

		Assert.Equal(new[] { frame, frame + 2, 0x1008u }, bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(entryReady, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(finalSp, cpu.State.A[7]);
		if (opcode == 0x4E58)
			Assert.Equal(0x1234_5678u, cpu.State.A[0]);
	}

	[Fact]
	public void UnlinkLeavesStackAndFrameRegistersIntactWhenTheLowWordReadFails()
	{
		var bus = new M68000CycleCountingBus { ThrowingDataWordReadAddress = 0x3002 };
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x4E58, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x3000, Words(0x1234, 0x5678));
		using var cpu = CreateCycleParityCpu(bus, true, M68kOpcodePlanDispatch.PackedPlan);
		cpu.State.A[0] = 0x3000;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		Assert.Throws<InvalidOperationException>(() => cpu.ExecuteInstruction());

		Assert.Equal(0x3000u, Assert.Single(bus.CpuBusPhases).Address);
		Assert.Equal(0x3000u, cpu.State.A[0]);
		Assert.Equal(0x8000u, cpu.State.A[7]);
	}

	[Theory]
	[InlineData(0x4E75, 16, 0x8004u)] // RTS
	[InlineData(0x4E77, 20, 0x8006u)] // RTR
	public void ReturnSamplesIplAtReturnedOpcodeAndWaitsForFinalRefill(ushort opcode, int nominalCycles, uint finalSp)
	{
		var bus = new M68000CycleCountingBus { DelayedInstructionFetchAddress = 0x2002, DelayedInstructionFetchCycles = 10 };
		var restoresCcr = opcode == 0x4E77;
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x8000, restoresCcr ? Words(0x0011, 0, 0x2000) : Words(0, 0x2000));
		Write(bus.Memory, 0x2000, Words(0x4E71, 0x4E71));
		using var cpu = CreateCycleParityCpu(bus, true, M68kOpcodePlanDispatch.PackedPlan);
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		Assert.Equal(nominalCycles + 10, cpu.ExecuteInstruction());

		uint[] expected = restoresCcr ? [0x8000, 0x8002, 0x8004, 0x2000, 0x2002] : [0x8000, 0x8002, 0x2000, 0x2002];
		Assert.Equal(expected, bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(bus.CpuBusPhases[^2].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(bus.CpuBusPhases[^1].CompletedCycle, cpu.State.Cycles);
		Assert.Equal(finalSp, cpu.State.A[7]);
		Assert.Equal(0x2000u, cpu.State.ProgramCounter);
		Assert.Equal(restoresCcr ? 0x11 : 0, cpu.State.StatusRegister & 0x1F);
	}

	[Theory]
	[InlineData(0x8002u)]
	[InlineData(0x8004u)]
	public void RtrKeepsConditionCodesWhenAReturnAddressWordReadFails(uint faultAddress)
	{
		var bus = new M68000CycleCountingBus { ThrowingDataWordReadAddress = faultAddress };
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, 0x4E77, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x8000, Words(0x0011, 0, 0x2000));
		using var cpu = CreateCycleParityCpu(bus, true, M68kOpcodePlanDispatch.PackedPlan);
		cpu.State.StatusRegister |= M68kCpuState.Overflow | M68kCpuState.Zero;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		Assert.Throws<InvalidOperationException>(() => cpu.ExecuteInstruction());

		uint[] acceptedWords = faultAddress == 0x8002 ? [0x8000] : [0x8000, 0x8002];
		Assert.Equal(acceptedWords, bus.CpuBusPhases.Select(phase => phase.Address));
		Assert.Equal(0x8002u, cpu.State.A[7]);
		Assert.Equal(M68kCpuState.Overflow | M68kCpuState.Zero, cpu.State.StatusRegister & 0x1F);
	}

	[Theory]
	[InlineData(0)]
	[InlineData(12)]
	public void RtsPollsIplBeforeTheReturnTargetRefill(int refillWait)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x2002,
			DelayedInstructionFetchCycles = refillWait
		};
		Write(bus.Memory, 0x1000, Words(0x4E75, 0x4E71)); // RTS
		Write(bus.Memory, 0x8000, Words(0, 0x2000));
		Write(bus.Memory, 0x2000, Words(0x3080, 0x4E71, 0x4E71)); // MOVE.W D0,(A0)
		Write(bus.Memory, 0x2800, Words(0x55AA));
		using var cpu = CreateCycleParityCpu(bus, true, M68kOpcodePlanDispatch.PackedPlan);
		cpu.State.A[0] = 0x2800;
		cpu.State.StatusRegister = M68kCpuState.Supervisor;
		var recognition = (IM68000InterruptRecognition)cpu;

		cpu.ExecuteInstruction();

		var target = ((IM68000PipelineStateTransfer)cpu).ExportM68000PipelineState();
		Assert.Equal(0x2000u, cpu.State.ProgramCounter);
		Assert.Equal(2, target.PrefetchCount);
		Assert.Equal(target.ReadyCycle0, recognition.LastInterruptSampleCycle);

		var pinChange = target.ReadyCycle0 - 2;
		Assert.False(recognition.HasRecognizedInterrupt(4, pinChange, interruptMask: 0));

		cpu.ExecuteInstruction();

		var write = Assert.Single(bus.CpuBusPhases, phase => phase.IsWrite);
		Assert.True(write.RequestedCycle >= target.ReadyCycle1);
		Assert.Equal(0, ReadWord(bus.Memory, 0x2800));
		Assert.True(recognition.HasRecognizedInterrupt(4, pinChange, interruptMask: 0));
	}

	[Fact]
	public void RoxrUsesExtendAsIncomingBitAndUpdatesCarryExtend()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x44, 0xFC, 0x00, 0x10); // MOVE #$10,CCR
		Write(bus.Memory, 0x1004, 0xE2, 0x90); // ROXR.L #1,D0
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.D[0] = 0x0000_0001;
		cpu.ExecuteInstruction();
		cpu.ExecuteInstruction();
		Assert.Equal(0x8000_0000u, cpu.State.D[0]);
		Assert.True(cpu.State.GetFlag(M68kCpuState.Extend));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Carry));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Negative));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Overflow));
	}
	[Fact]
	public void AddxDataRegisterUsesExtendAndPreservesUpperBits()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0xD1, 0x01); // ADDX.B D1,D0
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.D[0] = 0x1234_56FF;
		cpu.State.D[1] = 0x0000_0001;
		cpu.State.StatusRegister = M68kCpuState.Supervisor | M68kCpuState.Extend | M68kCpuState.Zero;
		cpu.ExecuteInstruction();
		Assert.Equal(0x1234_5601u, cpu.State.D[0]);
		Assert.True(cpu.State.GetFlag(M68kCpuState.Extend));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Carry));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
	}
	[Fact]
	public void SubxPredecrementUsesMemoryOperandsAndExtend()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x91, 0x49); // SUBX.W -(A1),-(A0)
		Write(bus.Memory, 0x2000, 0x00, 0x01);
		Write(bus.Memory, 0x3000, 0x00, 0x00);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x4000);
		cpu.State.A[0] = 0x3002;
		cpu.State.A[1] = 0x2002;
		cpu.State.StatusRegister = M68kCpuState.Supervisor | M68kCpuState.Extend | M68kCpuState.Zero;
		cpu.ExecuteInstruction();
		Assert.Equal(0x3000u, cpu.State.A[0]);
		Assert.Equal(0x2000u, cpu.State.A[1]);
		Assert.Equal(0xFFFE, (bus.Memory[0x3000] << 8) | bus.Memory[0x3001]);
		Assert.True(cpu.State.GetFlag(M68kCpuState.Extend));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Carry));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Zero));
	}
	[Fact]
	public void CpuInstructionFetchAndLongWriteUseCycleAwareBusAccesses()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x20, 0x80); // MOVE.L D0,(A0)
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.D[0] = 0x1234_5678;
		cpu.State.A[0] = 0x2000;
		cpu.ExecuteInstruction();
		Assert.Contains(
			bus.Accesses,
			access =>
				access.Address == 0x1000 &&
				access.Kind == M68kBusAccessKind.CpuInstructionFetch &&
				access.Size == TestAccessSize.Word &&
				!access.IsWrite);
		var write = Assert.Single(bus.Accesses, access => access.Kind == M68kBusAccessKind.CpuDataWrite && access.IsWrite);
		Assert.Equal(0x2000u, write.Address);
		Assert.Equal(TestAccessSize.Long, write.Size);
		Assert.Equal(0x12, bus.Memory[0x2000]);
		Assert.Equal(0x34, bus.Memory[0x2001]);
		Assert.Equal(0x56, bus.Memory[0x2002]);
		Assert.Equal(0x78, bus.Memory[0x2003]);
	}
	[Fact]
	public void InterpreterUsesInstructionFetchWindowForSequentialOpcodeWords()
	{
		var bus = new InstructionFetchWindowBus();
		Write(bus.Memory, 0x1000, 0x4E, 0x71); // NOP
		Write(bus.Memory, 0x1002, 0x4E, 0x71); // NOP
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.ExecuteInstruction();
		cpu.ExecuteInstruction();
		Assert.Equal(1, bus.WindowRequests);
		Assert.Equal(4, bus.WindowCommits);
		Assert.Equal(0, bus.GenericInstructionFetchWordReads);
		Assert.Equal(8, cpu.State.Cycles);
	}
	[Fact]
	public void PrefetchedSequentialOpcodeSurvivesSelfModifyingWrite()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x21, 0xFC, 0x70, 0x05, 0x4E, 0x71, 0x10, 0x08); // MOVE.L #$70054E71,$1008.W
		Write(bus.Memory, 0x1008, 0x70, 0x01); // MOVEQ #1,D0, already prefetched before the write
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.ExecuteInstruction();
		cpu.ExecuteInstruction();
		Assert.Equal(0x7005, ReadWord(bus.Memory, 0x1008));
		Assert.Equal(1u, cpu.State.D[0]);
		Assert.Equal(0x7001, cpu.State.LastOpcode);
	}
	[Theory]
	[MemberData(nameof(OpcodePlanDispatchVariants))]
	public void PlannedMoveLongDataToAbsoluteLongPreservesPrefetchedSequentialOpcode(int dispatchValue)
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x23, 0xC0, 0x00, 0x00, 0x10, 0x06); // MOVE.L D0,$1006.L
		Write(bus.Memory, 0x1006, 0x70, 0x01); // MOVEQ #1,D0, prefetched before the write
		var cpu = new M68kInterpreter(
			bus,
			new M68kCpuState(),
			instructionFrequency: null,
			enableInstructionFetchWindow: true,
			enableOpcodePlan: true,
			opcodePlanDispatch: (M68kOpcodePlanDispatch)dispatchValue);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.D[0] = 0x7005_4E71;
		cpu.ExecuteInstruction();
		cpu.ExecuteInstruction();
		Assert.Equal(0x7005, ReadWord(bus.Memory, 0x1006));
		Assert.Equal(1u, cpu.State.D[0]);
		Assert.Equal(0x7001, cpu.State.LastOpcode);
	}
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void AbsoluteLongJumpRefillsTargetWithoutFetchingFallthrough(bool enableOpcodePlan)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x2002,
			DelayedInstructionFetchCycles = 12
		};
		Write(bus.Memory, 0x1000, Words(0x4EF9, 0, 0x2000, 0x4E71));
		Write(bus.Memory, 0x2000, Words(0x4E71, 0x4E71));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, M68kOpcodePlanDispatch.PackedPlan);
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		Assert.Equal(0x2000u, cpu.State.ProgramCounter);
		Assert.Equal(new uint[] { 0x1000, 0x1002, 0x1004, 0x2000, 0x2002 },
			bus.CpuBusPhases.Select(phase => phase.Address));
		var target = ((IM68000PipelineStateTransfer)cpu).ExportM68000PipelineState();
		Assert.Equal(target.ReadyCycle1, cpu.State.Cycles);
		Assert.Equal(target.ReadyCycle1, target.ExceptionEntryNotBeforeCycle);
	}

	[Fact]
	public void TakenJumpFlushesSelfModifiedPrefetchTarget()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x21, 0xFC, 0x70, 0x05, 0x4E, 0x71, 0x10, 0x08); // MOVE.L #$70054E71,$1008.W
		Write(bus.Memory, 0x1008, 0x4E, 0xD0); // JMP (A0), already prefetched before the write
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.A[0] = 0x1008;
		cpu.ExecuteInstruction();
		cpu.ExecuteInstruction();
		Assert.Equal(0x1008u, cpu.State.ProgramCounter);
		cpu.ExecuteInstruction();
		Assert.Equal(5u, cpu.State.D[0]);
		Assert.Equal(0x7005, cpu.State.LastOpcode);
		Assert.Equal(0x100Au, cpu.State.ProgramCounter);
	}
	[Fact]
	public void ClrMemoryReadsDestinationBeforeWritingZero()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x42, 0x90); // CLR.L (A0)
		Write(bus.Memory, 0x2000, 0x12, 0x34, 0x56, 0x78);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.State.A[0] = 0x2000;
		cpu.ExecuteInstruction();
		var dataAccesses = bus.Accesses
			.Where(access => access.Kind is M68kBusAccessKind.CpuDataRead or M68kBusAccessKind.CpuDataWrite)
			.ToArray();
		Assert.Equal(3, dataAccesses.Length);
		Assert.Equal((uint)0x2000, dataAccesses[0].Address);
		Assert.Equal(TestAccessSize.Long, dataAccesses[0].Size);
		Assert.False(dataAccesses[0].IsWrite);
		Assert.Equal((uint)0x2002, dataAccesses[1].Address);
		Assert.Equal(TestAccessSize.Word, dataAccesses[1].Size);
		Assert.True(dataAccesses[1].IsWrite);
		Assert.True(dataAccesses[1].Cycle >= dataAccesses[0].Cycle);
		Assert.Equal((uint)0x2000, dataAccesses[2].Address);
		Assert.Equal(TestAccessSize.Word, dataAccesses[2].Size);
		Assert.True(dataAccesses[2].IsWrite);
		Assert.True(dataAccesses[2].Cycle >= dataAccesses[1].Cycle);
		Assert.Equal(0u, ReadBigEndianUInt32(bus.Memory, 0x2000, "cleared longword"));
		Assert.True(cpu.State.GetFlag(M68kCpuState.Zero));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Negative));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Overflow));
		Assert.False(cpu.State.GetFlag(M68kCpuState.Carry));
	}

	[Theory]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable, 0x1801, 0xA5A50074u)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, 0x1801, 0xA5A50074u)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, 0x1801, 0xA5A50074u)]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable, 0x3801, 0xA5A52374u)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, 0x3801, 0xA5A52374u)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, 0x3801, 0xA5A52374u)]
	[InlineData(false, (int)M68kOpcodePlanDispatch.KindTable, 0x2801, 0x89AB2374u)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.KindTable, 0x2801, 0x89AB2374u)]
	[InlineData(true, (int)M68kOpcodePlanDispatch.PackedPlan, 0x2801, 0x89AB2374u)]
	public void AbsoluteLongOrRefillsBeforeItsInternalTailAfterAnOperandWait(
		bool enableOpcodePlan, int dispatch, ushort opcode, uint expected)
	{
		var bus = new M68000CycleCountingBus { DelayedWordReadAddress = 0x3002, DelayedWordReadCycles = 8 };
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71,
			0x80B9, 0, 0x3000, opcode, 0x4259, 0x32C5, 0x22C1, 0x4E71));
		Write(bus.Memory, 0x3000, Words(0x0B5A, 3));
		Write(bus.Memory, 0x3100, Words(0xFFFF, 0xFFFF));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan, (M68kOpcodePlanDispatch)dispatch);
		cpu.State.A[1] = 0x3100;
		cpu.State.D[1] = 0x89AB2374;
		cpu.State.D[4] = 0xA5A50000;
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction(); // OR.L ($3000).L,D0
		Assert.Equal(
			new uint[] { 0x1008, 0x100A, 0x3000, 0x3002, 0x100C },
			bus.CpuBusPhases.Select(p => p.Address));
		Assert.Equal(bus.CpuBusPhases[^1].CompletedCycle + 2, cpu.State.Cycles);
		cpu.ExecuteInstruction(); // MOVE D1,D4
		Assert.Equal(0x100Eu, bus.CpuBusPhases[^1].Address);
		cpu.ExecuteInstruction(); // CLR.W (A1)+

		Assert.Equal(
			new uint[] { 0x1008, 0x100A, 0x3000, 0x3002, 0x100C, 0x100E, 0x3100, 0x1010, 0x3100 },
			bus.CpuBusPhases.Select(p => p.Address));
		Assert.Equal(0x0B5A0003u, cpu.State.D[0]);
		Assert.Equal(expected, cpu.State.D[4]);
		Assert.Equal(0x3102u, cpu.State.A[1]);
		Assert.Equal(0, ReadWord(bus.Memory, 0x3100));
	}

	[Theory]
	[InlineData(0x4210, 0x00345678u)] // CLR.B (A0)
	[InlineData(0x4250, 0x00005678u)]
	[InlineData(0x4290, 0x00000000u)]
	[InlineData(0x4010, 0xED345678u)] // NEGX.B (A0), X set
	[InlineData(0x4050, 0xEDCB5678u)]
	[InlineData(0x4090, 0xEDCBA987u)]
	[InlineData(0x4410, 0xEE345678u)] // NEG.B (A0)
	[InlineData(0x4450, 0xEDCC5678u)]
	[InlineData(0x4490, 0xEDCBA988u)]
	[InlineData(0x4610, 0xED345678u)] // NOT.B (A0)
	[InlineData(0x4650, 0xEDCB5678u)]
	[InlineData(0x4690, 0xEDCBA987u)]
	public void MemoryUnaryRefillsAfterReadBeforeWriteback(ushort opcode, uint expected)
	{
		var longOperand = (opcode & 0xC0) == 0x80;
		foreach (var dispatch in new[] { -1, (int)M68kOpcodePlanDispatch.KindTable, (int)M68kOpcodePlanDispatch.PackedPlan })
		{
			var bus = new M68000CycleCountingBus
			{
				DelayedInstructionFetchAddress = 0x1008,
				DelayedInstructionFetchCycles = 6
			};
			Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x4E71, 0x4E71));
			Write(bus.Memory, 0x2000, Words(0x1234, 0x5678));
			using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
				dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
			cpu.State.A[0] = 0x2000;
			cpu.State.SetFlag(M68kCpuState.Extend, true);
			cpu.ExecuteInstruction();
			bus.CpuBusPhases.Clear();

			cpu.ExecuteInstruction();

			var phases = bus.CpuBusPhases;
			var read = phases.FindLastIndex(phase => phase.AccessKind == M68kBusAccessKind.CpuDataRead);
			var refill = phases.FindIndex(phase => phase.Address == 0x1008 &&
				phase.AccessKind == M68kBusAccessKind.CpuInstructionFetch);
			var write = phases.FindIndex(phase => phase.IsWrite);
			Assert.True(read >= 0 && read < refill && refill < write);
			Assert.True(phases[write].RequestedCycle >= phases[refill].CompletedCycle);
			Assert.Equal(
				longOperand ? new uint[] { 0x2002, 0x2000 } : new uint[] { 0x2000 },
				phases.Where(phase => phase.IsWrite).Select(phase => phase.Address));
			Assert.Equal(expected, ReadLong(bus.Memory, 0x2000));
		}
	}

	[Theory]
	[InlineData(0x4290, 0x2000, 0, 0, 0x2000, 0u, 0x14)] // CLR.L (A0)
	[InlineData(0x4298, 0x2000, 0, 0, 0x2004, 0u, 0x14)] // CLR.L (A0)+
	[InlineData(0x42A0, 0x2004, 0, 0, 0x2000, 0u, 0x14)] // CLR.L -(A0)
	[InlineData(0x42A8, 0x1FFC, 4, 1, 0x1FFC, 0u, 0x14)] // CLR.L d16(A0)
	[InlineData(0x42B0, 0x1FF8, 4, 1, 0x1FF8, 0u, 0x14)] // CLR.L d8(A0,D0.W)
	[InlineData(0x42B8, 0, 0x2000, 1, 0, 0u, 0x14)] // CLR.L absolute short
	[InlineData(0x42B9, 0, 0, 2, 0, 0u, 0x14)] // CLR.L absolute long
	[InlineData(0x4090, 0x2000, 0, 0, 0x2000, 0xEDCBA987u, 0x19)] // NEGX.L (A0)
	[InlineData(0x44A0, 0x2004, 0, 0, 0x2000, 0xEDCBA988u, 0x19)] // NEG.L -(A0)
	[InlineData(0x46B0, 0x1FF8, 4, 1, 0x1FF8, 0xEDCBA987u, 0x18)] // NOT.L d8(A0,D0.W)
	[InlineData(0x5290, 0x2000, 0, 0, 0x2000, 0x12345679u, 0x00)] // ADDQ.L #1,(A0)
	[InlineData(0x53A0, 0x2004, 0, 0, 0x2000, 0x12345677u, 0x00)] // SUBQ.L #1,-(A0)
	[InlineData(0x0090, 0x2000, 0, 0, 0x2000, 0x12345679u, 0x10)] // ORI.L #1,(A0)
	[InlineData(0x02B0, 0x1FF8, 4, 1, 0x1FF8, 0u, 0x14)] // ANDI.L #1,d8(A0,D0.W)
	[InlineData(0x04A0, 0x2004, 0, 0, 0x2000, 0x12345677u, 0x00)] // SUBI.L #1,-(A0)
	[InlineData(0x06B9, 0, 0, 2, 0, 0x12345679u, 0x00)] // ADDI.L #1,absolute long
	[InlineData(0x0AB8, 0, 0x2000, 1, 0, 0x12345679u, 0x10)] // EORI.L #1,absolute short
	[InlineData(0xD190, 0x2000, 0, 0, 0x2000, 0x1234567Cu, 0x00)] // ADD.L D0,(A0)
	[InlineData(0x9198, 0x2000, 0, 0, 0x2004, 0x12345674u, 0x00)] // SUB.L D0,(A0)+
	[InlineData(0x81B0, 0x1FF8, 4, 1, 0x1FF8, 0x1234567Cu, 0x10)] // OR.L D0,d8(A0,D0.W)
	[InlineData(0xC1A0, 0x2004, 0, 0, 0x2000, 0u, 0x14)] // AND.L D0,-(A0)
	[InlineData(0xB1A8, 0x1FFC, 4, 1, 0x1FFC, 0x1234567Cu, 0x10)] // EOR.L D0,d16(A0)
	public void LongMemoryReadModifyWriteSamplesIplBetweenOperandWords(
		ushort opcode, uint initialA0, ushort extension, int extensionWords, uint finalA0, uint result, int ccr)
	{
		var immediateWords = opcode < 0x1000 ? 2 : 0;
		var preReadFetches = immediateWords + extensionWords;
		foreach (var dispatch in new[] { -1, (int)M68kOpcodePlanDispatch.KindTable, (int)M68kOpcodePlanDispatch.PackedPlan })
		{
			var bus = new M68000CycleCountingBus { DelayedWordReadAddress = 0x2002, DelayedWordReadCycles = 10 };
			var instruction = new List<ushort> { 0x6002, 0x4E71, opcode };
			if (immediateWords != 0) instruction.AddRange([0, 1]);
			if (extensionWords > 0) instruction.Add(extension);
			if (extensionWords == 2) instruction.Add(0x2000);
			instruction.AddRange([0x4E71, 0x4E71]);
			Write(bus.Memory, 0x1000, Words(instruction.ToArray()));
			Write(bus.Memory, 0x2000, Words(0x1234, 0x5678));
			using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
				dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
			cpu.State.A[0] = initialA0;
			cpu.State.D[0] = 4;
			cpu.State.SetFlag(M68kCpuState.Extend, true);
			cpu.ExecuteInstruction();
			var entryReady = bus.CpuBusPhases[^1].CompletedCycle;
			bus.CpuBusPhases.Clear();

			var elapsed = cpu.ExecuteInstruction();

			Assert.Equal(Enumerable.Range(0, preReadFetches).Select(word => (0x1008u + (uint)word * 2, M68kBusAccessKind.CpuInstructionFetch)),
				bus.CpuBusPhases.Take(preReadFetches).Select(p => (p.Address, p.AccessKind)));
			Assert.Equal(
				new[]
				{
					(0x2000u, M68kBusAccessKind.CpuDataRead),
					(0x2002u, M68kBusAccessKind.CpuDataRead),
					(0x1008u + (uint)preReadFetches * 2, M68kBusAccessKind.CpuInstructionFetch),
					(0x2002u, M68kBusAccessKind.CpuDataWrite),
					(0x2000u, M68kBusAccessKind.CpuDataWrite)
				},
				bus.CpuBusPhases.Skip(preReadFetches).Select(p => (p.Address, p.AccessKind)));
			var eaInternalCycles = (opcode & 0x38) is 0x20 or 0x30 ? 2 : 0;
			Assert.Equal(entryReady + 4 * immediateWords + eaInternalCycles, bus.CpuBusPhases[immediateWords].RequestedCycle);
			Assert.True(bus.CpuBusPhases[preReadFetches + 2].RequestedCycle >= bus.CpuBusPhases[preReadFetches + 1].CompletedCycle);
			Assert.Equal(20 + 4 * preReadFetches + eaInternalCycles + bus.DelayedWordReadCycles, elapsed);
			Assert.Equal(bus.CpuBusPhases[preReadFetches].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
			Assert.Equal(0x1006u + (uint)preReadFetches * 2, cpu.State.ProgramCounter);
			Assert.Equal(finalA0, cpu.State.A[0]);
			Assert.Equal(result, ReadLong(bus.Memory, 0x2000));
			Assert.Equal(ccr, cpu.State.StatusRegister & 0x1F);
		}
	}

	[Theory]
	[InlineData(0xD090, 0x2000, 0, 0, 0x2000, 0x23456789u)] // ADD.L (A0),D0
	[InlineData(0x9098, 0x2000, 0, 0, 0x2004, 0xFEDCBA99u)] // SUB.L (A0)+,D0
	[InlineData(0x80A0, 0x2004, 0, 0, 0x2000, 0x13355779u)] // OR.L -(A0),D0
	[InlineData(0xD0A8, 0x1FFC, 4, 1, 0x1FFC, 0x23456789u)] // ADD.L d16(A0),D0
	[InlineData(0xC0B0, 0x1002, 0x1004, 1, 0x1002, 0x10101010u)] // AND.L d8(A0,D1.W),D0
	[InlineData(0xC0BB, 0, 0x1000, 1, 0, 0x10101010u)] // AND.L d8(PC,D1.W),D0
	[InlineData(0x0C90, 0x2000, 0, 0, 0x2000, 0x11111111u)] // CMPI.L #1,(A0)
	[InlineData(0x0CA0, 0x2004, 0, 0, 0x2000, 0x11111111u)] // CMPI.L #1,-(A0)
	[InlineData(0x0CB0, 0x1002, 0x1004, 1, 0x1002, 0x11111111u)] // CMPI.L #1,d8(A0,D1.W)
	public void LongMemoryAluAndCmpiSampleIplBetweenOperandWords(
		ushort opcode, uint initialA0, ushort extension, int extensionWords, uint finalA0, uint result)
	{
		var immediateWords = opcode < 0x1000 ? 2 : 0;
		var preReadFetches = immediateWords + extensionWords;
		var mode = opcode >> 3 & 7;
		var eaInternalCycles = mode is 4 or 6 || (opcode & 0x3F) == 0x3B ? 2 : 0;
		foreach (var dispatch in new[] { -1, (int)M68kOpcodePlanDispatch.KindTable, (int)M68kOpcodePlanDispatch.PackedPlan })
		{
			var bus = new M68000CycleCountingBus { DelayedWordReadAddress = 0x2002, DelayedWordReadCycles = 10 };
			var instruction = new List<ushort> { 0x6002, 0x4E71, opcode };
			if (immediateWords != 0) instruction.AddRange([0, 1]);
			if (extensionWords != 0) instruction.Add(extension);
			instruction.AddRange([0x4E71, 0x4E71]);
			Write(bus.Memory, 0x1000, Words(instruction.ToArray()));
			Write(bus.Memory, 0x2000, Words(0x1234, 0x5678));
			using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
				dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
			cpu.State.A[0] = initialA0;
			cpu.State.D[0] = 0x11111111;
			cpu.State.D[1] = 0x0FFA;
			cpu.ExecuteInstruction();
			var entryReady = bus.CpuBusPhases[^1].CompletedCycle;
			bus.CpuBusPhases.Clear();

			var elapsed = cpu.ExecuteInstruction();

			Assert.Equal(Enumerable.Range(0, preReadFetches).Select(word => (0x1008u + (uint)word * 2, M68kBusAccessKind.CpuInstructionFetch)),
				bus.CpuBusPhases.Take(preReadFetches).Select(p => (p.Address, p.AccessKind)));
			Assert.Equal(new[]
			{
				(0x2000u, M68kBusAccessKind.CpuDataRead),
				(0x2002u, M68kBusAccessKind.CpuDataRead),
				(0x1008u + (uint)preReadFetches * 2, M68kBusAccessKind.CpuInstructionFetch)
			}, bus.CpuBusPhases.Skip(preReadFetches).Select(p => (p.Address, p.AccessKind)));
			Assert.Equal(entryReady + 4 * immediateWords + eaInternalCycles, bus.CpuBusPhases[immediateWords].RequestedCycle);
			Assert.Equal(bus.CpuBusPhases[preReadFetches].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
			var nominalCycles = (immediateWords == 0 ? 14 : 20) + 4 * extensionWords + eaInternalCycles;
			Assert.Equal(nominalCycles + bus.DelayedWordReadCycles, elapsed);
			Assert.Equal(finalA0, cpu.State.A[0]);
			Assert.Equal(result, cpu.State.D[0]);
		}
	}

	[Theory]
	[InlineData(0xB090, 0x2000, 0, 0, 0x2000, 0x44444444u)] // CMP.L (A0),D0
	[InlineData(0xD3F0, 0x1002, 0x1004, 1, 0x1002, 0x56789ABCu)] // ADDA.L d8(A0,D1.W),A1
	[InlineData(0x93E0, 0x2004, 0, 0, 0x2000, 0x320FEDCCu)] // SUBA.L -(A0),A1
	[InlineData(0xB3FA, 0, 0x0FFA, 1, 0, 0x44444444u)] // CMPA.L d16(PC),A1
	public void LongMemoryCompareAndAddressArithmeticKeepTheTailAfterAWait(
		ushort opcode, uint initialA0, ushort extension, int extensionWords, uint finalA0, uint result)
	{
		var bus = new M68000CycleCountingBus { LongwordReadCycles = 14 };
		var instruction = new List<ushort> { 0x6002, 0x4E71, opcode };
		if (extensionWords != 0) instruction.Add(extension);
		instruction.AddRange([0x4E71, 0x4E71]);
		Write(bus.Memory, 0x1000, Words(instruction.ToArray()));
		Write(bus.Memory, 0x2000, Words(0x1234, 0x5678));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan: false);
		cpu.State.A[0] = initialA0;
		cpu.State.A[1] = 0x44444444;
		cpu.State.D[1] = 0x0FFA;
		cpu.ExecuteInstruction();
		var entryReady = bus.CpuBusPhases[^1].CompletedCycle;
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		Assert.Equal(0x2000u, bus.CpuBusPhases[extensionWords].Address);
		Assert.Equal(0x1008u + (uint)extensionWords * 2, bus.CpuBusPhases[^1].Address);
		var eaInternalCycles = (opcode >> 3 & 7) is 4 or 6 ? 2 : 0;
		Assert.Equal(entryReady + eaInternalCycles, bus.CpuBusPhases[0].RequestedCycle);
		Assert.Equal(bus.CpuBusPhases[^1].CompletedCycle + 2, cpu.State.Cycles);
		Assert.Equal(finalA0, cpu.State.A[0]);
		Assert.Equal(result, cpu.State.A[1]);
	}

	[Theory]
	[InlineData(0x06A0, 0x2005, 0, 0x2001)] // ADDI.L #1,-(A0)
	[InlineData(0x06A8, 0x1FFD, 4, 0x1FFD)] // ADDI.L #1,d16(A0)
	[InlineData(0x04B0, 0x1FF9, 4, 0x1FF9)] // SUBI.L #1,d8(A0,D0.W)
	public void OddLongImmediateMemoryOperandStacksTheCorrectPcInEveryDispatch(
		ushort opcode, uint initialA0, ushort extension, uint finalA0)
	{
		foreach (var dispatch in new[] { -1, (int)M68kOpcodePlanDispatch.KindTable, (int)M68kOpcodePlanDispatch.PackedPlan })
		{
			var bus = new M68000CycleCountingBus();
			Write(bus.Memory, 3 * 4, Words(0, 0x3000));
			Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0, 1, extension, 0x4E71));
			Write(bus.Memory, 0x3000, Words(0x4E71, 0x4E71));
			using var cpu = CreateCycleParityCpu(bus, dispatch >= 0,
				dispatch < 0 ? M68kOpcodePlanDispatch.KindTable : (M68kOpcodePlanDispatch)dispatch);
			cpu.State.A[0] = initialA0;
			cpu.State.D[0] = 4;
			cpu.ExecuteInstruction();

			cpu.ExecuteInstruction();

			Assert.Equal(0x3000u, cpu.State.ProgramCounter);
			Assert.Equal(0x7FF2u, cpu.State.A[7]);
			Assert.Equal(0x2001u, ReadLong(bus.Memory, 0x7FF4));
			Assert.Equal(0x100Au, ReadLong(bus.Memory, 0x7FFC));
			Assert.Equal(finalA0, cpu.State.A[0]);
		}
	}

	[Theory]
	[InlineData(0xD388, false, 0x66668889u)] // ADDX.L -(A0),-(A1)
	[InlineData(0x9388, false, 0x44444443u)] // SUBX.L -(A0),-(A1)
	[InlineData(0xD188, true, 0x66668889u)] // ADDX.L -(A0),-(A0)
	[InlineData(0x9188, true, 0x44444443u)] // SUBX.L -(A0),-(A0)
	public void LongExtendMemorySamplesDuringDestinationReadAndRefillsBetweenWrites(
		ushort opcode, bool sameRegister, uint result)
	{
		const uint source = 0x2000;
		var destination = sameRegister ? 0x1FFCu : 0x2100u;
		var bus = new M68000CycleCountingBus { DelayedWordReadAddress = destination, DelayedWordReadCycles = 10 };
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x4E71, 0x4E71));
		Write(bus.Memory, (int)source, Words(0x1111, 0x2222));
		Write(bus.Memory, (int)destination, Words(0x5555, 0x6666));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan: false);
		cpu.State.A[0] = source + 4;
		cpu.State.A[1] = 0x2104;
		cpu.State.SetFlag(M68kCpuState.Extend, true);
		cpu.ExecuteInstruction();
		var entryReady = bus.CpuBusPhases[^1].CompletedCycle;
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(new[]
		{
			(source + 2, M68kBusAccessKind.CpuDataRead),
			(source, M68kBusAccessKind.CpuDataRead),
			(destination + 2, M68kBusAccessKind.CpuDataRead),
			(destination, M68kBusAccessKind.CpuDataRead),
			(destination + 2, M68kBusAccessKind.CpuDataWrite),
			(0x1008u, M68kBusAccessKind.CpuInstructionFetch),
			(destination, M68kBusAccessKind.CpuDataWrite)
		}, bus.CpuBusPhases.Select(p => (p.Address, p.AccessKind)));
		Assert.Equal(entryReady + 2, bus.CpuBusPhases[0].RequestedCycle);
		Assert.Equal(bus.CpuBusPhases[2].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(40, elapsed);
		Assert.Equal(sameRegister ? destination : source, cpu.State.A[0]);
		Assert.Equal(sameRegister ? 0x2104u : destination, cpu.State.A[1]);
		Assert.Equal(0x11112222u, ReadLong(bus.Memory, (int)source));
		Assert.Equal(result, ReadLong(bus.Memory, (int)destination));
		Assert.Equal(0, cpu.State.StatusRegister & 0x1F);
	}

	[Theory]
	[InlineData(0xB388, false)] // CMPM.L (A0)+,(A1)+
	[InlineData(0xB188, true)] // CMPM.L (A0)+,(A0)+
	public void CmpmLongSamplesIplDuringSourceReadAndRefillsAfterDestination(ushort opcode, bool sameRegister)
	{
		const uint source = 0x2000;
		var destination = sameRegister ? 0x2004u : 0x2100u;
		var bus = new M68000CycleCountingBus { DelayedWordReadAddress = source + 2, DelayedWordReadCycles = 10 };
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x4E71, 0x4E71));
		Write(bus.Memory, (int)source, Words(0x1111, 0x2222));
		Write(bus.Memory, (int)destination, Words(0x5555, 0x6666));
		using var cpu = CreateCycleParityCpu(bus, enableOpcodePlan: false);
		cpu.State.A[0] = source;
		cpu.State.A[1] = 0x2100;
		cpu.State.SetFlag(M68kCpuState.Extend, true);
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		var elapsed = cpu.ExecuteInstruction();

		Assert.Equal(new[]
		{
			(source, M68kBusAccessKind.CpuDataRead),
			(source + 2, M68kBusAccessKind.CpuDataRead),
			(destination, M68kBusAccessKind.CpuDataRead),
			(destination + 2, M68kBusAccessKind.CpuDataRead),
			(0x1008u, M68kBusAccessKind.CpuInstructionFetch)
		}, bus.CpuBusPhases.Select(p => (p.Address, p.AccessKind)));
		Assert.Equal(bus.CpuBusPhases[0].CompletedCycle, ((IM68000InterruptRecognition)cpu).LastInterruptSampleCycle);
		Assert.Equal(30, elapsed);
		Assert.Equal(sameRegister ? destination + 4 : source + 4, cpu.State.A[0]);
		Assert.Equal(sameRegister ? 0x2100u : destination + 4, cpu.State.A[1]);
		Assert.Equal(M68kCpuState.Extend, cpu.State.StatusRegister & 0x1F);
	}

	[Theory]
	[InlineData(0x5239, 0x02020304u, false)]
	[InlineData(0x5339, 0x00020304u, false)]
	[InlineData(0x5279, 0x01030304u, false)]
	[InlineData(0x5379, 0x01010304u, false)]
	[InlineData(0x52B9, 0x01020305u, true)]
	[InlineData(0x53B9, 0x01020303u, true)]
	public void MemoryQuickArithmeticRefillsAfterReadBeforeWriteback(
		ushort opcode, uint expected, bool longOperand)
	{
		var bus = new M68000CycleCountingBus
		{
			DelayedInstructionFetchAddress = 0x100C,
			DelayedInstructionFetchCycles = 6
		};
		Write(bus.Memory, 0x1000, Words(0x6002, 0x4E71, opcode, 0x0000, 0x2000, 0x4E71, 0x4E71));
		Write(bus.Memory, 0x2000, 1, 2, 3, 4);
		using var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.ExecuteInstruction();
		bus.CpuBusPhases.Clear();

		cpu.ExecuteInstruction();

		var phases = bus.CpuBusPhases;
		var read = phases.FindIndex(phase => phase.Address == 0x2000 && phase.AccessKind == M68kBusAccessKind.CpuDataRead);
		var refill = phases.FindIndex(phase => phase.Address == 0x100C && phase.AccessKind == M68kBusAccessKind.CpuInstructionFetch);
		var write = phases.FindIndex(phase => phase.IsWrite);
		Assert.True(read >= 0 && read < refill && refill < write);
		Assert.True(phases[write].RequestedCycle >= phases[refill].CompletedCycle);
		Assert.Equal(
			longOperand ? new uint[] { 0x2002, 0x2000 } : new uint[] { 0x2000 },
			phases.Where(phase => phase.IsWrite).Select(phase => phase.Address));
		Assert.Equal(expected, ReadBigEndianUInt32(bus.Memory, 0x2000, "quick arithmetic result"));
	}

	[Fact]
	public void InterpreterUsesExactCpuDataBusForMemoryOperands()
	{
		var bus = new ExactCpuDataTestBus();
		Write(bus.Memory, 0x1000, 0x20, 0x10); // MOVE.L (A0),D0
		Write(bus.Memory, 0x1002, 0x22, 0x80); // MOVE.L D0,(A1)
		Write(bus.Memory, 0x2000, 0x12, 0x34, 0x56, 0x78);
		var cpu = M68kCoreFactory.CreateM68000Core(bus, default(ExactCpuDataTestAccess));
		cpu.Reset(0x1000, 0x4000);
		cpu.State.A[0] = 0x2000;
		cpu.State.A[1] = 0x3000;
		cpu.ExecuteInstruction();
		cpu.ExecuteInstruction();
		Assert.Equal(0x1234_5678u, cpu.State.D[0]);
		Assert.Equal(0x1234_5678u, ReadLong(bus.Memory, 0x3000));
		Assert.Equal(1, bus.ExactReadLongCount);
		Assert.Equal(1, bus.ExactWriteLongCount);
		Assert.Equal(0, bus.GenericDataReadCount);
		Assert.Equal(0, bus.GenericDataWriteCount);
	}
	[Fact]
	public void OddInstructionFetchRaisesAddressErrorWithProgramFunctionCode()
	{
		var bus = new TestBus();
		bus.WriteLong(0x000C, 0x0000_4000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1001, 0x3000);
		cpu.ExecuteInstruction();
		Assert.Equal(0x0000_4000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FF2u, cpu.State.A[7]);
		Assert.Equal(0x0016, ReadWord(bus.Memory, 0x2FF2));
		Assert.Equal(0x0000_1001u, ReadLong(bus.Memory, 0x2FF4));
		Assert.Equal(0x0000, ReadWord(bus.Memory, 0x2FF8));
		Assert.Equal(M68kCpuState.ResetStatusRegister, ReadWord(bus.Memory, 0x2FFA));
		Assert.Equal(0x0000_1001u, ReadLong(bus.Memory, 0x2FFC));
	}
	[Fact]
	public void InvalidImmediateSizeRaisesIllegalInstructionException()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x00, 0xF8);
		bus.WriteLong(0x0010, 0x0000_4000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.ExecuteInstruction();
		Assert.Equal(0x0000_4000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(M68kCpuState.ResetStatusRegister, ReadWord(bus.Memory, 0x2FFA));
		Assert.Equal(0x0000_1000u, ReadLong(bus.Memory, 0x2FFC));
	}
	[Fact]
	public void InvalidMode7EffectiveAddressRaisesIllegalInstructionException()
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, 0x30, 0xBF);
		bus.WriteLong(0x0010, 0x0000_4000);
		var cpu = new M68kInterpreter(bus);
		cpu.Reset(0x1000, 0x3000);
		cpu.ExecuteInstruction();
		Assert.Equal(0x0000_4000u, cpu.State.ProgramCounter);
		Assert.Equal(0x2FFAu, cpu.State.A[7]);
		Assert.Equal(M68kCpuState.ResetStatusRegister, ReadWord(bus.Memory, 0x2FFA));
		Assert.Equal(0x0000_1000u, ReadLong(bus.Memory, 0x2FFC));
	}
	public static IEnumerable<object[]> OpcodePlanDispatchVariants()
	{
		yield return new object[] { (int)M68kOpcodePlanDispatch.KindTable };
		yield return new object[] { (int)M68kOpcodePlanDispatch.PackedPlan };
	}
	private static byte[] Words(params ushort[] words)
	{
		var data = new byte[words.Length * 2];
		for (var i = 0; i < words.Length; i++)
		{
			data[i * 2] = (byte)(words[i] >> 8);
			data[(i * 2) + 1] = (byte)words[i];
		}
		return data;
	}
	private static CycleCountingBus CreateFastMemoryRunBus()
		=> new()
		{
			ZeroWaitInstructionFetch = true,
			FixedPlanRunEnabled = true,
			FastMemoryEnabled = true,
			FixedPlanWindowStart = 0x1000,
			FixedPlanWindowEndExclusive = 0x1100
		};
	private static void WriteLongRaw(byte[] memory, uint address, uint value)
	{
		memory[address] = (byte)(value >> 24);
		memory[address + 1] = (byte)(value >> 16);
		memory[address + 2] = (byte)(value >> 8);
		memory[address + 3] = (byte)value;
	}
	private static uint ReadLongRaw(byte[] memory, uint address)
		=> ((uint)memory[address] << 24) |
			((uint)memory[address + 1] << 16) |
			((uint)memory[address + 2] << 8) |
			memory[address + 3];
	private static ParityRun CreateParityCpu(
		byte[] program,
		bool enableOpcodePlan,
		M68kOpcodePlanDispatch opcodePlanDispatch = M68kOpcodePlanDispatch.KindTable)
	{
		var bus = new TestBus();
		Write(bus.Memory, 0x1000, program);
		var cpu = new M68kInterpreter(
			bus,
			new M68kCpuState(),
			instructionFrequency: null,
			enableInstructionFetchWindow: true,
			enableOpcodePlan: enableOpcodePlan,
			opcodePlanDispatch: opcodePlanDispatch);
		cpu.Reset(0x1000, 0x8000);
		return new ParityRun(cpu, bus);
	}
	private static M68kInterpreter CreateCycleParityCpu(
		CycleCountingBus bus,
		bool enableOpcodePlan,
		M68kOpcodePlanDispatch opcodePlanDispatch = M68kOpcodePlanDispatch.KindTable,
		bool enableCpuBusPhaseTrace = true)
	{
		var cpu = new M68kInterpreter(
			bus,
			new M68kCpuState(),
			instructionFrequency: null,
			enableInstructionFetchWindow: true,
			enableCpuBusPhaseTrace: enableCpuBusPhaseTrace,
			enableOpcodePlan: enableOpcodePlan,
			opcodePlanDispatch: opcodePlanDispatch);
		cpu.Reset(0x1000, 0x8000);
		return cpu;
	}
	private static void AssertCycleParity(
		M68kInterpreter scalar,
		CycleCountingBus scalarBus,
		M68kInterpreter planned,
		CycleCountingBus plannedBus)
	{
		Assert.Equal(scalar.State.ProgramCounter, planned.State.ProgramCounter);
		Assert.Equal(scalar.State.Cycles, planned.State.Cycles);
		Assert.Equal(scalar.State.StatusRegister, planned.State.StatusRegister);
		Assert.Equal(scalar.State.LastOpcode, planned.State.LastOpcode);
		Assert.Equal(scalar.State.LastInstructionProgramCounter, planned.State.LastInstructionProgramCounter);
		Assert.Equal(scalar.State.D, planned.State.D);
		Assert.Equal(scalar.State.A, planned.State.A);
		Assert.Equal(scalarBus.InstructionFetchCycles.ToArray(), plannedBus.InstructionFetchCycles.ToArray());
		Assert.Equal(
			scalarBus.CpuBusPhases.Select(ToComparableBusPhase).ToArray(),
			plannedBus.CpuBusPhases.Select(ToComparableBusPhase).ToArray());
		Assert.True(
			scalarBus.Memory.AsSpan(0x1000, 0x20).SequenceEqual(plannedBus.Memory.AsSpan(0x1000, 0x20)),
			"planned execution changed code memory differently from scalar execution");
	}
	private static void AssertCachedRunParity(M68kInterpreter scalar, M68kInterpreter cached)
	{
		Assert.Equal(scalar.State.ProgramCounter, cached.State.ProgramCounter);
		Assert.Equal(scalar.State.Cycles, cached.State.Cycles);
		Assert.Equal(scalar.State.StatusRegister, cached.State.StatusRegister);
		Assert.Equal(scalar.State.LastOpcode, cached.State.LastOpcode);
		Assert.Equal(
			scalar.State.LastInstructionProgramCounter,
			cached.State.LastInstructionProgramCounter);
		Assert.Equal(scalar.State.D, cached.State.D);
		Assert.Equal(scalar.State.A, cached.State.A);
		Assert.Equal(
			((IM68000PrefetchDiagnostics)scalar).CapturePrefetchDiagnosticState(),
			((IM68000PrefetchDiagnostics)cached).CapturePrefetchDiagnosticState());
		Assert.Equal(
			((IM68000InterruptRecognition)scalar).LastInterruptSampleCycle,
			((IM68000InterruptRecognition)cached).LastInterruptSampleCycle);
	}
	private static void ExecuteSequentially(M68kInterpreter cpu, int instructionCount)
	{
		for (var instruction = 0; instruction < instructionCount; instruction++)
		{
			cpu.ExecuteInstruction();
		}
	}
	private static object ToComparableBusPhase(M68kCpuBusPhase phase)
		=> new
		{
			phase.InstructionProgramCounter,
			phase.Address,
			phase.Size,
			phase.RequestedCycle,
			phase.CompletedCycle,
			phase.AccessKind,
			phase.IsWrite,
			phase.StatusRegister
		};
	private static void SetupTransformParityState(M68kCpuState state, TestBus bus)
	{
		state.A[0] = 0x2000;
		state.A[1] = 0x3000;
		state.A[2] = 0x2400;
		state.D[2] = 3;
		state.D[3] = 0x5555_5555;
		state.D[7] = 0x0F0F_0F0F;
		for (var offset = 0; offset < 0x80; offset += 4)
		{
			bus.WriteLong(0x2000u + (uint)offset, 0x0102_0304u + (uint)offset);
			bus.WriteLong(0x2400u + (uint)offset, 0x1020_3040u + (uint)offset);
		}
	}
	private static ushort RegisterArithmeticOpcode(int line, int register, int opmode, int mode, int eaRegister)
		=> (ushort)((line << 12) | (register << 9) | (opmode << 6) | (mode << 3) | eaRegister);
	private static void SetupRegisterArithmeticEaParityState(M68kCpuState state, TestBus bus)
	{
		state.StatusRegister = M68kCpuState.Supervisor |
			M68kCpuState.Extend |
			M68kCpuState.Zero |
			M68kCpuState.Overflow |
			M68kCpuState.Carry;
		state.A[0] = 0x2000;
		state.D[1] = 0x1234_5678;
		bus.WriteLong(0x2000, 0x8000_1234);
		bus.WriteLong(0x2004, 0x0102_0304);
	}
	private static void SetupFaultingArithmeticSource(ParityRun run, ushort initialStatus, uint a0)
	{
		run.Bus.WriteLong(0x000C, 0x0000_4000);
		run.Cpu.State.A[0] = a0;
		run.Cpu.State.D[0] = 0xAAAA_5555;
		run.Cpu.State.StatusRegister = initialStatus;
	}
	private static void AssertFaultingArithmeticSource(
		ParityRun run,
		ushort initialStatus,
		uint expectedA0,
		uint expectedStackedPc)
	{
		Assert.Equal(0x0000_4000u, run.Cpu.State.ProgramCounter);
		Assert.Equal(0x7FF2u, run.Cpu.State.A[7]);
		Assert.Equal(0x0000_2001u, ReadLong(run.Bus.Memory, 0x7FF4));
		Assert.Equal(initialStatus, ReadWord(run.Bus.Memory, 0x7FFA));
		Assert.Equal(expectedStackedPc, ReadLong(run.Bus.Memory, 0x7FFC));
		Assert.Equal(expectedA0, run.Cpu.State.A[0]);
		Assert.Equal(0xAAAA_5555u, run.Cpu.State.D[0]);
	}
	private static void SetupMoveFastShapeParityState(M68kCpuState state, TestBus bus)
	{
		state.StatusRegister = M68kCpuState.Supervisor |
			M68kCpuState.Extend |
			M68kCpuState.Zero |
			M68kCpuState.Overflow |
			M68kCpuState.Carry;
		state.A[0] = 0x2000;
		state.A[1] = 0x3000;
		state.D[0] = 0x89AB_CDEF;
		bus.WriteLong(0x2000, 0x8000_1234);
		bus.WriteLong(0x2004, 0x0000_0000);
		bus.WriteLong(0x3000, 0x5555_5555);
		bus.WriteLong(0x3004, 0x5555_5555);
	}
	private static void SetupMoveDisplacementToDataParityState(M68kCpuState state, TestBus bus)
	{
		state.StatusRegister = M68kCpuState.Supervisor |
			M68kCpuState.Extend |
			M68kCpuState.Zero |
			M68kCpuState.Overflow |
			M68kCpuState.Carry;
		state.A[0] = 0x2000;
		state.A[6] = 0x2000;
		state.D[1] = 0x89AB_CDEF;
		bus.WriteLong(0x2000, 0x8000_1234);
		bus.WriteLong(0x2004, 0x0000_0000);
	}
	private static void SetupBranchParityState(M68kCpuState state, TestBus bus)
	{
		state.D[0] = 4;
		state.A[4] = 0x2400;
		state.A[6] = 0x2000;
		Write(bus.Memory, 0x2002, 0x00, 0x7F);
		Write(bus.Memory, 0x2400, 0x40, 0x00);
	}
	private static void ExecuteBoth(M68kInterpreter scalar, M68kInterpreter planned, int instructions)
	{
		for (var i = 0; i < instructions; i++)
		{
			scalar.ExecuteInstruction();
			planned.ExecuteInstruction();
		}
	}
	private static void AssertParity(ParityRun scalar, ParityRun planned)
	{
		Assert.Equal(scalar.Cpu.State.ProgramCounter, planned.Cpu.State.ProgramCounter);
		Assert.Equal(scalar.Cpu.State.Cycles, planned.Cpu.State.Cycles);
		Assert.Equal(scalar.Cpu.State.StatusRegister, planned.Cpu.State.StatusRegister);
		Assert.Equal(scalar.Cpu.State.LastOpcode, planned.Cpu.State.LastOpcode);
		Assert.Equal(scalar.Cpu.State.LastInstructionProgramCounter, planned.Cpu.State.LastInstructionProgramCounter);
		Assert.Equal(scalar.Cpu.State.D, planned.Cpu.State.D);
		Assert.Equal(scalar.Cpu.State.A, planned.Cpu.State.A);
		for (var address = 0x1000; address < 0x3100; address++)
		{
			Assert.Equal(scalar.Bus.Memory[address], planned.Bus.Memory[address]);
		}
	}
	private static void Write(byte[] memory, int address, params byte[] data)
	{
		Array.Copy(data, 0, memory, address, data.Length);
	}
	private static ushort ReadWord(byte[] memory, int address)
		=> (ushort)((memory[address] << 8) | memory[address + 1]);
	private static uint ReadLong(byte[] memory, int address)
		=> ((uint)memory[address] << 24) |
			((uint)memory[address + 1] << 16) |
			((uint)memory[address + 2] << 8) |
			memory[address + 3];
	private static ushort ReadBigEndianUInt16(byte[] data, int offset, string description)
	{
	_ = description;
	return BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2));
	}
	private static uint ReadBigEndianUInt32(byte[] data, int offset, string description)
	{
	_ = description;
	return BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
	}
	private enum TestAccessSize
	{
		Byte,
		Word,
		Long
	}
	private sealed record ParityRun(M68kInterpreter Cpu, TestBus Bus);
	private readonly struct ExactCpuDataTestAccess : IM68kCpuDataAccess<ExactCpuDataTestBus, ExactCpuDataTestAccess>
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			public static byte ReadByte(ExactCpuDataTestBus bus, uint address, ref long cycle)
				=> bus.TryReadExactCpuDataByte(address, ref cycle, out var value)
					? value
					: ReadByteFallback(bus, address, ref cycle);
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			public static ushort ReadWord(ExactCpuDataTestBus bus, uint address, ref long cycle)
				=> bus.TryReadExactCpuDataWord(address, ref cycle, out var value)
					? value
					: ReadWordFallback(bus, address, ref cycle);
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			public static uint ReadLong(ExactCpuDataTestBus bus, uint address, ref long cycle)
				=> bus.TryReadExactCpuDataLong(address, ref cycle, out var value)
					? value
					: ReadLongFallback(bus, address, ref cycle);
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			public static void WriteByte(ExactCpuDataTestBus bus, uint address, byte value, ref long cycle)
			{
				if (!bus.TryWriteExactCpuDataByte(address, value, ref cycle))
				{
					WriteByteFallback(bus, address, value, ref cycle);
				}
			}
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			public static void WriteTasByte(ExactCpuDataTestBus bus, uint address, byte value, ref long cycle)
				=> WriteByte(bus, address, value, ref cycle);
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			public static void WriteWord(ExactCpuDataTestBus bus, uint address, ushort value, ref long cycle)
			{
				if (!bus.TryWriteExactCpuDataWord(address, value, ref cycle))
				{
					WriteWordFallback(bus, address, value, ref cycle);
				}
			}
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			public static void WriteLong(ExactCpuDataTestBus bus, uint address, uint value, ref long cycle)
			{
				if (!bus.TryWriteExactCpuDataLong(address, value, ref cycle))
				{
					WriteLongFallback(bus, address, value, ref cycle);
				}
			}
			[MethodImpl(MethodImplOptions.NoInlining)]
			private static byte ReadByteFallback(ExactCpuDataTestBus bus, uint address, ref long cycle)
				=> bus.ReadByte(address, ref cycle, M68kBusAccessKind.CpuDataRead);
			[MethodImpl(MethodImplOptions.NoInlining)]
			private static ushort ReadWordFallback(ExactCpuDataTestBus bus, uint address, ref long cycle)
				=> bus.ReadWord(address, ref cycle, M68kBusAccessKind.CpuDataRead);
			[MethodImpl(MethodImplOptions.NoInlining)]
			private static uint ReadLongFallback(ExactCpuDataTestBus bus, uint address, ref long cycle)
				=> bus.ReadLong(address, ref cycle, M68kBusAccessKind.CpuDataRead);
			[MethodImpl(MethodImplOptions.NoInlining)]
			private static void WriteByteFallback(ExactCpuDataTestBus bus, uint address, byte value, ref long cycle)
				=> bus.WriteByte(address, value, ref cycle, M68kBusAccessKind.CpuDataWrite);
			[MethodImpl(MethodImplOptions.NoInlining)]
			private static void WriteWordFallback(ExactCpuDataTestBus bus, uint address, ushort value, ref long cycle)
				=> bus.WriteWord(address, value, ref cycle, M68kBusAccessKind.CpuDataWrite);
			[MethodImpl(MethodImplOptions.NoInlining)]
			private static void WriteLongFallback(ExactCpuDataTestBus bus, uint address, uint value, ref long cycle)
				=> bus.WriteLong(address, value, ref cycle, M68kBusAccessKind.CpuDataWrite);
		}
	private sealed class ExactCpuDataTestBus : IM68kBus
		{
			public byte[] Memory { get; } = new byte[0x0100_0000];
			public int ExactReadLongCount { get; private set; }
			public int ExactWriteLongCount { get; private set; }
			public int GenericDataReadCount { get; private set; }
			public int GenericDataWriteCount { get; private set; }
			public byte ReadByte(uint address, ref long cycle, M68kBusAccessKind accessKind)
			{
				RecordGenericAccess(accessKind, isWrite: false);
				cycle += 2;
				return Memory[address];
			}
			public ushort ReadWord(uint address, ref long cycle, M68kBusAccessKind accessKind)
			{
				RecordGenericAccess(accessKind, isWrite: false);
				cycle += 4;
				return (ushort)((Memory[address] << 8) | Memory[address + 1]);
			}
			public uint ReadLong(uint address, ref long cycle, M68kBusAccessKind accessKind)
			{
				RecordGenericAccess(accessKind, isWrite: false);
				cycle += 8;
				return ReadLongValue(address);
			}
			public void WriteByte(uint address, byte value, ref long cycle, M68kBusAccessKind accessKind)
			{
				RecordGenericAccess(accessKind, isWrite: true);
				Memory[address] = value;
				cycle += 2;
			}
			public void WriteWord(uint address, ushort value, ref long cycle, M68kBusAccessKind accessKind)
			{
				RecordGenericAccess(accessKind, isWrite: true);
				Memory[address] = (byte)(value >> 8);
				Memory[address + 1] = (byte)value;
				cycle += 4;
			}
			public void WriteLong(uint address, uint value, ref long cycle, M68kBusAccessKind accessKind)
			{
				RecordGenericAccess(accessKind, isWrite: true);
				WriteLongValue(address, value);
				cycle += 8;
			}
			public bool HasHostTrapStub(uint address)
			{
				_ = address;
				return false;
			}
			public bool TryInvokeHostTrap(uint instructionProgramCounter, ushort trapId, M68kCpuState state)
			{
				_ = instructionProgramCounter;
				_ = trapId;
				_ = state;
				return false;
			}
			public void ResetExternalDevices(long cycle)
			{
				_ = cycle;
			}
			public bool TryReadExactCpuDataByte(uint address, ref long cycle, out byte value)
			{
				cycle += 2;
				value = Memory[address];
				return true;
			}
			public bool TryReadExactCpuDataWord(uint address, ref long cycle, out ushort value)
			{
				cycle += 4;
				value = (ushort)((Memory[address] << 8) | Memory[address + 1]);
				return true;
			}
			public bool TryReadExactCpuDataLong(uint address, ref long cycle, out uint value)
			{
				ExactReadLongCount++;
				cycle += 8;
				value = ReadLongValue(address);
				return true;
			}
			public bool TryWriteExactCpuDataByte(uint address, byte value, ref long cycle)
			{
				Memory[address] = value;
				cycle += 2;
				return true;
			}
			public bool TryWriteExactCpuDataWord(uint address, ushort value, ref long cycle)
			{
				Memory[address] = (byte)(value >> 8);
				Memory[address + 1] = (byte)value;
				cycle += 4;
				return true;
			}
			public bool TryWriteExactCpuDataLong(uint address, uint value, ref long cycle)
			{
				ExactWriteLongCount++;
				WriteLongValue(address, value);
				cycle += 8;
				return true;
			}
			private void RecordGenericAccess(M68kBusAccessKind accessKind, bool isWrite)
			{
				if (accessKind == M68kBusAccessKind.CpuDataRead)
				{
					GenericDataReadCount++;
				}
				else if (accessKind == M68kBusAccessKind.CpuDataWrite)
				{
					GenericDataWriteCount++;
				}
				_ = isWrite;
			}
			private uint ReadLongValue(uint address)
				=> ((uint)Memory[address] << 24) |
					((uint)Memory[address + 1] << 16) |
					((uint)Memory[address + 2] << 8) |
					Memory[address + 3];
			private void WriteLongValue(uint address, uint value)
			{
				Memory[address] = (byte)(value >> 24);
				Memory[address + 1] = (byte)(value >> 16);
				Memory[address + 2] = (byte)(value >> 8);
				Memory[address + 3] = (byte)value;
			}
		}
	private sealed class TestBus : IM68kBus, IM68kCodeReader
	{
		public byte[] Memory { get; } = new byte[0x0100_0000];
		public List<(uint Address, byte Value, long Cycle)> Writes { get; } = new();
		public List<(uint Address, M68kBusAccessKind Kind, TestAccessSize Size, bool IsWrite, long Cycle)> Accesses { get; } = new();
		public int ExternalResetCount { get; private set; }
		public byte ReadByte(uint address, ref long cycle, M68kBusAccessKind accessKind)
		{
			Accesses.Add((address, accessKind, TestAccessSize.Byte, false, cycle));
			return Memory[address];
		}
		public ushort ReadWord(uint address, ref long cycle, M68kBusAccessKind accessKind)
		{
			Accesses.Add((address, accessKind, TestAccessSize.Word, false, cycle));
			return (ushort)((Memory[address] << 8) | Memory[address + 1]);
		}
		public uint ReadLong(uint address, ref long cycle, M68kBusAccessKind accessKind)
		{
			Accesses.Add((address, accessKind, TestAccessSize.Long, false, cycle));
			return ((uint)Memory[address] << 24) |
				((uint)Memory[address + 1] << 16) |
				((uint)Memory[address + 2] << 8) |
				Memory[address + 3];
		}
		public void WriteByte(uint address, byte value, ref long cycle, M68kBusAccessKind accessKind)
		{
			Accesses.Add((address, accessKind, TestAccessSize.Byte, true, cycle));
			Memory[address] = value;
			Writes.Add((address, value, cycle));
		}
		public void WriteWord(uint address, ushort value, ref long cycle, M68kBusAccessKind accessKind)
		{
			Accesses.Add((address, accessKind, TestAccessSize.Word, true, cycle));
			Memory[address] = (byte)(value >> 8);
			Memory[address + 1] = (byte)value;
			Writes.Add((address, (byte)(value >> 8), cycle));
			Writes.Add((address + 1, (byte)value, cycle));
		}
		public void WriteLong(uint address, uint value, ref long cycle, M68kBusAccessKind accessKind)
		{
			Accesses.Add((address, accessKind, TestAccessSize.Long, true, cycle));
			Memory[address] = (byte)(value >> 24);
			Memory[address + 1] = (byte)(value >> 16);
			Memory[address + 2] = (byte)(value >> 8);
			Memory[address + 3] = (byte)value;
			Writes.Add((address, (byte)(value >> 24), cycle));
			Writes.Add((address + 1, (byte)(value >> 16), cycle));
			Writes.Add((address + 2, (byte)(value >> 8), cycle));
			Writes.Add((address + 3, (byte)value, cycle));
		}
		public void WriteLongDescending(uint address, uint value, ref long cycle, M68kBusAccessKind accessKind)
			=> WriteLong(address, value, ref cycle, accessKind);
		public uint ReadLongDescending(uint address, ref long cycle, M68kBusAccessKind accessKind)
			=> ReadLong(address, ref cycle, accessKind);
		public bool HasHostTrapStub(uint address)
		{
			_ = address;
			return false;
		}
		public ushort ReadHostWord(uint address)
			=> (ushort)((Memory[address] << 8) | Memory[address + 1]);
		public bool TryInvokeHostTrap(uint instructionProgramCounter, ushort trapId, M68kCpuState state)
		{
			_ = instructionProgramCounter;
			_ = trapId;
			_ = state;
			return false;
		}
		public void ResetExternalDevices(long cycle)
		{
			_ = cycle;
			ExternalResetCount++;
		}
		public void WriteLong(uint address, uint value)
		{
			Memory[address] = (byte)(value >> 24);
			Memory[address + 1] = (byte)(value >> 16);
			Memory[address + 2] = (byte)(value >> 8);
			Memory[address + 3] = (byte)value;
		}
	}
	private sealed class InstructionFetchWindowBus : IM68kBus, IM68kInstructionFetchWindowBus
	{
		private readonly uint[] _generation = { 1u };
		public byte[] Memory { get; } = new byte[0x0100_0000];
		public int WindowRequests { get; private set; }
		public int WindowCommits { get; private set; }
		public int GenericInstructionFetchWordReads { get; private set; }
		public bool TryGetInstructionFetchWindow(uint address, out M68kInstructionFetchWindow window)
		{
			WindowRequests++;
			window = new M68kInstructionFetchWindow(
				Memory,
				(int)address,
				address,
				address + 0x100,
				0xFFFF_FFFF,
				0,
				_generation,
				_generation[0]);
			return true;
		}
		public void CommitInstructionFetchWindowWord(
			in M68kInstructionFetchWindow window,
			uint address,
			ref long cycle,
			M68kInstructionFetchPublicationPhase publicationPhase = M68kInstructionFetchPublicationPhase.Required,
			long retirementFloor = long.MinValue,
			in M68kInstructionFetchPublicationContext publicationContext = default)
		{
			_ = window;
			_ = address;
			_ = publicationPhase;
			_ = retirementFloor;
			_ = publicationContext;
			WindowCommits++;
			cycle += 2;
		}
		public byte ReadByte(uint address, ref long cycle, M68kBusAccessKind accessKind)
		{
			_ = accessKind;
			cycle += 2;
			return Memory[address];
		}
		public ushort ReadWord(uint address, ref long cycle, M68kBusAccessKind accessKind)
		{
			if (accessKind == M68kBusAccessKind.CpuInstructionFetch)
			{
				GenericInstructionFetchWordReads++;
			}
			cycle += 2;
			return (ushort)((Memory[address] << 8) | Memory[address + 1]);
		}
		public uint ReadLong(uint address, ref long cycle, M68kBusAccessKind accessKind)
		{
			_ = accessKind;
			cycle += 4;
			return ((uint)Memory[address] << 24) |
				((uint)Memory[address + 1] << 16) |
				((uint)Memory[address + 2] << 8) |
				Memory[address + 3];
		}
		public void WriteByte(uint address, byte value, ref long cycle, M68kBusAccessKind accessKind)
		{
			_ = accessKind;
			Memory[address] = value;
			cycle += 2;
		}
		public void WriteWord(uint address, ushort value, ref long cycle, M68kBusAccessKind accessKind)
		{
			_ = accessKind;
			Memory[address] = (byte)(value >> 8);
			Memory[address + 1] = (byte)value;
			cycle += 2;
		}
		public void WriteLong(uint address, uint value, ref long cycle, M68kBusAccessKind accessKind)
		{
			_ = accessKind;
			Memory[address] = (byte)(value >> 24);
			Memory[address + 1] = (byte)(value >> 16);
			Memory[address + 2] = (byte)(value >> 8);
			Memory[address + 3] = (byte)value;
			cycle += 4;
		}
		public bool HasHostTrapStub(uint address)
		{
			_ = address;
			return false;
		}
		public bool TryInvokeHostTrap(uint instructionProgramCounter, ushort trapId, M68kCpuState state)
		{
			_ = instructionProgramCounter;
			_ = trapId;
			_ = state;
			return false;
		}
		public void ResetExternalDevices(long cycle)
		{
			_ = cycle;
		}
	}
	private sealed class DeferredRetirementBus :
		IM68kBus,
		IM68kInstructionFetchWindowBus,
		IM68kDeferredCpuInstructionTiming
	{
		private readonly uint[] _generation = { 1u };
		private bool _batchExecutionStarted;
		public byte[] Memory { get; } = new byte[0x0100_0000];
		public int BeginInstructionTimingCalls { get; private set; }
		public int FlushInstructionTimingCalls { get; private set; }
		public int CompletedBatchInstructions { get; private set; }
		public bool IsDeferredCpuBusBatchActive { get; private set; }
		public bool IsInternalNoBusWindowEnabled => false;
		public bool RequiresControlFlowBatchBoundary => false;
		public bool TryGetInstructionFetchWindow(uint address, out M68kInstructionFetchWindow window)
		{
			window = new M68kInstructionFetchWindow(
				Memory,
				(int)address,
				address,
				address + 0x100,
				0xFFFF_FFFF,
				0,
				_generation,
				_generation[0]);
			return true;
		}
		public void CommitInstructionFetchWindowWord(
			in M68kInstructionFetchWindow window,
			uint address,
			ref long cycle,
			M68kInstructionFetchPublicationPhase publicationPhase = M68kInstructionFetchPublicationPhase.Required,
			long retirementFloor = long.MinValue,
			in M68kInstructionFetchPublicationContext publicationContext = default)
		{
			_ = window;
			_ = address;
			_ = publicationPhase;
			_ = retirementFloor;
			_ = publicationContext;
			cycle += 2;
			if (_batchExecutionStarted)
			{
				IsDeferredCpuBusBatchActive = false;
			}
		}
		public void BeginDeferredCpuInstructionTiming(long cycle)
		{
			_ = cycle;
			BeginInstructionTimingCalls++;
		}
		public void FlushDeferredCpuInstructionTiming(ref long cycle)
		{
			FlushInstructionTimingCalls++;
			cycle += 3;
		}
		public bool IsDeferredCpuBusBatchEligibleInstructionFetchWindow(
			in M68kInstructionFetchWindow window)
		{
			_ = window;
			return true;
		}
		public ulong CaptureDeferredCpuInstructionFetchTimingToken() => 0;
		public bool CanContinueDeferredCpuBusBatch(
			long virtualRetireCycle,
			long batchTargetCycle,
			ulong timingDependencyToken,
			out long projectedRetireCycle)
		{
			_ = batchTargetCycle;
			_ = timingDependencyToken;
			projectedRetireCycle = virtualRetireCycle;
			return false;
		}
		public bool TryTrimDeferredCpuInstructionFetchSuffix(
			ulong requiredThroughToken,
			out M68kDeferredCpuTrimmedInstructionFetch trimmedFetch)
		{
			_ = requiredThroughToken;
			trimmedFetch = default;
			return false;
		}
		public bool TryBeginDeferredCpuBusBatch(
			M68kCpuState state,
			long currentCycle,
			long? targetCycle,
			bool allowChipInstructionFetchEpoch,
			uint chipInstructionFetchPreflightAddress,
			long chipInstructionFetchPreflightCycle,
			out long batchTargetCycle,
			out M68kTraceBatchWakeSource wakeSource)
		{
			_ = state;
			_ = targetCycle;
			_ = allowChipInstructionFetchEpoch;
			_ = chipInstructionFetchPreflightAddress;
			_ = chipInstructionFetchPreflightCycle;
			batchTargetCycle = currentCycle + 100;
			wakeSource = M68kTraceBatchWakeSource.Unknown;
			IsDeferredCpuBusBatchActive = true;
			return true;
		}
		public void BeginDeferredCpuBusBatchExecution()
		{
			_batchExecutionStarted = true;
		}
		public void CompleteDeferredCpuBusBatchExecution(
			int instructionCount,
			int skippedInstructionFlushCount)
		{
			_ = skippedInstructionFlushCount;
			CompletedBatchInstructions += instructionCount;
		}
		public M68kDeferredCpuBusCheckpoint SynchronizeDeferredCpuBusBatchTiming(
			ref long cycle,
			in M68kDeferredCpuBusCheckpointRequest request)
		{
			_ = request;
			return new M68kDeferredCpuBusCheckpoint(
				cycle,
				cycle,
				cycle,
				-1,
				-1,
				0);
		}
		public void EndDeferredCpuBusBatch(
			ref long cycle,
			M68kDeferredCpuBusBatchExitReason reason)
		{
			_ = cycle;
			_ = reason;
			IsDeferredCpuBusBatchActive = false;
		}
		public bool TryAdvanceInternalNoBusWindow(
			M68kCpuState state,
			long currentCycle,
			int cycles,
			M68kInternalNoBusWindowKind kind)
		{
			_ = state;
			_ = currentCycle;
			_ = cycles;
			_ = kind;
			return false;
		}
		public byte ReadByte(uint address, ref long cycle, M68kBusAccessKind accessKind)
		{
			_ = accessKind;
			cycle += 2;
			return Memory[address];
		}
		public ushort ReadWord(uint address, ref long cycle, M68kBusAccessKind accessKind)
		{
			_ = accessKind;
			cycle += 2;
			return (ushort)((Memory[address] << 8) | Memory[address + 1]);
		}
		public uint ReadLong(uint address, ref long cycle, M68kBusAccessKind accessKind)
		{
			_ = accessKind;
			cycle += 4;
			return ((uint)Memory[address] << 24) |
				((uint)Memory[address + 1] << 16) |
				((uint)Memory[address + 2] << 8) |
				Memory[address + 3];
		}
		public void WriteByte(uint address, byte value, ref long cycle, M68kBusAccessKind accessKind)
		{
			_ = accessKind;
			Memory[address] = value;
			cycle += 2;
		}
		public void WriteWord(uint address, ushort value, ref long cycle, M68kBusAccessKind accessKind)
		{
			_ = accessKind;
			Memory[address] = (byte)(value >> 8);
			Memory[address + 1] = (byte)value;
			cycle += 2;
		}
		public void WriteLong(uint address, uint value, ref long cycle, M68kBusAccessKind accessKind)
		{
			_ = accessKind;
			Memory[address] = (byte)(value >> 24);
			Memory[address + 1] = (byte)(value >> 16);
			Memory[address + 2] = (byte)(value >> 8);
			Memory[address + 3] = (byte)value;
			cycle += 4;
		}
		public bool HasHostTrapStub(uint address)
		{
			_ = address;
			return false;
		}
		public bool TryInvokeHostTrap(uint instructionProgramCounter, ushort trapId, M68kCpuState state)
		{
			_ = instructionProgramCounter;
			_ = trapId;
			_ = state;
			return false;
		}
		public void ResetExternalDevices(long cycle)
		{
			_ = cycle;
		}
	}
	private sealed class BusAccessBatchBoundary :
		IM68kInstructionBoundary,
		IM68kBusAccessTraceBatchBoundary,
		IM68kPureCpuTraceBatchBoundary
	{
		private M68kCpuState? _state;
		public int BeforeInstructionCalls { get; private set; }
		public int AfterInstructionCalls { get; private set; }
		public int BusAccessBatchCalls { get; private set; }
		public int BusAccessBatchInstructions { get; private set; }
		public int PureCpuBatchCalls { get; private set; }
		public int PureCpuBatchInstructions { get; private set; }
		public uint AfterBatchProgramCounter { get; private set; }
		public long AfterBatchCycles { get; private set; }
		public ushort AfterBatchLastOpcode { get; private set; }
		public uint AfterBatchLastInstructionProgramCounter { get; private set; }
		public bool BeforeInstruction()
		{
			BeforeInstructionCalls++;
			return true;
		}
		public void AfterInstruction(long previousCycle, long currentCycle)
		{
			_ = previousCycle;
			_ = currentCycle;
			AfterInstructionCalls++;
		}
		public bool TryBeginBusAccessTraceBatch(
			M68kCpuState state,
			long targetCycle,
			out long batchTargetCycle)
		{
			_state = state;
			batchTargetCycle = targetCycle;
			return BeforeInstruction();
		}
		public void AfterBusAccessTraceBatch(long previousCycle, long currentCycle, int instructionCount)
		{
			_ = previousCycle;
			_ = currentCycle;
			BusAccessBatchCalls++;
			BusAccessBatchInstructions += instructionCount;
			var state = Assert.IsType<M68kCpuState>(_state);
			AfterBatchProgramCounter = state.ProgramCounter;
			AfterBatchCycles = state.Cycles;
			AfterBatchLastOpcode = state.LastOpcode;
			AfterBatchLastInstructionProgramCounter = state.LastInstructionProgramCounter;
		}
		public bool TryBeginPureCpuTraceBatch(
			M68kCpuState state,
			long targetCycle,
			out long batchTargetCycle)
		{
			_state = state;
			batchTargetCycle = targetCycle;
			return BeforeInstruction();
		}
		public void AfterPureCpuTraceBatch(long previousCycle, long currentCycle, int instructionCount)
		{
			_ = previousCycle;
			_ = currentCycle;
			PureCpuBatchCalls++;
			PureCpuBatchInstructions += instructionCount;
			var state = Assert.IsType<M68kCpuState>(_state);
			AfterBatchProgramCounter = state.ProgramCounter;
			AfterBatchCycles = state.Cycles;
			AfterBatchLastOpcode = state.LastOpcode;
			AfterBatchLastInstructionProgramCounter = state.LastInstructionProgramCounter;
		}
	}
	private class CycleCountingBus :
		IM68kBus,
		IM68kCpuBusPhaseTrace,
		IM68kFixedPlanRunBus,
		IM68kFastMemoryBus
	{
		private const int AccessCycles = 2;
		public byte[] Memory { get; } = new byte[0x0100_0000];
		public List<(uint Address, long Cycle)> InstructionFetchCycles { get; } = new();
		public List<(uint Address, long Cycle)> DataReadCycles { get; } = new();
		public List<M68kCpuBusPhase> CpuBusPhases { get; } = new();
		public uint? DelayedInstructionFetchAddress { get; init; }
		public int DelayedInstructionFetchOccurrence { get; init; } = 1;
		public int DelayedInstructionFetchCycles { get; init; }
		public uint? DelayedWordReadAddress { get; init; }
		public int DelayedWordReadCycles { get; init; }
		public uint? ThrowingDataWordReadAddress { get; init; }
		public uint? DelayedWordWriteAddress { get; init; }
		public int DelayedWordWriteCycles { get; init; }
		public bool ZeroWaitDataWordAccess { get; init; }
		public int DataByteReadDelayCycles { get; init; }
		public int LongwordReadCycles { get; init; } = AccessCycles * 2;
		public int LongwordWriteCycles { get; init; } = AccessCycles * 2;
		public uint? ThrowingInstructionFetchAddress { get; init; }
		public bool ZeroWaitInstructionFetch { get; init; }
		public bool FastInstructionFetchBusTail { get; init; }
		public bool FixedPlanRunEnabled { get; init; }
		public bool FastMemoryEnabled { get; init; }
		public uint? RejectedFastReadAddress { get; set; }
		public uint? RejectedFastWriteAddress { get; set; }
		public int FastLongReadCalls { get; private set; }
		public int FastLongWriteCalls { get; private set; }
		public List<(uint Address, bool IsWrite)> FastLongAccesses { get; } = new();
		public uint FixedPlanWindowStart { get; init; }
		public uint FixedPlanWindowEndExclusive { get; init; }
		public int FixedPlanWindowRequests { get; private set; }
		private readonly uint[] _fixedPlanWindowGeneration = [1];
		private int _matchingInstructionFetchCount;
		public bool CpuBusPhaseTracingEnabled => true;
		public void RecordCpuBusPhase(in M68kCpuBusPhase phase)
		{
			CpuBusPhases.Add(phase);
		}
		public byte ReadByte(uint address, ref long cycle, M68kBusAccessKind accessKind)
		{
			var value = Memory[address];
			cycle += accessKind == M68kBusAccessKind.CpuInstructionFetch && ZeroWaitInstructionFetch
				? 0
				: AccessCycles;
			if (accessKind == M68kBusAccessKind.CpuDataRead) cycle += DataByteReadDelayCycles;
			return value;
		}
		public ushort ReadWord(uint address, ref long cycle, M68kBusAccessKind accessKind)
		{
			if (accessKind == M68kBusAccessKind.CpuInstructionFetch &&
				ThrowingInstructionFetchAddress == address)
			{
				throw new InvalidOperationException($"Injected instruction-fetch failure at 0x{address:X8}.");
			}

			var value = (ushort)((Memory[address] << 8) | Memory[address + 1]);
			if (accessKind == M68kBusAccessKind.CpuInstructionFetch)
			{
				if (DelayedInstructionFetchAddress == address &&
					++_matchingInstructionFetchCount == DelayedInstructionFetchOccurrence)
				{
					cycle += DelayedInstructionFetchCycles;
				}
				InstructionFetchCycles.Add((address, cycle));
			}
			else if (accessKind == M68kBusAccessKind.CpuDataRead)
			{
				if (ThrowingDataWordReadAddress == address)
					throw new InvalidOperationException($"Injected data-word read failure at 0x{address:X8}.");
				if (DelayedWordReadAddress == address)
				{
					cycle += DelayedWordReadCycles;
				}
				DataReadCycles.Add((address, cycle));
			}
			cycle += (accessKind == M68kBusAccessKind.CpuInstructionFetch && ZeroWaitInstructionFetch) ||
				(accessKind == M68kBusAccessKind.CpuDataRead && ZeroWaitDataWordAccess)
				? 0
				: AccessCycles;
			return value;
		}
		public uint ReadLong(uint address, ref long cycle, M68kBusAccessKind accessKind)
		{
			var value = ((uint)Memory[address] << 24) |
				((uint)Memory[address + 1] << 16) |
				((uint)Memory[address + 2] << 8) |
				Memory[address + 3];
			cycle += LongwordReadCycles;
			return value;
		}
		public void WriteByte(uint address, byte value, ref long cycle, M68kBusAccessKind accessKind)
		{
			Memory[address] = value;
			cycle += AccessCycles;
		}
		public void WriteWord(uint address, ushort value, ref long cycle, M68kBusAccessKind accessKind)
		{
			WriteWordRaw(address, value);
			if (DelayedWordWriteAddress == address)
				cycle += DelayedWordWriteCycles;
			if (!ZeroWaitDataWordAccess)
				cycle += AccessCycles;
		}
		public void WriteLong(uint address, uint value, ref long cycle, M68kBusAccessKind accessKind)
		{
			Memory[address] = (byte)(value >> 24);
			Memory[address + 1] = (byte)(value >> 16);
			Memory[address + 2] = (byte)(value >> 8);
			Memory[address + 3] = (byte)value;
			cycle += LongwordWriteCycles;
		}
		public bool HasHostTrapStub(uint address)
		{
			_ = address;
			return false;
		}
		public bool TryInvokeHostTrap(uint instructionProgramCounter, ushort trapId, M68kCpuState state)
		{
			_ = instructionProgramCounter;
			_ = trapId;
			_ = state;
			return false;
		}
		public void ResetExternalDevices(long cycle)
		{
			_ = cycle;
		}

		public bool TryReadFastByte(uint address, M68kBusAccessKind accessKind, out byte value)
		{
			if (!FastMemoryEnabled || accessKind != M68kBusAccessKind.CpuDataRead)
			{
				value = 0;
				return false;
			}

			value = Memory[address];
			return true;
		}
		public bool TryReadFastWord(uint address, M68kBusAccessKind accessKind, out ushort value)
		{
			if (!FastMemoryEnabled || accessKind != M68kBusAccessKind.CpuDataRead || (address & 1) != 0)
			{
				value = 0;
				return false;
			}

			value = (ushort)((Memory[address] << 8) | Memory[address + 1]);
			return true;
		}
		public bool TryReadFastLong(uint address, M68kBusAccessKind accessKind, out uint value)
		{
			FastLongReadCalls++;
			if (!FastMemoryEnabled || accessKind != M68kBusAccessKind.CpuDataRead ||
				(address & 1) != 0 || RejectedFastReadAddress == address)
			{
				value = 0;
				return false;
			}

			value = ReadLongRaw(Memory, address);
			FastLongAccesses.Add((address, false));
			return true;
		}
		public bool TryWriteFastByte(uint address, byte value, M68kBusAccessKind accessKind)
		{
			if (!FastMemoryEnabled || accessKind != M68kBusAccessKind.CpuDataWrite)
			{
				return false;
			}

			Memory[address] = value;
			return true;
		}
		public bool TryWriteFastWord(uint address, ushort value, M68kBusAccessKind accessKind)
		{
			if (!FastMemoryEnabled || accessKind != M68kBusAccessKind.CpuDataWrite || (address & 1) != 0)
			{
				return false;
			}

			WriteWordRaw(address, value);
			return true;
		}
		public bool TryWriteFastLong(uint address, uint value, M68kBusAccessKind accessKind)
		{
			FastLongWriteCalls++;
			if (!FastMemoryEnabled || accessKind != M68kBusAccessKind.CpuDataWrite ||
				(address & 1) != 0 || RejectedFastWriteAddress == address)
			{
				return false;
			}

			WriteLongRaw(Memory, address, value);
			FastLongAccesses.Add((address, true));
			return true;
		}
		public bool TryGetFixedPlanRunWindow(uint address, out M68kFixedPlanRunWindow window)
		{
			if (!FixedPlanRunEnabled ||
				address < FixedPlanWindowStart ||
				address >= FixedPlanWindowEndExclusive)
			{
				window = default;
				return false;
			}

			FixedPlanWindowRequests++;
			var fetchWindow = new M68kInstructionFetchWindow(
				Memory,
				checked((int)FixedPlanWindowStart),
				FixedPlanWindowStart,
				FixedPlanWindowEndExclusive,
				0x00FF_FFFF,
				busTag: 1,
				_fixedPlanWindowGeneration,
				_fixedPlanWindowGeneration[0]);
			window = new M68kFixedPlanRunWindow(
				in fetchWindow,
				readyCycleOffset: ZeroWaitInstructionFetch ? 0 : AccessCycles,
				nextBusCycleOffset: FastInstructionFetchBusTail ? 4 : ZeroWaitInstructionFetch ? 0 : AccessCycles,
				deferredBatchEligible: false);
			return true;
		}
		public void AdvanceFixedPlanWindowGeneration()
		{
			_fixedPlanWindowGeneration[0]++;
		}
		public void WriteWordRaw(uint address, ushort value)
		{
			Memory[address] = (byte)(value >> 8);
			Memory[address + 1] = (byte)value;
		}
	}

	[Theory]
	[InlineData(0, 0, 0)]
	[InlineData(1, 0x80, 0)]
	[InlineData(-1, 0x7F, 6)]
	[InlineData(-32768, 0xFF, 12)]
	[InlineData(32767, 0, 18)]
	public void TestByteDisplacementPreservesReadsPrefetchFlagsAndInterruptSamples(
		int displacement, int value, int fetchDelay)
	{
		foreach (var register in new[] { 0, 5, 7 })
		foreach (var dispatch in new[] { M68kOpcodePlanDispatch.KindTable, M68kOpcodePlanDispatch.PackedPlan })
		{
			var scalarBus = new CycleCountingBus { DelayedInstructionFetchAddress = 0x1004, DelayedInstructionFetchCycles = fetchDelay, DataByteReadDelayCycles = fetchDelay };
			var plannedBus = new CycleCountingBus { DelayedInstructionFetchAddress = 0x1004, DelayedInstructionFetchCycles = fetchDelay, DataByteReadDelayCycles = fetchDelay };
			var program = Words(0x7001, (ushort)(0x4A28 | register), unchecked((ushort)displacement), 0x67FA, 0x4E71, 0x4E71, 0x4E71, 0x4E71);
			Write(scalarBus.Memory, 0x1000, program);
			Write(plannedBus.Memory, 0x1000, program);
			using var scalar = CreateCycleParityCpu(scalarBus, false);
			using var planned = CreateCycleParityCpu(plannedBus, true, dispatch);
			scalar.State.A[register] = planned.State.A[register] = 0x20000;
			scalar.State.StatusRegister = planned.State.StatusRegister = M68kCpuState.ResetStatusRegister | M68kCpuState.Extend | M68kCpuState.Carry | M68kCpuState.Overflow;
			var address = (uint)(0x20000 + displacement);
			scalarBus.Memory[address] = plannedBus.Memory[address] = (byte)value;
			for (var instruction = 0; instruction < 7; instruction++)
			{
				scalar.ExecuteInstruction();
				planned.ExecuteInstruction();
				AssertCycleParity(scalar, scalarBus, planned, plannedBus);
				AssertCachedRunParity(scalar, planned);
				if (instruction == 0)
				{
					// MOVEQ cleared C/V; set them again so TST must clear them.
					scalar.State.StatusRegister |= M68kCpuState.Carry | M68kCpuState.Overflow;
					planned.State.StatusRegister |= M68kCpuState.Carry | M68kCpuState.Overflow;
				}
				if (instruction == 1)
				{
					Assert.Equal(value == 0, planned.State.GetFlag(M68kCpuState.Zero));
					Assert.Equal((value & 0x80) != 0, planned.State.GetFlag(M68kCpuState.Negative));
					Assert.True(planned.State.GetFlag(M68kCpuState.Extend));
					Assert.False(planned.State.GetFlag(M68kCpuState.Carry));
					Assert.False(planned.State.GetFlag(M68kCpuState.Overflow));
				}
				// A live read must observe the changed byte on the next loop turn.
				if (instruction == 3) scalarBus.Memory[address] = plannedBus.Memory[address] = 0x80;
			}
			Assert.Equal(0x20000u, planned.State.A[register]);
		}
	}

	private sealed class M68000CycleCountingBus : CycleCountingBus, IM68000BusCycleTiming
	{
		public int M68000BusCycleStartDelay => 2;

		public bool RequiresExactM68000PipelineFallback => false;

		public M68000BusAccessTiming GetM68000BusAccessTiming(
			uint address,
			M68kOperandSize size,
			M68kBusAccessKind accessKind,
			bool isWrite,
			long requestedCycle,
			long completedCycle)
		{
			_ = address;
			_ = size;
			_ = isWrite;
			_ = requestedCycle;
			var busTail = (FastInstructionFetchBusTail && accessKind == M68kBusAccessKind.CpuInstructionFetch) ||
				(ZeroWaitDataWordAccess && accessKind is M68kBusAccessKind.CpuDataRead or M68kBusAccessKind.CpuDataWrite)
				? (size == M68kOperandSize.Long ? 8 : 4)
				: 2;
			return new M68000BusAccessTiming(completedCycle, completedCycle + busTail);
		}
	}
}
