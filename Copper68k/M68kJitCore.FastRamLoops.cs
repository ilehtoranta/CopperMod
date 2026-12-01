/*
 * Copyright (C) 2026 Ilkka Lehtoranta
 * SPDX-License-Identifier: MIT
 */

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Copper68k
{
    internal sealed partial class M68kJitCore
    {
        private const int FastRamLoopPromotionHits = 96;
        private const int MappedFastRamLoopPromotionHits = 4;
        private FastRamResume? _fastRamResume;
        private readonly bool _canPromoteFastRamLoops;
        private HashSet<uint>? _fastRamLoopEntryProbes;
        private Dictionary<uint, int>? _fastRamLoopEntries;
        private Dictionary<uint, FastRamLoop>? _fastRamLoops;

        // The 040 timed data path currently accesses RAM directly with the
        // data cache enabled. Keep instruction caching and other CACR modes
        // on their existing paths.
        private bool CanUseFastRamLoopCacheState =>
            State.CacheControlRegister == 0 ||
            (State.CacheControlRegister == 0x8000_0000 && State.M68040Mmu.CanGuardIdentityAtc);

        private bool CanUseFastRamLoopAddress(uint address, int bytes, M68kBusAccessKind kind)
        {
            var mmu = State.M68040Mmu;
            return mmu.DirectIdentityAccessEnabled || (mmu.CanGuardIdentityAtc &&
                mmu.HasReadyIdentityAtcRange(address, bytes, kind,
                    (State.StatusRegister & M68kCpuState.Supervisor) != 0));
        }

        private int TryExecuteMappedFastRamLoop(
            int remaining, long? target, IM68kInstructionBoundary boundary)
        {
            if (!_canPromoteFastRamLoops || !target.HasValue || !State.M68040Mmu.CanGuardIdentityAtc ||
                !CanUseFastRamLoopCacheState || _instructionFrequency.Enabled ||
                (State.StatusRegister & 0xC000) != 0 ||
                _fallback is M68kAdvancedTimingInterpreter { HasPendingM68040MovemContinuation: true } ||
                boundary is not IM68kBusAccessTraceBatchBoundary batch)
                return 0;

            if (_fastRamResume?.Loop != null)
                return TryResumeFastRamLoop(remaining, target, boundary);

            var root = State.ProgramCounter;
            return _fastRamLoops != null && _fastRamLoops.TryGetValue(root, out var loop) &&
                loop.TryUseCompiledCode(_asyncCompiler)
                ? ExecuteFastRamLoopBatch(loop, root, remaining, target.Value, batch)
                : 0;
        }

        private static readonly MethodInfo ExecuteBoundM68040FpuRegisterMethod =
            typeof(M68kJitCore).GetMethod(nameof(TryExecuteBoundM68040FpuRegister),
                BindingFlags.Instance | BindingFlags.NonPublic)!;
        private static readonly MethodInfo RetireQuietNaNFpuLapsMethod =
            typeof(M68kJitCore).GetMethod(nameof(TryRetireQuietNaNFpuLaps),
                BindingFlags.Instance | BindingFlags.NonPublic)!;

        private bool TryExecuteBoundM68040FpuRegister(
            int sourceRegister, int destinationRegister, int opmode, uint instructionPc)
        {
            var fpu = State.M68040Fpu;
            var source = fpu.FP[sourceRegister];
            if (!M68040FpuHelpers.TryApplyRegisterQuietNaN(fpu, destinationRegister, opmode, source))
            {
                // FPCR exception enables were checked at the slice boundary.
                // An unsupported encoding can still trap before the operation.
                if (M68040FpuHelpers.IsUnsupportedDataType(source) ||
                    (opmode != 0 && M68040FpuHelpers.IsUnsupportedDataType(fpu.FP[destinationRegister])))
                    return false;

                _ = M68040FpuHelpers.ApplyRegisterOperation(fpu, destinationRegister, opmode, source);
            }
            fpu.Fpiar = instructionPc;
            _counters.NativeM68040FpuIlInstructions++;
            return true;
        }

        private bool TryRetireQuietNaNFpuLaps(int registerMask, int lastDestination, int operations, int extraLaps)
        {
            var fpu = State.M68040Fpu;
            var value = fpu.FP[lastDestination];
            if (!M68040FpuHelpers.IsCanonicalQuietNaN(value))
                return false;

            for (var register = 0; register < 8; register++)
                if ((registerMask & (1 << register)) != 0 && fpu.FP[register] != value)
                    return false;

            // All touched registers already hold the same quiet NaN, and the
            // last operation's FPIAR is current. A further lap only refreshes
            // the condition and clears the current exception bits.
            fpu.CommitCanonicalQuietNaN(lastDestination, value);
            _counters.NativeM68040FpuIlInstructions += (long)operations * extraLaps;
            return true;
        }

        // A promoted loop borrows the current V2 batch. Every instruction
        // still retires at the 040 zero-wait floor. The compiler eliminates
        // stores and computations that are private until that slice returns.
        private void ObserveFastRamLoopBackedge(uint from, uint target, IM68kBusAccessTraceBatchBoundary boundary)
        {
            if (_fastRamLoops?.Count >= 16 || (_fastRamLoops?.ContainsKey(target) ?? false) ||
                !CanUseFastRamLoopCacheState || _instructionFrequency.Enabled ||
                (State.StatusRegister & 0xC000) != 0 ||
                target >= from || from - target > 2048 || _jitBus == null ||
                !CanUseFastRamLoopAddress(target, 2, M68kBusAccessKind.CpuInstructionFetch))
                return;

            var entries = _fastRamLoopEntries ??= new();
            if (!entries.TryGetValue(target, out var visits))
            {
                if (entries.Count >= 4096 ||
                    !_fastMemoryBus!.TryGetJitZeroWaitReadMemory(target, 2, out _, out _, out var kind) ||
                    kind != M68kJitMemoryKind.FastRam)
                    return;
            }
            // Mapped code stays in the interpreter until this tier can prove
            // the loop. A few completed laps warm its required ATC entries.
            var promotionHits = State.M68040Mmu.CanGuardIdentityAtc
                ? MappedFastRamLoopPromotionHits : FastRamLoopPromotionHits;
            if (visits >= promotionHits)
                return;
            entries[target] = ++visits;
            if (visits != promotionHits)
                return;

            TryPromoteFastRamLoop(target, new FastRamLoopCodeReader(this, _jitBus, _fastMemoryBus!), boundary);
        }

        private void ProbeFastRamLoopEntry(uint root, IM68kBusAccessTraceBatchBoundary boundary)
        {
            if (_fastRamLoops?.Count >= 16 || _jitBus == null ||
                State.CacheControlRegister != 0 || !State.M68040Mmu.DirectIdentityAccessEnabled)
                return;

            // Rarely executed fallthrough PCs can fill the first-entry
            // probe budget. Keep that budget independent of hot backedges.
            var probes = _fastRamLoopEntryProbes ??= new();
            if (!IsUncachedFastCode(root) || probes.Contains(root) ||
                (_fastRamLoops?.ContainsKey(root) ?? false) ||
                !_fastMemoryBus!.TryGetJitZeroWaitReadMemory(root, 2, out _, out _, out var kind) ||
                kind != M68kJitMemoryKind.FastRam)
                return;
            if (probes.Count >= 4096)
                probes.Clear();
            probes.Add(root);

            // A caller with a visible backedge can qualify before the
            // first iteration has compiled each of its callees separately.
            var reader = new FastRamLoopCodeReader(this, _jitBus, _fastMemoryBus);
            var pc = root;
            var calls = 0;
            for (var i = 0; i < 32 && pc - root < 256; i++)
            {
                if (!M68kDecoder.TryDecode(reader, pc, out var instruction, out _, M68kJitCpuModel.M68040))
                    return;
                switch (instruction.Operation)
                {
                    case M68kJitOperation.Bcc:
                        if (calls != 0 && GetBranchTarget(instruction) == root)
                            TryPromoteFastRamLoop(root, reader, boundary);
                        return;
                    case M68kJitOperation.Bsr:
                        calls++;
                        break;
                    case M68kJitOperation.Bra:
                    case M68kJitOperation.Rts:
                    case M68kJitOperation.Jmp:
                    case M68kJitOperation.Jsr:
                    case M68kJitOperation.Dbcc:
                        return;
                }
                pc = GetInstructionFallthrough(instruction);
            }
        }

        private bool TryPromoteFastRamLoop(
            uint target, FastRamLoopCodeReader reader, IM68kBusAccessTraceBatchBoundary boundary)
        {
            if (!TryPlanFastRamLoop(reader, target, out var plan))
                return false;
            var usesFpu = plan.Exists(instruction => instruction.Operation == M68kJitOperation.M68040Fpu);
            var counted = plan[^1].Operation == M68kJitOperation.Dbcc;
            if (counted ? !CanFoldCountedRegisterLoop(plan) : plan.Count < (usesFpu ? 32 : 64))
                return false;
            if ((usesFpu || counted) && (!_minimalCycleTiming || !State.M68040Mmu.CanGuardIdentityAtc))
                return false;
            try
            {
                var loop = new FastRamLoop(this, [.. plan], boundary.PreservesBusDeadlineOnEarlyReturn, usesFpu, counted);
                return (_fastRamLoops ??= new()).TryAdd(target, loop);
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private static bool CanFoldCountedRegisterLoop(List<M68kDecodedInstruction> plan)
        {
            if (plan.Count is < 8 or > 32 || plan[0].Operation != M68kJitOperation.Move)
                return false;

            var counter = 1 << plan[^1].Register;
            var writes = 0;
            for (var i = 0; i < plan.Count - 1; i++)
            {
                var instruction = plan[i];
                if (instruction.Source.Kind != M68kJitEaKind.DataRegister)
                    return false;
                if (instruction.Operation == M68kJitOperation.Move &&
                    instruction.Size == M68kOperandSize.Long &&
                    instruction.Destination.Kind == M68kJitEaKind.DataRegister)
                    writes |= 1 << instruction.Destination.Register;
                else if (instruction.Operation is M68kJitOperation.Divu or M68kJitOperation.Divs)
                    writes |= 1 << instruction.Register;
                else
                    return false;
            }
            if ((writes & counter) != 0)
                return false;

            // No instruction may depend on the counter or on a previous lap's
            // writes. The first MOVE establishes NZVC and leaves X alone.
            var ready = 0xFF & ~(writes | counter);
            for (var i = 0; i < plan.Count - 1; i++)
            {
                var instruction = plan[i];
                if ((ready & (1 << instruction.Source.Register)) == 0)
                    return false;
                if (instruction.Operation == M68kJitOperation.Move)
                    ready |= 1 << instruction.Destination.Register;
                else if ((ready & (1 << instruction.Register)) == 0)
                    return false;
            }
            return true;
        }

        private sealed class FastRamLoopCodeReader(M68kJitCore cpu, IM68kJitBus code, IM68kJitFastMemoryBus bus) : IM68kCodeReader
        {
            public ushort ReadHostWord(uint pc)
            {
                if (pc >= 0x01000000 ||
                    !cpu.CanUseFastRamLoopAddress(pc, 2, M68kBusAccessKind.CpuInstructionFetch) ||
                    !cpu.IsM68040PhysicalAddressMapped(pc, 2, M68kBusAccessKind.CpuInstructionFetch) ||
                    !code.IsJitCodeAddress(pc, 2, M68kBusAccessKind.CpuInstructionFetch) ||
                    !bus.TryGetJitZeroWaitReadMemory(pc, 2, out _, out _, out var kind) ||
                    kind != M68kJitMemoryKind.FastRam)
                    throw M68kCodeReadException.Instance;
                return code.ReadJitCodeWord(pc);
            }
        }

        private int TryExecuteFastRamLoop(
            TraceEntry current, int remaining, long target, IM68kBusAccessTraceBatchBoundary boundary,
            out int wholeLapInstructions)
        {
            wholeLapInstructions = 0;
            if (_canPromoteFastRamLoops && remaining >= 64 && target - State.Cycles >= 64 &&
                Normalize(State.ProgramCounter) == current.Root && !_guardedBatchMustExit)
                ProbeFastRamLoopEntry(current.Root, boundary);

            if (_fastRamLoops == null || !_fastRamLoops.TryGetValue(current.Root, out var loop) ||
                Normalize(State.ProgramCounter) != loop.Root || _guardedBatchMustExit ||
                State.CacheControlRegister != 0 || (State.StatusRegister & 0xC000) != 0 ||
                !State.M68040Mmu.DirectIdentityAccessEnabled)
                return 0;

            return loop.Execute(this, remaining, target, boundary.PreservesBusDeadlineOnEarlyReturn,
                out wholeLapInstructions);
        }

        private int TryExecuteFirstEntryFastRamLoop(
            uint root, int remaining, long target, IM68kBusAccessTraceBatchBoundary boundary)
        {
            if (remaining < 64 || target - State.Cycles < 64 || _instructionFrequency.Enabled ||
                State.CacheControlRegister != 0 || (State.StatusRegister & 0xC000) != 0)
                return 0;

            ProbeFastRamLoopEntry(root, boundary);
            if (_fastRamLoops == null || !_fastRamLoops.TryGetValue(root, out var loop))
                return 0;

            return ExecuteFastRamLoopBatch(loop, root, remaining, target, boundary);
        }

        private int ExecuteFastRamLoopBatch(FastRamLoop loop, uint root, int remaining, long target,
            IM68kBusAccessTraceBatchBoundary boundary)
        {
            var previous = State.Cycles;
            _uncachedCodeChanged = false;
            _guardedBatchMustExit = false;
            if (!boundary.TryBeginBusAccessTraceBatch(State, target, out var deadline) ||
                _guardedBatchMustExit || State.Stopped || State.Halted || State.ProgramCounter != root ||
                !CanUseFastRamLoopCacheState || (State.StatusRegister & 0xC000) != 0 ||
                _fallback is M68kAdvancedTimingInterpreter { HasPendingM68040MovemContinuation: true })
                return 0;

            var executed = loop.Execute(this, remaining, deadline, boundary.PreservesBusDeadlineOnEarlyReturn,
                out var wholeLapInstructions);
            if (executed == 0)
                return 0;

            CompleteFastRamLoopBatch(boundary, previous, executed, wholeLapInstructions);
            return executed;
        }

        private static bool TryPlanFastRamLoop(IM68kCodeReader code, uint entry, out List<M68kDecodedInstruction> plan)
        {
            const int instructionLimit = 1024;
            const int callDepthLimit = 8;
            plan = [];
            var pc = entry;
            Span<uint> returns = stackalloc uint[callDepthLimit];
            var depth = 0;
            while (plan.Count < instructionLimit && M68kDecoder.TryDecode(code, pc,
                out var instruction, out _, M68kJitCpuModel.M68040))
            {
                var next = pc + (uint)instruction.Length;
                var target = unchecked(instruction.BranchBase + (uint)instruction.Displacement);
                plan.Add(instruction);
                switch (instruction.Operation)
                {
                    case M68kJitOperation.Bsr:
                        if (depth == returns.Length)
                            return false;
                        returns[depth++] = next;
                        pc = target;
                        break;
                    case M68kJitOperation.Rts:
                        if (depth == 0)
                            return false;
                        pc = returns[--depth];
                        break;
                    case M68kJitOperation.Bra:
                        if (depth == 0 && target == entry)
                            return true;
                        pc = target;
                        break;
                    case M68kJitOperation.Bcc:
                        return depth == 0 && target == entry;
                    case M68kJitOperation.Dbcc:
                        return instruction.Condition == 1 && depth == 0 && target == entry;
                    case M68kJitOperation.M68040Fpu when instruction.Variant == (int)M68040FpuJitKind.Operation &&
                        instruction.Displacement == 0 && instruction.Condition is (0x00 or 0x22 or 0x28):
                    case M68kJitOperation.M68040Fbcc when instruction.Opcode == 0xF280:
                    case M68kJitOperation.Add:
                    case M68kJitOperation.Addi:
                    case M68kJitOperation.Addq:
                    case M68kJitOperation.And:
                    case M68kJitOperation.Andi:
                    case M68kJitOperation.Clr:
                    case M68kJitOperation.Cmp:
                    case M68kJitOperation.Divs:
                    case M68kJitOperation.Divu:
                    case M68kJitOperation.Eori:
                    case M68kJitOperation.Exg:
                    case M68kJitOperation.ExtLong:
                    case M68kJitOperation.ExtWord:
                    case M68kJitOperation.Lea:
                    case M68kJitOperation.Move:
                    case M68kJitOperation.Movea:
                    case M68kJitOperation.Moveq:
                    case M68kJitOperation.Muls:
                    case M68kJitOperation.Mulu:
                    case M68kJitOperation.Neg:
                    case M68kJitOperation.Nop:
                    case M68kJitOperation.Not:
                    case M68kJitOperation.Ori:
                    case M68kJitOperation.ShiftRegister:
                    case M68kJitOperation.Subi:
                    case M68kJitOperation.Swap:
                        pc = next;
                        break;
                    default:
                        return false;
                }
            }

            return false;
        }


        // The device deadline can cut through a call. Re-enter only the exact
        // compiled position after confirming that the boundary preserved CPU
        // state and the Fast RAM return words still belong to this iteration.
        private int TryResumeFastRamLoop(
            int allowance, long? target, IM68kInstructionBoundary boundary)
        {
            var resume = _fastRamResume!;
            var loop = resume.Loop!;
            resume.Loop = null;
            if (!target.HasValue || _instructionFrequency.Enabled || !CanUseFastRamLoopCacheState ||
                (State.StatusRegister & 0xC000) != 0 ||
                boundary is not IM68kBusAccessTraceBatchBoundary { PreservesBusDeadlineOnEarlyReturn: true } batch ||
                !resume.Matches(State))
                return 0;

            var previous = State.Cycles;
            _uncachedCodeChanged = false;
            _guardedBatchMustExit = false;
            if (!batch.TryBeginBusAccessTraceBatch(State, target.Value, out var deadline) ||
                _guardedBatchMustExit || State.Stopped || State.Halted || _instructionFrequency.Enabled ||
                !CanUseFastRamLoopCacheState ||
                _fallback is M68kAdvancedTimingInterpreter { HasPendingM68040MovemContinuation: true } ||
                !resume.Matches(State))
                return 0;

            var executed = loop.Resume(this, allowance, deadline, resume, out var wholeLapInstructions);
            if (executed == 0)
                return 0;

            CompleteFastRamLoopBatch(batch, previous, executed, wholeLapInstructions);
            return executed;
        }

        private void CompleteFastRamLoopBatch(IM68kBusAccessTraceBatchBoundary boundary, long previousCycle,
            int executed, int wholeLapInstructions)
        {
            _fallbackFetchSynchronized = false;
            boundary.AfterBusAccessTraceBatch(previousCycle, State.Cycles, executed);
            _counters.DirectIlInstructions += executed;
            _counters.DirectMemoryIlInstructions += executed;
            _counters.V2BusAccessBatchExecutions++;
            _counters.V2BusAccessBatchInstructions += executed;
            _counters.V2BusAccessBatchBoundaryCallsSaved += executed - 1;
            _counters.V2BoundLapInstructions += wholeLapInstructions;
            if (wholeLapInstructions != 0)
                _counters.V2BoundLapBatches++;
        }

        private sealed class FastRamResume
        {
            internal FastRamLoop? Loop;
            internal int Index;
            private readonly uint[] _registers = new uint[16];
            private readonly byte[] _stack = new byte[32];
            private int _stackLength;
            private long _cycles;
            private uint _pc;
            private uint _userStackPointer;
            private uint _interruptStackPointer;
            private uint _masterStackPointer;
            private ushort _status;

            internal void Save(FastRamLoop loop, int index, M68kCpuState state, ReadOnlySpan<byte> stack)
            {
                Index = index;
                _cycles = state.Cycles;
                _pc = state.ProgramCounter;
                _status = state.StatusRegister;
                _userStackPointer = state.UserStackPointer;
                _interruptStackPointer = state.InterruptStackPointer;
                _masterStackPointer = state.MasterStackPointer;
                state.D.AsSpan().CopyTo(_registers.AsSpan(0, 8));
                state.A.AsSpan().CopyTo(_registers.AsSpan(8, 8));
                _stackLength = stack.Length;
                stack.CopyTo(_stack);
                Loop = loop;
            }

            internal bool Matches(M68kCpuState state) =>
                state.Cycles == _cycles && state.ProgramCounter == _pc && state.StatusRegister == _status &&
                state.UserStackPointer == _userStackPointer && state.InterruptStackPointer == _interruptStackPointer &&
                state.MasterStackPointer == _masterStackPointer &&
                state.D.AsSpan().SequenceEqual(_registers.AsSpan(0, 8)) &&
                state.A.AsSpan().SequenceEqual(_registers.AsSpan(8, 8));

            internal bool MatchesStack(ReadOnlySpan<byte> stack) =>
                stack.SequenceEqual(_stack.AsSpan(0, _stackLength));
        }

        private sealed class FastRamLoop
        {
            private readonly uint[] _entryAddress;
            private readonly int _addressInputs;
            private readonly uint[] _reads;
            private Func<M68kJitCore, int, long, FastRamLoopMemory, int>? _trace;
            private readonly FastRamLoopMemory _memory;
            private readonly int _length;
            private FastRamFragmentPlan? _fragmentPlan;
            private FastRamFragment? _fragment;
            private Task<(Func<M68kJitCore, int, long, FastRamLoopMemory, int> Trace, FastRamFragment? Fragment)>? _compilation;
            private bool _compilationQueued;

            private readonly KeyValuePair<uint, uint>[] _codePages;
            private readonly uint _stackAddress;
            private readonly int _stackLength;
            private readonly bool _usesFpu;
            private readonly bool _counted;
            internal uint Root { get; }

            internal FastRamLoop(M68kJitCore cpu, M68kDecodedInstruction[] plan, bool prepareFragment,
                bool usesFpu, bool counted)
            {
                var bus = cpu._fastMemoryBus!;
                Root = plan[0].ProgramCounter;
                _entryAddress = (uint[])cpu.State.A.Clone();
                _length = plan.Length;
                _usesFpu = usesFpu;
                _counted = counted;
                var addresses = (uint[])_entryAddress.Clone();
                var constantAddressRegisters = 0;
                var addressInputs = usesFpu || counted ? 0 : 1 << 7;
                var constants = new uint?[8];
                var deepestStack = 0;
                var stack = new Stack<uint>();
                var readAddresses = new List<uint>();
                var readSlots = new int[_length];
                var stackOffsets = new int[_length];
                var divideConstants = new uint[_length];
                Array.Fill(readSlots, -1);
                for (var i = 0; i < _length; i++)
                {
                    var instruction = plan[i];
                    var source = instruction.Source;
                    var dest = instruction.Destination;
                    if (source.Kind == M68kJitEaKind.AddressRegister && source.Register == 7 ||
                        dest.Kind == M68kJitEaKind.AddressRegister && dest.Register == 7)
                        throw Unsupported(instruction);
                    var next = i + 1 < plan.Length ? plan[i + 1].ProgramCounter : plan[0].ProgramCounter;
                    switch (instruction.Operation)
                    {
                        case M68kJitOperation.Bsr:
                            if (usesFpu)
                                throw Unsupported(instruction);
                            stack.Push(Normalize(instruction.ProgramCounter + (uint)instruction.Length));
                            deepestStack = Math.Max(deepestStack, stack.Count);
                            stackOffsets[i] = -stack.Count * 4;
                            continue;
                        case M68kJitOperation.Rts:
                            if (!stack.TryPop(out var matched) || matched != next)
                                throw Unsupported(instruction);
                            continue;
                        case M68kJitOperation.Bra:
                            if (usesFpu)
                                throw Unsupported(instruction);
                            continue;
                        case M68kJitOperation.Bcc:
                        case M68kJitOperation.Dbcc:
                        case M68kJitOperation.M68040Fpu:
                        case M68kJitOperation.M68040Fbcc:
                            continue;
                        case M68kJitOperation.Lea:
                            if (instruction.Register == 7 || source.Kind != M68kJitEaKind.AbsoluteLong)
                                throw Unsupported(instruction);
                            addresses[instruction.Register] = ((uint)source.Extension0 << 16) | source.Extension1;
                            constantAddressRegisters |= 1 << instruction.Register;
                            continue;
                        case M68kJitOperation.Movea:
                            if (instruction.Size != M68kOperandSize.Long || dest.Register == 7 ||
                                source.Kind != M68kJitEaKind.Immediate)
                                throw Unsupported(instruction);
                            addresses[dest.Register] = source.Immediate;
                            constantAddressRegisters |= 1 << dest.Register;
                            continue;
                        case M68kJitOperation.Divu:
                        case M68kJitOperation.Divs:
                            if (counted)
                                continue;
                            if (source.Kind != M68kJitEaKind.DataRegister ||
                                constants[source.Register] is not uint divisor || (divisor & 0xFFFF) == 0)
                                throw Unsupported(instruction);
                            divideConstants[i] = divisor & 0xFFFF;
                            break;
                    }

                    if (source.IsMemory)
                    {
                        if (instruction.Size != M68kOperandSize.Long ||
                            instruction.Operation is not (M68kJitOperation.Move or M68kJitOperation.Cmp) ||
                            source.Register == 7)
                            throw Unsupported(instruction);
                        if (source.Kind is M68kJitEaKind.AddressIndirect or M68kJitEaKind.AddressDisplacement)
                            addressInputs |= (1 << source.Register) & ~constantAddressRegisters;
                        var address = source.Kind switch
                        {
                            M68kJitEaKind.AddressIndirect => addresses[source.Register],
                            M68kJitEaKind.AddressDisplacement => unchecked(addresses[source.Register] + (uint)(short)source.Extension0),
                            M68kJitEaKind.AbsoluteLong => ((uint)source.Extension0 << 16) | source.Extension1,
                            M68kJitEaKind.AbsoluteWord => unchecked((uint)(short)source.Extension0),
                            _ => throw Unsupported(instruction),
                        };
                        // A misaligned 040 longword can fault on an individual
                        // bus fragment, which an elided read cannot represent.
                        if ((address & 3) != 0 || address >= 0x01000000)
                            throw Unsupported(instruction);
                        var slot = readAddresses.IndexOf(address);
                        if (slot < 0)
                        {
                            slot = readAddresses.Count;
                            readAddresses.Add(address);
                        }
                        readSlots[i] = slot;
                    }
                    if (dest.IsMemory && instruction.Operation != M68kJitOperation.Cmp ||
                        instruction.Operation == M68kJitOperation.Move && source.IsMemory &&
                        dest.Kind != M68kJitEaKind.DataRegister)
                        throw Unsupported(instruction);

                    var writtenData = 0;
                    var writtenAddress = 0;
                    MarkV2DirtyRegisterMasks(instruction, ref writtenData, ref writtenAddress);
                    if (writtenAddress != 0)
                        throw Unsupported(instruction);
                    for (var register = 0; register < constants.Length; register++)
                    {
                        if ((writtenData & (1 << register)) != 0)
                            constants[register] = null;
                    }
                    if (instruction.Operation == M68kJitOperation.Move && instruction.Size == M68kOperandSize.Long &&
                        source.Kind == M68kJitEaKind.Immediate && dest.Kind == M68kJitEaKind.DataRegister)
                        constants[dest.Register] = source.Immediate;
                    if (instruction.Operation == M68kJitOperation.Moveq)
                        constants[instruction.Register] = unchecked((uint)instruction.QuickValue);
                }

                _addressInputs = addressInputs;
                if (stack.Count != 0 || (!usesFpu && !counted && deepestStack == 0) || !MatchesAddressInputs(addresses))
                    throw new InvalidOperationException("A memory address input is not invariant around the loop.");
                var stackSize = 4 * deepestStack;
                uint stackStart = 0;
                byte[] stackMemory = [];
                var stackOffset = 0;
                if (stackSize != 0)
                {
                    if (_entryAddress[7] < (uint)stackSize)
                        throw new InvalidOperationException("Stack is below the required range.");
                    stackStart = _entryAddress[7] - (uint)stackSize;
                    if ((stackStart & 3) != 0 || stackStart >= 0x01000000 ||
                        !bus.TryGetJitUnwatchedFastRam(stackStart, stackSize, out stackMemory, out stackOffset))
                        throw new InvalidOperationException("Stack writes are outside exclusive, unwatched Fast RAM.");
                }
                _stackAddress = stackStart;
                _stackLength = stackSize;
                foreach (var address in readAddresses)
                {
                    if ((stackSize != 0 && address < (ulong)stackStart + (uint)stackSize && (ulong)address + 4 > stackStart) ||
                        !bus.TryGetJitZeroWaitReadMemory(address, 4, out _, out _, out var kind) ||
                        kind != M68kJitMemoryKind.FastRam)
                        throw new InvalidOperationException("A read is outside Fast RAM or aliases a stack write.");
                }
                _reads = [.. readAddresses];
                _memory = new FastRamLoopMemory(new uint[_reads.Length], stackMemory, stackOffset + stackSize);
                _codePages = CaptureCodePages(cpu._jitBus!, plan);
                if (prepareFragment)
                    _fragmentPlan = new(plan, readSlots, stackOffsets, divideConstants);

                if (cpu._asyncCompiler is { } compiler && cpu.State.M68040Mmu.CanGuardIdentityAtc)
                {
                    // Validation and RAM bindings belong to the owner. The
                    // worker sees only the immutable instruction and slot plan.
                    var fragmentPlan = _fragmentPlan;
                    _fragmentPlan = null;
                    _compilation = new(() =>
                        (CompileFastRamLoop(plan, readSlots, stackOffsets, divideConstants, usesFpu, counted),
                            fragmentPlan is null ? null : CompileFastRamFragment(fragmentPlan)));
                    _compilationQueued = compiler.TryEnqueueFastRamLoop(_compilation);
                }
                else
                {
                    _trace = CompileFastRamLoop(plan, readSlots, stackOffsets, divideConstants, usesFpu, counted);
                }
            }

            internal bool TryUseCompiledCode(M68kAsyncJitCompiler? compiler)
            {
                if (_trace is not null)
                    return true;
                if (_compilation is not { } compilation)
                    return false;
                if (!_compilationQueued)
                    _compilationQueued = compiler!.TryEnqueueFastRamLoop(compilation);
                if (!compilation.IsCompleted)
                    return false;
                _compilation = null;
                if (!compilation.IsCompletedSuccessfully)
                {
                    _ = compilation.Exception;
                    return false;
                }
                (_trace, _fragment) = compilation.Result;
                return true;
            }

            internal int Execute(M68kJitCore cpu, int allowance, long target, bool allowFragment,
                out int wholeLapInstructions)
            {
                wholeLapInstructions = 0;
                var budget = Math.Min(allowance, target - cpu.State.Cycles);
                if (_trace is null || budget <= 0 ||
                    (budget < _length && (!allowFragment || cpu.State.M68040Mmu.DirectIdentityAccessEnabled)) ||
                    !MatchesAddressInputs(cpu.State.A) || !TryBindMemory(cpu))
                    return 0;
                var executed = ExecuteFromHead(cpu, allowance, target, allowFragment, out wholeLapInstructions,
                    out var nextIndex);
                FinishSlice(cpu, executed, nextIndex);
                return executed;
            }

            internal int Resume(M68kJitCore cpu, int allowance, long target, FastRamResume resume,
                out int wholeLapInstructions)
            {
                wholeLapInstructions = 0;
                var index = resume.Index;
                var budget = Math.Min(allowance, target - cpu.State.Cycles);
                if (budget <= 0 || _fragment is null || !TryBindMemory(cpu) ||
                    !resume.MatchesStack(ActiveStack(_fragment.Exits[index - 1].StackDisplacement)))
                    return 0;

                var executed = ExecuteFragment(cpu, index, (int)Math.Min(budget, _length - index), out var nextIndex);
                if (executed != 0 && nextIndex == 0 && cpu.State.ProgramCounter == Root &&
                    MatchesAddressInputs(cpu.State.A))
                {
                    executed += ExecuteFromHead(cpu, allowance - executed, target, allowFragment: true,
                        out wholeLapInstructions, out nextIndex);
                }
                FinishSlice(cpu, executed, nextIndex);
                return executed;
            }

            private bool TryBindMemory(M68kJitCore cpu)
            {
                // An enabled FP exception must take the timed interpreter path.
                if (_usesFpu && (!cpu.State.M68040Mmu.CanGuardIdentityAtc ||
                    (cpu.State.M68040Fpu.Fpcr & 0xFF00) != 0))
                    return false;
                var bus = cpu._fastMemoryBus!;
                foreach (var pair in _codePages)
                {
                    if (!cpu.CanUseFastRamLoopAddress(pair.Key, 256, M68kBusAccessKind.CpuInstructionFetch) ||
                        !cpu.IsM68040PhysicalAddressMapped(pair.Key, 256, M68kBusAccessKind.CpuInstructionFetch))
                        return false;
                    if (cpu._jitBus!.GetJitCodePageGeneration(pair.Key) != pair.Value)
                    {
                        cpu._fastRamLoops!.Remove(Root);
                        cpu._fastRamLoopEntries?.Remove(Root);
                        cpu._fastRamLoopEntryProbes?.Remove(Root);
                        return false;
                    }
                }
                if (_stackLength != 0 &&
                    (!cpu.CanUseFastRamLoopAddress(_stackAddress, _stackLength, M68kBusAccessKind.CpuDataWrite) ||
                     !cpu.CanUseFastRamLoopAddress(_stackAddress, _stackLength, M68kBusAccessKind.CpuDataRead) ||
                     !bus.TryGetJitUnwatchedFastRam(_stackAddress, _stackLength, out var stack, out var offset) ||
                     !ReferenceEquals(stack, _memory.Stack) || offset + _stackLength != _memory.StackStart))
                    return false;
                // Both the BSR write and the RTS read must remain valid even
                // though the loop can elide the physical access to a return word.
                if (cpu._physicalAddressMap != null)
                {
                    for (int slot = 0; slot < _stackLength; slot += 4)
                    {
                        uint address = _stackAddress + (uint)slot;
                        if (!cpu.IsM68040PhysicalAddressMapped(address, 4, M68kBusAccessKind.CpuDataWrite) ||
                            !cpu.IsM68040PhysicalAddressMapped(address, 4, M68kBusAccessKind.CpuDataRead))
                            return false;
                    }
                }
                for (var i = 0; i < _reads.Length; i++)
                {
                    if (!cpu.CanUseFastRamLoopAddress(_reads[i], 4, M68kBusAccessKind.CpuDataRead) ||
                        !cpu.IsM68040PhysicalAddressMapped(_reads[i], 4, M68kBusAccessKind.CpuDataRead) ||
                        !bus.TryReadJitZeroWaitMemory(_reads[i], M68kOperandSize.Long, out _memory.ReadValues[i]))
                        return false;
                }
                return true;
            }

            private int ExecuteFromHead(M68kJitCore cpu, int allowance, long target, bool allowFragment,
                out int wholeLapInstructions, out int nextIndex)
            {
                nextIndex = 0;
                var executed = allowance >= _length && target - cpu.State.Cycles >= _length
                    ? _trace!(cpu, allowance, target, _memory) : 0;
                wholeLapInstructions = _usesFpu || _counted ? executed - executed % _length : executed;
                if (allowFragment && cpu.State.ProgramCounter == Root)
                {
                    var remaining = Math.Min(allowance - executed, target - cpu.State.Cycles);
                    if (remaining > 0 && remaining < _length)
                        executed += ExecuteFragment(cpu, 0, (int)remaining, out nextIndex);
                }
                return executed;
            }

            private void FinishSlice(M68kJitCore cpu, int executed, int nextIndex)
            {
                if (executed == 0)
                    return;
                if (_stackLength != 0)
                    cpu.State.SetActiveStackPointer(cpu.State.A[7]);
                if (nextIndex != 0)
                {
                    var resume = cpu._fastRamResume ??= new();
                    resume.Save(this, nextIndex, cpu.State, ActiveStack(_fragment!.Exits[nextIndex - 1].StackDisplacement));
                }
                if (_stackLength != 0)
                    cpu._fastMemoryBus!.CompleteJitZeroWaitWrite(_stackAddress, _stackLength);
            }

            private ReadOnlySpan<byte> ActiveStack(int displacement) =>
                _memory.Stack.AsSpan(_memory.StackStart + displacement, -displacement);

            private int ExecuteFragment(M68kJitCore cpu, int start, int count, out int nextIndex)
            {
                nextIndex = 0;
                if (_fragment is null)
                {
                    if (_fragmentPlan is null)
                        return 0;
                    _fragment = CompileFastRamFragment(_fragmentPlan);
                    _fragmentPlan = null;
                }

                var end = start + count;
                var destination = _fragment.Run(cpu, start, end, _memory);
                if (destination == int.MinValue)
                    return 0;
                if (destination < -1)
                {
                    // This instruction must be retried by the interpreter.
                    end = -destination - 2;
                    count = end - start;
                }
                var exit = _fragment.Exits[end - 1];
                cpu.State.ProgramCounter = destination == 0 ? Root : exit.ProgramCounter;
                cpu.State.LastInstructionProgramCounter = exit.LastProgramCounter;
                cpu.State.LastOpcode = exit.LastOpcode;
                cpu.State.Cycles += count;
                var previousStack = start == 0 ? 0 : _fragment.Exits[start - 1].StackDisplacement;
                cpu.State.A[7] = unchecked(cpu.State.A[7] + (uint)(exit.StackDisplacement - previousStack));
                nextIndex = destination > 0 ? destination : 0;
                return count;
            }

            private static KeyValuePair<uint, uint>[] CaptureCodePages(
                IM68kJitBus bus, M68kDecodedInstruction[] plan)
            {
                var stamps = new Dictionary<uint, uint>();
                foreach (var instruction in plan)
                {
                    var first = instruction.ProgramCounter & ~255u;
                    var last = (instruction.ProgramCounter + (uint)instruction.Length - 1) & ~255u;
                    for (var page = first; page <= last; page += 256)
                    {
                        if (stamps.ContainsKey(page))
                            continue;
                        var generation = bus.GetJitCodePageGeneration(page);
                        if (generation == uint.MaxValue)
                            throw new InvalidOperationException("The executable page is unavailable.");
                        stamps.Add(page, generation);
                    }
                }
                return [.. stamps];
            }

            private bool MatchesAddressInputs(uint[] addresses)
            {
                for (var register = 0; register < _entryAddress.Length; register++)
                    if ((_addressInputs & (1 << register)) != 0 && addresses[register] != _entryAddress[register])
                        return false;
                return true;
            }

            private static uint Normalize(uint address) => address >= 0x1000_0000u ? address : address & 0x00FF_FFFFu;

            private static InvalidOperationException Unsupported(M68kDecodedInstruction instruction)
                => new($"Unproved {instruction.Operation} at {instruction.ProgramCounter:X8}.");
        }

        private sealed record FastRamLoopMemory(uint[] ReadValues, byte[] Stack, int StackStart);

        private sealed record FastRamFragmentPlan(
            M68kDecodedInstruction[] Instructions, int[] ReadSlots, int[] StackOffsets, uint[] DivideConstants);

        private readonly record struct FastRamFragmentExit(
            uint ProgramCounter, uint LastProgramCounter, ushort LastOpcode, int StackDisplacement);

        private sealed record FastRamFragment(
            Func<M68kJitCore, int, int, FastRamLoopMemory, int> Run, FastRamFragmentExit[] Exits);

        private static (int Register, int Delta)? FindFastRamLoopInduction(
            M68kDecodedInstruction[] instructions)
        {
            Span<int> deltas = stackalloc int[8];
            deltas.Clear();
            var otherReferences = 0;
            foreach (var instruction in instructions)
            {
                if (IsFastRamLoopCounterUpdate(instruction))
                {
                    deltas[instruction.Destination.Register] += instruction.Operation == M68kJitOperation.Addq
                        ? instruction.QuickValue : -instruction.QuickValue;
                    continue;
                }

                var readData = 0;
                var readAddress = 0;
                var dirtyData = 0;
                var dirtyAddress = 0;
                MarkV2LoadRegisterMasks(instruction, ref readData, ref readAddress);
                MarkV2DirtyRegisterMasks(instruction, ref dirtyData, ref dirtyAddress);
                otherReferences |= readData | dirtyData;
            }

            for (var register = 0; register < deltas.Length; register++)
            {
                var bit = 1 << register;
                if (deltas[register] != 0 && (otherReferences & bit) == 0 &&
                    FastRamLoopFlagsIndependentOfCounter(instructions, register))
                    return (register, deltas[register]);
            }
            return null;
        }

        private static bool IsFastRamLoopCounterUpdate(M68kDecodedInstruction instruction) =>
            instruction.Operation is M68kJitOperation.Addq or M68kJitOperation.Subq &&
            instruction.Size == M68kOperandSize.Long && instruction.Destination.Kind == M68kJitEaKind.DataRegister;

        private static bool FastRamLoopFlagsIndependentOfCounter(M68kDecodedInstruction[] instructions, int register)
        {
            // X is the only CCR input before the terminal branch. A full
            // overwrite makes the whole CCR independent of the counter.
            var dependsOnCounter = false;
            foreach (var instruction in instructions)
            {
                switch (instruction.Operation)
                {
                    case M68kJitOperation.Addq:
                    case M68kJitOperation.Subq:
                        if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
                            dependsOnCounter = instruction.Destination.Register == register;
                        break;
                    case M68kJitOperation.Add when instruction.Variant != 2:
                    case M68kJitOperation.Addi:
                    case M68kJitOperation.Subi:
                    case M68kJitOperation.Neg:
                        dependsOnCounter = false;
                        break;
                    case M68kJitOperation.ShiftRegister:
                        var type = instruction.Variant & 3;
                        if (type == 2 && dependsOnCounter)
                            return false;
                        if (type != 3 && (instruction.Variant & 8) == 0 && instruction.QuickValue != 0)
                            dependsOnCounter = false;
                        break;
                    case M68kJitOperation.Bcc:
                    case M68kJitOperation.Bra:
                    case M68kJitOperation.Bsr:
                    case M68kJitOperation.Rts:
                    case M68kJitOperation.Add:
                    case M68kJitOperation.And:
                    case M68kJitOperation.Andi:
                    case M68kJitOperation.Clr:
                    case M68kJitOperation.Cmp:
                    case M68kJitOperation.Divs:
                    case M68kJitOperation.Divu:
                    case M68kJitOperation.Eori:
                    case M68kJitOperation.Exg:
                    case M68kJitOperation.ExtLong:
                    case M68kJitOperation.ExtWord:
                    case M68kJitOperation.Lea:
                    case M68kJitOperation.Move:
                    case M68kJitOperation.Movea:
                    case M68kJitOperation.Moveq:
                    case M68kJitOperation.Muls:
                    case M68kJitOperation.Mulu:
                    case M68kJitOperation.Nop:
                    case M68kJitOperation.Not:
                    case M68kJitOperation.Ori:
                    case M68kJitOperation.Swap:
                        break;
                    default:
                        return false;
                }
            }
            return !dependsOnCounter;
        }

        private readonly record struct QuietNaNFpuLoop(
            (int Register, int Delta) Counter, int RegisterMask, int LastDestination, int Operations);

        private static QuietNaNFpuLoop? PlanQuietNaNFpuLoop(M68kDecodedInstruction[] instructions, int[] readSlots)
        {
            // A stable bound CMP determines the last branch and overwrites
            // NZVC every lap. Only a single independent ADDQ can set X.
            var compare = instructions[^2];
            if (compare.Operation != M68kJitOperation.Cmp || readSlots[^2] < 0 ||
                instructions[^1].Operation != M68kJitOperation.Bcc)
                return null;

            (int Register, int Delta)? counter = null;
            var registerMask = 0;
            var lastDestination = 0;
            var operations = 0;
            foreach (var instruction in instructions.AsSpan(0, instructions.Length - 2))
            {
                if (instruction.Operation == M68kJitOperation.M68040Fpu)
                {
                    lastDestination = instruction.Register;
                    registerMask |= (1 << instruction.QuickValue) | (1 << lastDestination);
                    operations++;
                }
                else if (instruction.Opcode == 0xF280 && instruction.Operation == M68kJitOperation.M68040Fbcc)
                {
                    continue;
                }
                else if (counter is null && instruction.Operation == M68kJitOperation.Addq &&
                    IsFastRamLoopCounterUpdate(instruction) &&
                    instruction.Destination.Register != compare.Register)
                {
                    counter = (instruction.Destination.Register, instruction.QuickValue);
                }
                else
                {
                    return null;
                }
            }

            return counter is { } isolated && operations > 0
                ? new(isolated, registerMask, lastDestination, operations) : null;
        }

        private static Func<M68kJitCore, int, long, FastRamLoopMemory, int> CompileFastRamLoop(
            M68kDecodedInstruction[] instructions, int[] readSlots, int[] stackOffsets,
            uint[] divideConstants, bool usesFpu, bool counted)
        {
            var root = instructions[0].ProgramCounter;
            var quietNaNLaps = usesFpu ? PlanQuietNaNFpuLoop(instructions, readSlots) : null;
            var induction = usesFpu ? quietNaNLaps?.Counter : counted ? null : FindFastRamLoopInduction(instructions);
            var method = new DynamicMethod(
                (induction.HasValue ? "M68kV2FastRamLoopInduction_" : "M68kV2FastRamLoop_") + root.ToString("X6"),
                typeof(int),
                [typeof(M68kJitCore), typeof(int), typeof(long), typeof(FastRamLoopMemory)],
                typeof(M68kJitCore).Module, skipVisibility: true);
            var il = method.GetILGenerator();
            var context = V2EmitContext.Create(il, true, 0xFF, 0xFF, 0xFF, 0xFF);
            var exit = il.DefineLabel();
            var returnZero = il.DefineLabel();
            context.EmitLoadState(root, returnZero, 0xFF, 0xFF);
            var budget = il.DeclareLocal(typeof(long));
            LocalBuilder? entryStatus = null;
            if (induction.HasValue && !quietNaNLaps.HasValue)
            {
                entryStatus = il.DeclareLocal(typeof(int));
                il.Emit(OpCodes.Ldloc, context.StatusRegister);
                il.Emit(OpCodes.Stloc, entryStatus);
            }
            var (reads, memory, stackStart, stackValue) = EmitFastRamLoopMemoryLocals(il, readSlots);

            var nextLap = il.DefineLabel();
            il.MarkLabel(nextLap);
            context.EmitGetRegisterRunBudget(budget);
            il.Emit(OpCodes.Ldloc, budget);
            il.Emit(OpCodes.Ldc_I8, (long)instructions.Length);
            il.Emit(OpCodes.Blt, exit);
            context.EmitRegisterRun = true;
            // An unsupported FP operand or zero divisor can leave mid-lap, so all
            // earlier integer results must be available at those side exits.
            var (dead, flagNeeds) = usesFpu || counted ? (null, null) : GetFastRamLoopLiveResults(instructions);
            var retries = new List<(Label Retry, int Index)>();
            var targets = new Dictionary<uint, int>();
            var finalStackValues = new Dictionary<int, uint>();
            for (var i = 0; i < instructions.Length; i++)
            {
                var instruction = instructions[i];
                switch (instruction.Operation)
                {
                    case M68kJitOperation.Bsr:
                        // Only a matched return can read a pending stack
                        // store inside the proven lap. Forward its value to
                        // the return and keep the last write for each slot.
                        finalStackValues[stackOffsets[i]] = GetInstructionFallthrough(instruction);
                        continue;
                    case M68kJitOperation.Rts:
                    case M68kJitOperation.Bra:
                    case M68kJitOperation.Bcc:
                    case M68kJitOperation.Dbcc:
                        continue;
                }
                if (dead != null && dead[i])
                    continue;

                context.OmitRegisterRunArithmeticFlags = flagNeeds != null && (flagNeeds[i] & 0xF) == 0;
                context.OmitRegisterRunExtend = flagNeeds != null && (flagNeeds[i] & M68kCpuState.Extend) == 0;
                if (divideConstants[i] != 0)
                {
                    EmitBoundNonzeroDivide(il, context, instruction, divideConstants[i]);
                    continue;
                }
                if (readSlots[i] >= 0)
                {
                    EmitFastRamLoopRead(il, context, instruction, reads[readSlots[i]]);
                    continue;
                }
                var instructionExit = exit;
                if (instruction.Operation == M68kJitOperation.M68040Fpu || IsCountedLoopDivide(counted, instruction))
                {
                    instructionExit = il.DefineLabel();
                    retries.Add((instructionExit, i));
                }
                if (IsCountedLoopDivide(counted, instruction))
                {
                    EmitBoundNonzeroDivide(il, context, instruction, 0, instructionExit);
                    continue;
                }
                EmitV2Instruction(il, context, instruction, [], targets, instructionExit, root,
                    root, 0, recordOutOfBlockSideExit: false);
            }
            context.OmitRegisterRunArithmeticFlags = false;
            context.OmitRegisterRunExtend = false;
            context.EmitRegisterRun = false;
            var final = instructions[^1];
            context.EmitRetireRegisterRun(final, instructions.Length);
            if (counted)
            {
                EmitCountedRegisterLaps(il, context, final, root, budget, instructions.Length, exit);
            }
            else
            {
                if (final.Operation == M68kJitOperation.Bcc)
                {
                    context.EmitCheckCondition(final.Condition);
                    il.Emit(OpCodes.Brfalse, exit);
                }
                context.EmitSetProgramCounter(root);
                if (induction is { } counter)
                    EmitFastRamLoopInduction(il, context, budget, entryStatus, counter, instructions.Length, nextLap, exit, quietNaNLaps);
                il.Emit(OpCodes.Br, nextLap);
            }
            foreach (var (retry, index) in retries)
            {
                il.MarkLabel(retry);
                if (index != 0)
                    context.EmitRetireRegisterRun(instructions[index - 1], index);
                il.Emit(OpCodes.Br, exit);
            }
            il.MarkLabel(exit);
            context.EmitReturnZeroIfNoInstructions(returnZero);
            foreach (var pair in finalStackValues)
                EmitBoundStackWrite(il, memory, stackStart, stackValue, pair.Key, pair.Value);
            context.EmitWriteback(0xFF, 0xFF);
            il.Emit(OpCodes.Ldloc, context.Executed);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(returnZero);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            var trace = method.CreateDelegate<Func<M68kJitCore, int, long, FastRamLoopMemory, int>>();
            RuntimeHelpers.PrepareDelegate(trace);
            return trace;
        }

        private static bool IsCountedLoopDivide(bool counted, M68kDecodedInstruction instruction) =>
            counted && instruction.Operation is M68kJitOperation.Divu or M68kJitOperation.Divs;

        private static void EmitCountedRegisterLaps(ILGenerator il, V2EmitContext context,
            M68kDecodedInstruction last, uint root, LocalBuilder budget, int length, Label exit)
        {
            // The body has run once. Its register outputs and flags now repeat
            // until the independent low-word DBF counter expires.
            var counter = il.DeclareLocal(typeof(uint));
            var laps = il.DeclareLocal(typeof(int));
            var extra = il.DeclareLocal(typeof(int));
            context.EmitLoadDataRegister(last.Register, M68kOperandSize.Word);
            il.Emit(OpCodes.Stloc, counter);
            il.Emit(OpCodes.Ldloc, counter);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldloc, budget);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldc_I4, length);
            il.Emit(OpCodes.Div);
            il.Emit(OpCodes.Call, typeof(Math).GetMethod(nameof(Math.Min), [typeof(int), typeof(int)])!);
            il.Emit(OpCodes.Stloc, laps);

            il.Emit(OpCodes.Ldloc, counter);
            il.Emit(OpCodes.Ldloc, laps);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Conv_U2);
            il.Emit(OpCodes.Stloc, counter);
            context.EmitStoreDataRegister(last.Register, counter, M68kOperandSize.Word);

            il.Emit(OpCodes.Ldloc, laps);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Ldc_I4, length);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Stloc, extra);
            il.Emit(OpCodes.Ldloc, context.Executed);
            il.Emit(OpCodes.Ldloc, extra);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, context.Executed);
            il.Emit(OpCodes.Ldloc, context.Cycles);
            il.Emit(OpCodes.Ldloc, extra);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, context.Cycles);

            il.Emit(OpCodes.Ldloc, counter);
            EmitLoadUIntConstant(il, 0xFFFF);
            il.Emit(OpCodes.Beq, exit);
            context.EmitSetProgramCounter(root);
            il.Emit(OpCodes.Br, exit);
        }

        private static FastRamFragment CompileFastRamFragment(FastRamFragmentPlan plan)
        {
            var instructions = plan.Instructions;
            var root = instructions[0].ProgramCounter;
            var counted = instructions[^1].Operation == M68kJitOperation.Dbcc;
            var method = new DynamicMethod(
                "M68kV2FastRamFragment_" + root.ToString("X6"), typeof(int),
                [typeof(M68kJitCore), typeof(int), typeof(int), typeof(FastRamLoopMemory)],
                typeof(M68kJitCore).Module, skipVisibility: true);
            var il = method.GetILGenerator();
            var context = V2EmitContext.Create(il, true, 0xFF, 0xFF, 0xFF, 0xFF);
            var exit = il.DefineLabel();
            var writeBack = il.DefineLabel();
            var branchNotTaken = il.DefineLabel();
            var returnZero = il.DefineLabel();
            context.EmitLoadState(root, returnZero, checkEntry: false);
            var (reads, memory, stackStart, stackValue) = EmitFastRamLoopMemoryLocals(il, plan.ReadSlots);
            context.EmitRegisterRun = true;
            var targets = new Dictionary<uint, int>();
            var exits = new FastRamFragmentExit[instructions.Length];
            var labels = new Label[instructions.Length];
            var continuation = il.DeclareLocal(typeof(int));
            var retries = new List<(Label Retry, int Index)>();
            for (var i = 0; i < labels.Length; i++)
                labels[i] = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Switch, labels);
            il.Emit(OpCodes.Br, returnZero);
            var stackDisplacement = 0;

            // Every instruction can be the final one before a device edge.
            // Keep its writes and flags, including writes to private stack slots.
            for (var i = 0; i < exits.Length; i++)
            {
                il.MarkLabel(labels[i]);
                if (i != 0)
                {
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Ldc_I4, i);
                    il.Emit(OpCodes.Beq, exit);
                }

                var instruction = instructions[i];
                switch (instruction.Operation)
                {
                    case M68kJitOperation.Bsr:
                        stackDisplacement = plan.StackOffsets[i];
                        EmitBoundStackWrite(il, memory, stackStart, stackValue, stackDisplacement,
                            GetInstructionFallthrough(instruction));
                        break;
                    case M68kJitOperation.Rts:
                        stackDisplacement += 4;
                        break;
                    case M68kJitOperation.Bra:
                        break;
                    case M68kJitOperation.Bcc:
                        context.EmitCheckCondition(instruction.Condition);
                        il.Emit(OpCodes.Brfalse, branchNotTaken);
                        break;
                    case M68kJitOperation.Dbcc:
                        EmitV2DecrementBranchCounter(il, context, instruction.Register, branchNotTaken);
                        break;
                    default:
                        if (plan.DivideConstants[i] != 0)
                            EmitBoundNonzeroDivide(il, context, instruction, plan.DivideConstants[i]);
                        else if (plan.ReadSlots[i] >= 0)
                            EmitFastRamLoopRead(il, context, instruction, reads[plan.ReadSlots[i]]);
                        else
                        {
                            var instructionExit = exit;
                            if (instruction.Operation == M68kJitOperation.M68040Fpu || IsCountedLoopDivide(counted, instruction))
                            {
                                instructionExit = il.DefineLabel();
                                retries.Add((instructionExit, i));
                            }
                            if (IsCountedLoopDivide(counted, instruction))
                                EmitBoundNonzeroDivide(il, context, instruction, 0, instructionExit);
                            else
                                EmitV2Instruction(il, context, instruction, [], targets, instructionExit, root, root, 0,
                                    recordOutOfBlockSideExit: false);
                        }
                        break;
                }
                var next = i + 1 < instructions.Length
                    ? instructions[i + 1].ProgramCounter : GetInstructionFallthrough(instruction);
                exits[i] = new(next, instruction.ProgramCounter, instruction.Opcode, stackDisplacement);
            }
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, continuation);
            il.Emit(OpCodes.Br, writeBack);
            il.MarkLabel(branchNotTaken);
            il.Emit(OpCodes.Ldc_I4_M1);
            il.Emit(OpCodes.Stloc, continuation);
            il.Emit(OpCodes.Br, writeBack);
            il.MarkLabel(exit);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stloc, continuation);
            il.Emit(OpCodes.Br, writeBack);
            foreach (var (retry, index) in retries)
            {
                il.MarkLabel(retry);
                // With no retired instruction, preserve the current PC and
                // retirement metadata for the timed interpreter.
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldc_I4, index);
                il.Emit(OpCodes.Beq, returnZero);
                il.Emit(OpCodes.Ldc_I4, -index - 2);
                il.Emit(OpCodes.Stloc, continuation);
                il.Emit(OpCodes.Br, writeBack);
            }
            il.MarkLabel(writeBack);
            context.EmitRegisterRun = false;
            context.EmitWriteback(0xFF, 0xFF);
            il.Emit(OpCodes.Ldloc, continuation);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(returnZero);
            il.Emit(OpCodes.Ldc_I4, int.MinValue);
            il.Emit(OpCodes.Ret);
            var trace = method.CreateDelegate<Func<M68kJitCore, int, int, FastRamLoopMemory, int>>();
            RuntimeHelpers.PrepareDelegate(trace);
            return new(trace, exits);
        }

        private static (LocalBuilder[] Reads, LocalBuilder Stack, LocalBuilder StackStart, LocalBuilder StackValue)
            EmitFastRamLoopMemoryLocals(ILGenerator il, int[] readSlots)
        {
            var memory = il.DeclareLocal(typeof(byte[]));
            var stackStart = il.DeclareLocal(typeof(int));
            var stackValue = il.DeclareLocal(typeof(uint));
            var readCount = 0;
            foreach (var slot in readSlots)
                readCount = Math.Max(readCount, slot + 1);
            var reads = new LocalBuilder[readCount];
            for (var i = 0; i < reads.Length; i++)
            {
                reads[i] = il.DeclareLocal(typeof(uint));
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Call, typeof(FastRamLoopMemory).GetProperty(nameof(FastRamLoopMemory.ReadValues))!.GetMethod!);
                il.Emit(OpCodes.Ldc_I4, i);
                il.Emit(OpCodes.Ldelem_U4);
                il.Emit(OpCodes.Stloc, reads[i]);
            }
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Call, typeof(FastRamLoopMemory).GetProperty(nameof(FastRamLoopMemory.Stack))!.GetMethod!);
            il.Emit(OpCodes.Stloc, memory);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Call, typeof(FastRamLoopMemory).GetProperty(nameof(FastRamLoopMemory.StackStart))!.GetMethod!);
            il.Emit(OpCodes.Stloc, stackStart);
            return (reads, memory, stackStart, stackValue);
        }

        private static void EmitFastRamLoopInduction(
            ILGenerator il, V2EmitContext context, LocalBuilder budget, LocalBuilder? entryStatus,
            (int Register, int Delta) counter, int length, Label nextLap, Label exit, QuietNaNFpuLoop? quietNaNLaps)
        {
            // Check the first taken lap against its entry. Memory and return
            // addresses stay fixed within the batch. Once the rest of the CPU
            // state repeats, only the isolated counter changes on later laps.
            il.Emit(OpCodes.Ldloc, context.Executed);
            il.Emit(OpCodes.Ldc_I4, length);
            il.Emit(OpCodes.Bne_Un, nextLap);
            il.Emit(OpCodes.Ldloc, budget);
            il.Emit(OpCodes.Ldc_I8, 2L * length);
            il.Emit(OpCodes.Blt, exit);
            if (entryStatus is not null)
            {
                for (var register = 0; register < 8; register++)
                {
                    if (register != counter.Register)
                        EmitCompareRegister(context.DataRegisters[register], context.DataRegisterArray, register);
                    EmitCompareRegister(context.AddressRegisters[register], context.AddressRegisterArray, register);
                }
                context.EmitMaterializePendingFlags();
                il.Emit(OpCodes.Ldloc, context.StatusRegister);
                il.Emit(OpCodes.Ldloc, entryStatus);
                il.Emit(OpCodes.Bne_Un, nextLap);
            }

            var extraLaps = il.DeclareLocal(typeof(int));
            var extraRetired = il.DeclareLocal(typeof(int));
            il.Emit(OpCodes.Ldloc, budget);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldc_I4, length);
            il.Emit(OpCodes.Div);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Stloc, extraLaps);

            if (quietNaNLaps is { } fpu)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4, fpu.RegisterMask);
                il.Emit(OpCodes.Ldc_I4, fpu.LastDestination);
                il.Emit(OpCodes.Ldc_I4, fpu.Operations);
                il.Emit(OpCodes.Ldloc, extraLaps);
                il.Emit(OpCodes.Call, RetireQuietNaNFpuLapsMethod);
                il.Emit(OpCodes.Brfalse, nextLap);
            }

            var inductionRegister = context.DataRegisters[counter.Register];
            il.Emit(OpCodes.Ldloc, inductionRegister);
            il.Emit(OpCodes.Ldloc, extraLaps);
            il.Emit(OpCodes.Ldc_I4, counter.Delta);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, inductionRegister);

            if (quietNaNLaps.HasValue)
            {
                // CMP leaves X alone. Reconstruct the last counter update's
                // carry from its wrapped unsigned result.
                context.EmitMaterializePendingFlags();
                il.Emit(OpCodes.Ldloc, context.StatusRegister);
                il.Emit(OpCodes.Ldc_I4, ~M68kCpuState.Extend);
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Ldloc, inductionRegister);
                il.Emit(OpCodes.Ldc_I4, counter.Delta);
                il.Emit(OpCodes.Clt_Un);
                il.Emit(OpCodes.Ldc_I4, M68kCpuState.Extend);
                il.Emit(OpCodes.Mul);
                il.Emit(OpCodes.Or);
                il.Emit(OpCodes.Stloc, context.StatusRegister);
            }

            il.Emit(OpCodes.Ldloc, extraLaps);
            il.Emit(OpCodes.Ldc_I4, length);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Stloc, extraRetired);
            il.Emit(OpCodes.Ldloc, context.Executed);
            il.Emit(OpCodes.Ldloc, extraRetired);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, context.Executed);
            il.Emit(OpCodes.Ldloc, context.Cycles);
            il.Emit(OpCodes.Ldloc, extraRetired);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, context.Cycles);
            il.Emit(OpCodes.Br, exit);

            void EmitCompareRegister(LocalBuilder current, LocalBuilder initial, int index)
            {
                il.Emit(OpCodes.Ldloc, current);
                il.Emit(OpCodes.Ldloc, initial);
                il.Emit(OpCodes.Ldc_I4, index);
                il.Emit(OpCodes.Ldelem_U4);
                il.Emit(OpCodes.Bne_Un, nextLap);
            }
        }

        private static void EmitFastRamLoopRead(
            ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction, LocalBuilder source)
        {
            if (instruction.Operation == M68kJitOperation.Move)
            {
                context.EmitStoreDataRegister(instruction.Destination.Register, source, M68kOperandSize.Long);
                context.EmitSetPendingLogic(source, M68kOperandSize.Long);
                return;
            }

            var destination = il.DeclareLocal(typeof(uint));
            var result = il.DeclareLocal(typeof(uint));
            context.EmitLoadDataRegister(instruction.Register, M68kOperandSize.Long);
            il.Emit(OpCodes.Stloc, destination);
            EmitV2ArithmeticResult(il, destination, source, result, M68kOperandSize.Long, add: false);
            context.EmitSetPendingArithmetic(V2PendingFlags.Subtract, destination, source,
                result, M68kOperandSize.Long, setExtend: false);
        }

        private static void EmitBoundStackWrite(
            ILGenerator il, LocalBuilder memory, LocalBuilder stackStart, LocalBuilder value,
            int displacement, uint continuation)
        {
            var offset = il.DeclareLocal(typeof(int));
            il.Emit(OpCodes.Ldloc, stackStart);
            il.Emit(OpCodes.Ldc_I4, displacement);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, offset);
            EmitLoadUIntConstant(il, continuation);
            il.Emit(OpCodes.Stloc, value);
            EmitStoreV2ZeroWaitMemoryValue(il, memory, offset, value, M68kOperandSize.Long);
        }

        private static void EmitBoundNonzeroDivide(
            ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction, uint divisor,
            Label? retry = null)
        {
            var packed = il.DeclareLocal(typeof(ulong));
            var value = il.DeclareLocal(typeof(uint));
            context.EmitMaterializePendingFlags();
            LocalBuilder? dynamicDivisor = null;
            if (retry is { } zeroDivisor)
            {
                dynamicDivisor = il.DeclareLocal(typeof(uint));
                context.EmitLoadDataRegister(instruction.Source.Register, M68kOperandSize.Word);
                il.Emit(OpCodes.Stloc, dynamicDivisor);
                il.Emit(OpCodes.Ldloc, dynamicDivisor);
                il.Emit(OpCodes.Brfalse, zeroDivisor);
            }
            context.EmitLoadDataRegister(instruction.Register, M68kOperandSize.Long);
            if (dynamicDivisor is null)
                EmitLoadUIntConstant(il, divisor);
            else
                il.Emit(OpCodes.Ldloc, dynamicDivisor);
            il.Emit(OpCodes.Ldloc, context.StatusRegister);
            il.Emit(instruction.Operation == M68kJitOperation.Divs ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Call, DivideV2RegisterMethod);
            il.Emit(OpCodes.Stloc, packed);
            il.Emit(OpCodes.Ldloc, packed);
            il.Emit(OpCodes.Conv_U4);
            il.Emit(OpCodes.Stloc, value);
            context.EmitStoreDataRegister(instruction.Register, value, M68kOperandSize.Long);
            il.Emit(OpCodes.Ldloc, packed);
            il.Emit(OpCodes.Ldc_I4, 32);
            il.Emit(OpCodes.Shr_Un);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, context.StatusRegister);
        }

        private static (bool[] Dead, int[] Flags) GetFastRamLoopLiveResults(
            M68kDecodedInstruction[] instructions)
        {
            var dead = new bool[instructions.Length];
            var flagNeeds = new int[instructions.Length];

            var liveFlags = 0x1F;
            var liveData = 0xFF;
            var liveAddress = 0xFF;
            for (var i = instructions.Length - 1; i >= 0; i--)
            {
                var instruction = instructions[i];
                if (instruction.Operation is M68kJitOperation.Bra or M68kJitOperation.Bsr or M68kJitOperation.Rts)
                    continue;
                if (instruction.Operation == M68kJitOperation.Bcc)
                {
                    liveFlags |= 0xF;
                    continue;
                }

                var writtenData = 0;
                var writtenAddress = 0;
                MarkV2DirtyRegisterMasks(instruction, ref writtenData, ref writtenAddress);
                var flags = instruction.Operation switch
                {
                    M68kJitOperation.Lea => 0,
                    M68kJitOperation.Neg => 0x1F,
                    M68kJitOperation.ShiftRegister when (instruction.Variant & 3) != 3 => 0x1F,
                    _ => WrittenRegisterRunFlags(instruction),
                };
                flagNeeds[i] = liveFlags & flags;
                if ((liveData & writtenData) == 0 && (liveAddress & writtenAddress) == 0 && flagNeeds[i] == 0)
                {
                    dead[i] = true;
                    continue;
                }
                liveFlags &= ~flags;
                if (instruction.Operation is M68kJitOperation.Divs or M68kJitOperation.Divu or
                    M68kJitOperation.ShiftRegister)
                    liveFlags |= 0x1F;

                switch (instruction.Operation)
                {
                    case M68kJitOperation.Moveq:
                        liveData &= ~writtenData;
                        break;
                    case M68kJitOperation.Move when instruction.Size == M68kOperandSize.Long:
                        liveData &= ~writtenData;
                        MarkV2EaRegisterReferences(instruction.Source, ref liveData, ref liveAddress);
                        break;
                    case M68kJitOperation.Clr when instruction.Size == M68kOperandSize.Long:
                        liveData &= ~writtenData;
                        break;
                    case M68kJitOperation.Lea:
                    case M68kJitOperation.Movea:
                        liveAddress &= ~writtenAddress;
                        MarkV2EaRegisterReferences(instruction.Source, ref liveData, ref liveAddress);
                        break;
                    default:
                        MarkV2LoadRegisterMasks(instruction, ref liveData, ref liveAddress);
                        break;
                }
            }
            return (dead, flagNeeds);
        }

    }
}
