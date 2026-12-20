using Xunit.Abstractions;

namespace CopperMod.Amiga.Tests;

public sealed partial class M68kInterpreterTests
{
	[Trait("Category", "M68kDiagnostics")]
	public sealed class Diagnostics
	{
		private readonly ITestOutputHelper _output;

		public Diagnostics(ITestOutputHelper output) => _output = output;

		[Fact]
		public void Synccpu3LoopChipRamRmwInstructionPrefetchProfile()
		{
			const int iterations = 12;
			const long initialCycle = 64;
			var bus = new AmigaBus(captureBusAccesses: true, enableLiveAgnusDma: true);
			WriteSynccpu3Loop(bus.ChipRam, 0x1000);
			Write(bus.ChipRam, 0x2000, 0x00, 0x11);
			var cpu = AmigaM68kCoreFactory.Default.Create(M68kBackendKind.AccurateM68000, bus);
			cpu.Reset(0x1000, 0x3000);
			cpu.State.Cycles = initialCycle;
			cpu.State.A[3] = 0x2000;

			_output.WriteLine("synccpu3 prefetch: iteration.instruction and bus phases relative to instruction start");
			for (var iteration = 0; iteration < iterations; iteration++)
			{
				for (var instruction = 0; instruction < 5; instruction++)
				{
					var startCycle = cpu.State.Cycles;
					var pc = cpu.State.ProgramCounter;
					var phaseStart = bus.CpuBusPhases.Count;
					var retiredCycles = cpu.ExecuteInstruction();
					var endCycle = cpu.State.Cycles;
					if (instruction is 0 or 4)
					{
						var phases = bus.CpuBusPhases.Skip(phaseStart).ToArray();
						Assert.NotEmpty(phases);
						_output.WriteLine(
							$"i{iteration}.{instruction} pc=0x{pc:X4} start={startCycle} end={endCycle} " +
							$"retired={retiredCycles} elapsed={endCycle - startCycle} " +
							$"phases=[{FormatRelativeCpuBusPhases(phases, startCycle)}]");
					}
				}

				Assert.Equal(0x1000u, cpu.State.ProgramCounter);
			}
		}

		[Fact]
		public void Synccpu3LoopChipRamAndiTimelineComparedToStableExpectedModel()
		{
			const int warmupIterations = 2;
			const int comparedIterations = 8;
			const long initialCycle = 64;
			var expected = new (M68kBusAccessKind Kind, uint Address, bool IsWrite, long RequestOffset)[]
			{
				(M68kBusAccessKind.CpuInstructionFetch, 0x1002u, false, 0),
				(M68kBusAccessKind.CpuDataRead, 0x2000u, false, 4),
				(M68kBusAccessKind.CpuInstructionFetch, 0x1004u, false, 8),
				(M68kBusAccessKind.CpuDataWrite, 0x2000u, true, 12),
				(M68kBusAccessKind.CpuInstructionFetch, 0x1006u, false, 16),
			};
			var bus = new AmigaBus(captureBusAccesses: true, enableLiveAgnusDma: true);
			WriteSynccpu3Loop(bus.ChipRam, 0x1000);
			Write(bus.ChipRam, 0x2000, 0x00, 0x11);
			var cpu = AmigaM68kCoreFactory.Default.Create(M68kBackendKind.AccurateM68000, bus);
			cpu.Reset(0x1000, 0x3000);
			cpu.State.Cycles = initialCycle;
			cpu.State.A[3] = 0x2000;

			ExecuteSynccpu3LoopIterations(cpu, warmupIterations);

			_output.WriteLine($"Stable-slot model (request offsets): [{FormatExpectedTimeline(expected)}]");
			string? firstMismatch = null;
			for (var iteration = 0; iteration < comparedIterations; iteration++)
			{
				var loopStart = cpu.State.Cycles;
				var phaseStart = bus.CpuBusPhases.Count;
				for (var instruction = 0; instruction < 5; instruction++)
				{
					cpu.ExecuteInstruction();
				}

				Assert.Equal(0x1000u, cpu.State.ProgramCounter);

				var andiPhases = bus.CpuBusPhases
					.Skip(phaseStart)
					.Where(phase => phase.CpuPhase.InstructionProgramCounter == 0x1000)
					.ToArray();
				Assert.NotEmpty(andiPhases);
				var mismatch = FindTimelineMismatch(expected, andiPhases, loopStart);
				var actualTimeline = FormatRelativeCpuBusPhases(andiPhases, loopStart);
				var report = $"i{iteration} start={loopStart} actual=[{actualTimeline}] mismatch={mismatch ?? "none"}";
				_output.WriteLine(report);
				if (mismatch != null)
					firstMismatch ??= report;
			}

			_output.WriteLine($"firstMismatch={firstMismatch ?? "none"}");
		}

		[Fact]
		public void TakenBneToAndiTargetImmediateFetchRestartProfile()
		{
			const int iterations = 8;
			var bus = new AmigaBus(captureBusAccesses: true, enableLiveAgnusDma: true);
			Write(bus.ChipRam, 0x1000,
				0x02, 0x53, 0x00, 0x1F, // ANDI.W #$001F,(A3)
				0x66, 0xFA);             // BNE.S back to ANDI
			Write(bus.ChipRam, 0x2000, 0x00, 0x11);
			var cpu = AmigaM68kCoreFactory.Default.Create(M68kBackendKind.AccurateM68000, bus);
			cpu.Reset(0x1000, 0x3000);
			cpu.State.Cycles = 64;
			cpu.State.A[3] = 0x2000;

			_output.WriteLine("BNE restart: imm during ANDI, branchImm during BNE, offsets relative to each instruction");
			for (var iteration = 0; iteration < iterations; iteration++)
			{
				var andiStart = cpu.State.Cycles;
				var andiPhaseStart = bus.CpuBusPhases.Count;
				var andiCycles = cpu.ExecuteInstruction();
				var andiPhases = bus.CpuBusPhases.Skip(andiPhaseStart).ToArray();
				Assert.Equal(0x1004u, cpu.State.ProgramCounter);

				var branchStart = cpu.State.Cycles;
				var branchPhaseStart = bus.CpuBusPhases.Count;
				var branchCycles = cpu.ExecuteInstruction();
				var branchPhases = bus.CpuBusPhases.Skip(branchPhaseStart).ToArray();
				Assert.Equal(0x1000u, cpu.State.ProgramCounter);

				var dataRead = Assert.Single(andiPhases, phase =>
					phase.CpuPhase.AccessKind == M68kBusAccessKind.CpuDataRead &&
					phase.CpuPhase.Address == 0x2000);
				var target = Assert.Single(branchPhases, phase =>
					phase.CpuPhase.AccessKind == M68kBusAccessKind.CpuInstructionFetch &&
					phase.CpuPhase.Address == 0x1000);

				_output.WriteLine(
					$"i{iteration} andiStart={andiStart} andiCycles={andiCycles} " +
					$"imm={FormatImmediateFetches(andiPhases, andiStart)} " +
					$"read={FormatRelativeCpuBusPhase(dataRead, andiStart)} " +
					$"branchStart={branchStart} branchCycles={branchCycles} " +
					$"target={FormatRelativeCpuBusPhase(target, branchStart)} " +
					$"branchImm={FormatImmediateFetches(branchPhases, branchStart)}");
			}
		}

		private static string FormatImmediateFetches(AmigaCpuBusPhaseTrace[] phases, long start)
		{
			var fetches = phases.Where(phase =>
				phase.CpuPhase.AccessKind == M68kBusAccessKind.CpuInstructionFetch &&
				phase.CpuPhase.Address == 0x1002).ToArray();
			return fetches.Length == 0 ? "none" : FormatRelativeCpuBusPhases(fetches, start);
		}

		private static string? FindTimelineMismatch(
			IReadOnlyList<(M68kBusAccessKind Kind, uint Address, bool IsWrite, long RequestOffset)> expected,
			IReadOnlyList<AmigaCpuBusPhaseTrace> actual,
			long loopStart)
		{
			for (var i = 0; i < Math.Min(expected.Count, actual.Count); i++)
			{
				var expectedPhase = expected[i];
				var actualPhase = actual[i].CpuPhase;
				var actualOffset = actualPhase.RequestedCycle - loopStart;
				if (actualPhase.AccessKind != expectedPhase.Kind ||
					actualPhase.Address != expectedPhase.Address ||
					actualPhase.IsWrite != expectedPhase.IsWrite ||
					actualOffset != expectedPhase.RequestOffset)
				{
					return $"index={i} expected={FormatExpectedTimelineEntry(expectedPhase)} actual={FormatRelativeCpuBusPhase(actual[i], loopStart)}";
				}
			}

			return actual.Count == expected.Count ? null : $"count expected={expected.Count} actual={actual.Count}";
		}

		private static string FormatExpectedTimeline(
			IEnumerable<(M68kBusAccessKind Kind, uint Address, bool IsWrite, long RequestOffset)> phases)
			=> string.Join(",", phases.Select(FormatExpectedTimelineEntry));

		private static string FormatExpectedTimelineEntry(
			(M68kBusAccessKind Kind, uint Address, bool IsWrite, long RequestOffset) phase)
			=> $"{phase.Kind}:{(phase.IsWrite ? "W" : "R")}:0x{phase.Address:X6}@+{phase.RequestOffset}";

		private static string FormatRelativeCpuBusPhases(IEnumerable<AmigaCpuBusPhaseTrace> phases, long baseCycle)
			=> string.Join(",", phases.Select(phase => FormatRelativeCpuBusPhase(phase, baseCycle)));

		private static string FormatRelativeCpuBusPhase(AmigaCpuBusPhaseTrace phase, long baseCycle)
			=> $"{phase.CpuPhase.AccessKind}:{(phase.CpuPhase.IsWrite ? "W" : "R")}:0x{phase.CpuPhase.Address:X6}@+{phase.CpuPhase.RequestedCycle - baseCycle}->{phase.CpuPhase.CompletedCycle - baseCycle}";
	}
}
